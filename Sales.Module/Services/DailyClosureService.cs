using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Exceptions;
using Sales.Module.Interfaces;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public partial class DailyClosureService : IDailyClosureService, IAtomicIdempotentClosureService
{
    // Filas legadas sin CreatedAt quedan por debajo de este piso y caen a la fecha de la venta.
    // Se usa un timestamp UTC explícito (no default(DateTime)) para que Npgsql pueda
    // parametrizarlo en timestamptz sin conflicto de Kind.
    private static readonly DateTime LegacyPaymentTimestampFloor =
        new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // 8.149 (SRE-02): mensaje exacto del conflicto de fecha duplicada (guard + índice único).
    public const string DuplicateClosureDateMessage = "Ya existe un cierre para esta fecha.";

    // 8.203 (auditoría R-05): esquema de advisory locks del cierre diario. Serializa el cierre
    // completo (guard de fecha + cálculo + persistencia + rollover de sesión) entre instancias.
    private const int ClosureAdvisoryLockClass = 5;
    private const int ClosureAdvisoryLockKey = 0;

    private readonly SalesDbContext _context;
    private readonly ITodayExchangeRateProvider _rateProvider;
    private readonly ICashDrawerService _cashDrawerService;
    private readonly ISystemSettingsService? _systemSettingsService;
    // 8.211-T3c4 (S7): optional profile services appended so direct test constructions keep
    // compiling. Null preserves the legacy BCV/Bs.S closure behavior.
    private readonly IMonetaryProfileService? _monetaryProfileService;
    private readonly ICurrencyRateService? _currencyRateService;
    // Lote 14C: store time zone for closure windows and receipts; optional to preserve the
    // historical direct test compositions, with the Venezuela helper as fallback.
    private readonly ITimeZoneProvider? _timeZoneProvider;
    // Lote 12 (S9): TTL configurado de idempotencia; el fallback sin registro es 24 h.
    private readonly TimeSpan _idempotencyTtl;

    // 8.143: settings opcional para que los comprobantes de cierre honren CurrencyFormat; DI lo resuelve solo.
    public DailyClosureService(
        SalesDbContext context,
        ITodayExchangeRateProvider rateProvider,
        ICashDrawerService cashDrawerService,
        ISystemSettingsService? systemSettingsService = null,
        IMonetaryProfileService? monetaryProfileService = null,
        ICurrencyRateService? currencyRateService = null,
        ITimeZoneProvider? timeZoneProvider = null,
        IdempotencyTtl? idempotencyTtl = null)
    {
        _context = context;
        _rateProvider = rateProvider;
        _cashDrawerService = cashDrawerService;
        _systemSettingsService = systemSettingsService;
        _monetaryProfileService = monetaryProfileService;
        _currencyRateService = currencyRateService;
        _timeZoneProvider = timeZoneProvider;
        _idempotencyTtl = idempotencyTtl?.Value ?? IdempotencyTtl.Default;
    }

    /// <summary>
    /// Zona horaria del comercio con fallback a Venezuela ante provider ausente o fallido:
    /// un comprobante no debe abortar por un setting de zona corrupto.
    /// </summary>
    private async Task<TimeZoneInfo> ResolveClosureTimeZoneAsync(CancellationToken cancellationToken)
    {
        if (_timeZoneProvider is null)
        {
            return TimeZoneHelper.GetVenezuelaTimeZone();
        }

        try
        {
            return await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return TimeZoneHelper.GetVenezuelaTimeZone();
        }
    }

    /// <summary>
    /// Perfil activo para el cierre. La lectura falla cerrado: un cierre no puede atribuir caja
    /// chica o convertir montos con un régimen distinto al configurado.
    /// </summary>
    private async Task<MonetaryProfileDto?> GetMonetaryProfileAsync(CancellationToken cancellationToken)
    {
        if (_monetaryProfileService is null)
        {
            return null;
        }

        try
        {
            return await _monetaryProfileService.GetAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "No se pudo leer el perfil monetario para calcular el cierre de caja. Verifique la configuración monetaria.",
                ex);
        }
    }

    public async Task<List<ExpectedTotalDto>> GetExpectedTotalsByPaymentMethodAsync(DateTime dateUtc, CancellationToken cancellationToken = default)
    {
        MonetaryProfileDto? monetaryProfile = await GetMonetaryProfileAsync(cancellationToken);
        string localCurrency = MonetaryRateResolver.ResolveLocalCurrency(monetaryProfile);
        var (startUtc, endUtc, _, _) = await ResolveClosureWindowAsync(dateUtc, cancellationToken);
        var resolvedRate = await MonetaryRateResolver.ResolveTodayRateForProfileAsync(
            monetaryProfile,
            _currencyRateService,
            _rateProvider.GetEffectiveTodayRateAsync,
            "los totales esperados del cierre de caja",
            cancellationToken);
        return await GetExpectedTotalsForWindowAsync(
            startUtc,
            endUtc,
            localCurrency,
            cancellationToken,
            closingExchangeRate: resolvedRate.SnapshotRate);
    }

    public async Task<DailyClosurePreviewDto> GetPreviewAsync(DateTime dateUtc, CancellationToken cancellationToken = default)
    {
        MonetaryProfileDto? monetaryProfile = await GetMonetaryProfileAsync(cancellationToken);
        string localCurrency = MonetaryRateResolver.ResolveLocalCurrency(monetaryProfile);
        var (startUtc, endUtc, _, _) = await ResolveClosureWindowAsync(dateUtc, cancellationToken);
        var resolvedRate = await MonetaryRateResolver.ResolveTodayRateForProfileAsync(
            monetaryProfile,
            _currencyRateService,
            _rateProvider.GetEffectiveTodayRateAsync,
            "la vista previa del cierre de caja",
            cancellationToken);
        var expectedTotals = await GetExpectedTotalsForWindowAsync(
            startUtc,
            endUtc,
            localCurrency,
            cancellationToken,
            closingExchangeRate: resolvedRate.SnapshotRate);
        var refunds = await BuildRefundsSnapshotAsync(startUtc, endUtc, cancellationToken);
        var electronicChangeOutflows = await BuildElectronicChangeOutflowsAsync(startUtc, endUtc, cancellationToken);

        return new DailyClosurePreviewDto(
            dateUtc,
            resolvedRate.SnapshotRate,
            expectedTotals,
            refunds.ElectronicRefunds,
            refunds.Summary,
            refunds.Summary.ByMethod,
            refunds.Summary.Items,
            electronicChangeOutflows);
    }

    private bool IsSqliteProvider => _context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";

    private async Task<List<ExpectedTotalDto>> GetExpectedTotalsForWindowAsync(
        DateTime startUtc,
        DateTime endUtc,
        string localCurrency,
        CancellationToken cancellationToken,
        DateTime? voidCutoffUtc = null,
        decimal? closingExchangeRate = null)
    {
        DateTime effectiveVoidCutoffUtc = voidCutoffUtc ?? endUtc;

        var expectedByMethod = new Dictionary<int, decimal>();
        var expectedUsdByMethod = new Dictionary<int, decimal>();
        var methodsWithMissingNativeUsd = new HashSet<int>();
        var methodsWithActivity = new HashSet<int>();

        // Cobros de venta por la FECHA REAL del pago: incluye apartados (OnHold) y ventas
        // completadas por igual. Filas legadas sin CreatedAt caen a la fecha de la venta para
        // no perder el movimiento de la ventana.
        var salePaymentsQuery = _context.SalePayments
            .AsNoTracking()
            .Where(sp => sp.Sale != null
                && sp.PaymentMethodId != null
                && ((sp.CreatedAt >= startUtc && sp.CreatedAt < endUtc)
                    || (sp.CreatedAt < LegacyPaymentTimestampFloor
                        && sp.Sale.Date >= startUtc
                        && sp.Sale.Date < endUtc)));

        if (IsSqliteProvider)
        {
            var salePaymentRows = await salePaymentsQuery
                .Select(sp => new
                {
                    PaymentMethodId = sp.PaymentMethodId!.Value,
                    sp.AmountBsS,
                    sp.Amount
                })
                .ToListAsync(cancellationToken);

            foreach (var sp in salePaymentRows)
            {
                methodsWithActivity.Add(sp.PaymentMethodId);
                expectedByMethod[sp.PaymentMethodId] = expectedByMethod.GetValueOrDefault(sp.PaymentMethodId) + sp.AmountBsS;
                expectedUsdByMethod[sp.PaymentMethodId] = expectedUsdByMethod.GetValueOrDefault(sp.PaymentMethodId) + sp.Amount;
                if (sp.Amount == 0m && sp.AmountBsS != 0m)
                {
                    methodsWithMissingNativeUsd.Add(sp.PaymentMethodId);
                }
            }
        }
        else
        {
            var groupedSalePayments = await salePaymentsQuery
                .GroupBy(sp => sp.PaymentMethodId!.Value)
                .Select(g => new
                {
                    PaymentMethodId = g.Key,
                    AmountBsS = g.Sum(x => x.AmountBsS),
                    AmountUsd = g.Sum(x => x.Amount)
                })
                .ToListAsync(cancellationToken);

            foreach (var sp in groupedSalePayments)
            {
                methodsWithActivity.Add(sp.PaymentMethodId);
                expectedByMethod[sp.PaymentMethodId] = expectedByMethod.GetValueOrDefault(sp.PaymentMethodId) + sp.AmountBsS;
                expectedUsdByMethod[sp.PaymentMethodId] = expectedUsdByMethod.GetValueOrDefault(sp.PaymentMethodId) + sp.AmountUsd;
            }

            var missingNativeUsdSaleMethods = await salePaymentsQuery
                .Where(sp => sp.Amount == 0m && sp.AmountBsS != 0m)
                .Select(sp => sp.PaymentMethodId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);

            foreach (var methodId in missingNativeUsdSaleMethods)
            {
                methodsWithMissingNativeUsd.Add(methodId);
            }
        }

        // Abonos CxC por la fecha de recepción real (incluye métodos electrónicos).
        var creditPaymentsQuery = _context.ReceivablePayments
            .AsNoTracking()
            .Where(payment => payment.PaymentMethodId != null
                && payment.ReceivedAtUtc >= startUtc
                && payment.ReceivedAtUtc < endUtc
                && (!payment.IsVoided
                    || payment.CashTransactionId != null
                    || (payment.VoidedAtUtc.HasValue && payment.VoidedAtUtc.Value >= effectiveVoidCutoffUtc)));

        if (IsSqliteProvider)
        {
            var creditPaymentRows = await creditPaymentsQuery
                .Select(payment => new
                {
                    PaymentMethodId = payment.PaymentMethodId!.Value,
                    payment.AmountBsS,
                    payment.AmountUSD
                })
                .ToListAsync(cancellationToken);

            foreach (var creditPaymentRow in creditPaymentRows)
            {
                methodsWithActivity.Add(creditPaymentRow.PaymentMethodId);
                expectedByMethod[creditPaymentRow.PaymentMethodId] =
                    expectedByMethod.GetValueOrDefault(creditPaymentRow.PaymentMethodId) + creditPaymentRow.AmountBsS;
                expectedUsdByMethod[creditPaymentRow.PaymentMethodId] =
                    expectedUsdByMethod.GetValueOrDefault(creditPaymentRow.PaymentMethodId) + creditPaymentRow.AmountUSD;
                if (creditPaymentRow.AmountUSD == 0m && creditPaymentRow.AmountBsS != 0m)
                {
                    methodsWithMissingNativeUsd.Add(creditPaymentRow.PaymentMethodId);
                }
            }
        }
        else
        {
            var groupedCreditPayments = await creditPaymentsQuery
                .GroupBy(p => p.PaymentMethodId!.Value)
                .Select(g => new
                {
                    PaymentMethodId = g.Key,
                    AmountBsS = g.Sum(x => x.AmountBsS),
                    AmountUsd = g.Sum(x => x.AmountUSD)
                })
                .ToListAsync(cancellationToken);

            foreach (var creditPaymentGroup in groupedCreditPayments)
            {
                methodsWithActivity.Add(creditPaymentGroup.PaymentMethodId);
                expectedByMethod[creditPaymentGroup.PaymentMethodId] =
                    expectedByMethod.GetValueOrDefault(creditPaymentGroup.PaymentMethodId) + creditPaymentGroup.AmountBsS;
                expectedUsdByMethod[creditPaymentGroup.PaymentMethodId] =
                    expectedUsdByMethod.GetValueOrDefault(creditPaymentGroup.PaymentMethodId) + creditPaymentGroup.AmountUsd;
            }

            var missingNativeUsdCreditMethods = await creditPaymentsQuery
                .Where(p => p.AmountUSD == 0m && p.AmountBsS != 0m)
                .Select(p => p.PaymentMethodId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);

            foreach (var methodId in missingNativeUsdCreditMethods)
            {
                methodsWithMissingNativeUsd.Add(methodId);
            }
        }

        // Fase 1 (Anticipos): solo anticipos electrónicos/bancarios ENTRANTES (!IsCash y Type=Income).
        // Las anulaciones son egresos y no netean contra el esperado de cobros; los anticipos en
        // efectivo físico entran por ledgerMovements (IsPhysicalCash = true).
        var nonCashAdvanceMovements = await _context.CashTransactions
            .AsNoTracking()
            .Where(ct => !ct.IsPhysicalCash
                && ct.PaymentMethodId != null
                && ct.Source == CashTransactionSource.CustomerAdvance
                && ct.Type == CashTransactionType.Income
                && ct.TransactionTime >= startUtc
                && ct.TransactionTime < endUtc)
            .Select(ct => new { ct.AmountLocal, ct.AmountUsd, PaymentMethodId = ct.PaymentMethodId!.Value })
            .ToListAsync(cancellationToken);

        foreach (var adv in nonCashAdvanceMovements)
        {
            methodsWithActivity.Add(adv.PaymentMethodId);
            expectedByMethod[adv.PaymentMethodId] = expectedByMethod.GetValueOrDefault(adv.PaymentMethodId) + adv.AmountLocal;
            expectedUsdByMethod[adv.PaymentMethodId] = expectedUsdByMethod.GetValueOrDefault(adv.PaymentMethodId) + adv.AmountUsd;
            if (adv.AmountUsd == 0m && adv.AmountLocal != 0m)
            {
                methodsWithMissingNativeUsd.Add(adv.PaymentMethodId);
            }
        }

        // Strict Payments vs Refunds separation: electronic refunds (CreditRefund non-physical)
        // and electronic change outflows (SalePayment Expense non-physical) are reported in their
        // dedicated audit surfaces and never netted into incoming method expected totals.

        // Libro físico del turno. Solo aporta las fuentes que NO están ya representadas por los
        // cobros anteriores ni por la entidad de caja chica; de lo contrario el esperado se duplicaría:
        //   - SalePayment Income      -> ya sumado en SalePayments.
        //   - CreditPayment           -> ya sumado en ReceivablePayments.
        //   - PettyCash*              -> se resta una sola vez desde PettyCashExpenses (Active).
        // Aportan: vueltos (SalePayment Expense), CreditRefund, CashAdvance, CashIn/CashOut y
        // ManualAdjustment. Opening/Closing no son movimientos de turno.
        var ledgerMovements = await _context.CashTransactions
            .AsNoTracking()
            .Where(ct => ct.IsPhysicalCash
                && ct.Source != CashTransactionSource.Opening
                && ct.Source != CashTransactionSource.Closing
                && ct.TransactionTime >= startUtc
                && ct.TransactionTime < endUtc)
            .Select(ct => new { ct.Type, ct.Source, ct.AmountLocal, ct.AmountUsd, ct.PaymentMethodId })
            .ToListAsync(cancellationToken);

        var allMethods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(p => !p.IsDeleted)
            .OrderBy(p => p.DisplayOrder)
            .ThenBy(p => p.Name)
            .ToListAsync(cancellationToken);

        // Movimientos sin método: se atribuyen al primer efectivo (misma semántica histórica del
        // vuelto/reembolso sin atribución), nunca a un método no-cash.
        var firstCashMethodId = allMethods.FirstOrDefault(p => p.IsActive && p.IsCash)?.Id
            ?? allMethods.FirstOrDefault(p => p.IsCash)?.Id;

        decimal unattributedNetBsS = 0m;
        decimal unattributedNetUsd = 0m;
        bool unattributedMissingNativeUsd = false;
        foreach (var movement in ledgerMovements)
        {
            int? activityMethodId = movement.PaymentMethodId ?? firstCashMethodId;
            if (activityMethodId is int activityId)
            {
                methodsWithActivity.Add(activityId);
            }

            if (movement.Source == CashTransactionSource.CreditPayment)
            {
                continue;
            }

            if (movement.Source == CashTransactionSource.SalePayment
                && movement.Type == CashTransactionType.Income)
            {
                continue;
            }

            if (movement.Source is CashTransactionSource.PettyCashExpense or CashTransactionSource.PettyCashReversal)
            {
                continue;
            }

            decimal signedAmount = movement.Type == CashTransactionType.Expense
                ? -movement.AmountLocal
                : movement.AmountLocal;
            decimal signedUsd = movement.Type == CashTransactionType.Expense
                ? -movement.AmountUsd
                : movement.AmountUsd;

            if (movement.PaymentMethodId is int methodId)
            {
                expectedByMethod[methodId] = expectedByMethod.GetValueOrDefault(methodId) + signedAmount;
                expectedUsdByMethod[methodId] = expectedUsdByMethod.GetValueOrDefault(methodId) + signedUsd;
                if (movement.AmountUsd == 0m && movement.AmountLocal != 0m)
                {
                    methodsWithMissingNativeUsd.Add(methodId);
                }
            }
            else
            {
                unattributedNetBsS += signedAmount;
                unattributedNetUsd += signedUsd;
                if (movement.AmountUsd == 0m && movement.AmountLocal != 0m)
                {
                    unattributedMissingNativeUsd = true;
                }
            }
        }

        if (firstCashMethodId is int firstCashId && (unattributedNetBsS != 0m || unattributedNetUsd != 0m))
        {
            expectedByMethod[firstCashId] = expectedByMethod.GetValueOrDefault(firstCashId) + unattributedNetBsS;
            expectedUsdByMethod[firstCashId] = expectedUsdByMethod.GetValueOrDefault(firstCashId) + unattributedNetUsd;
            if (unattributedMissingNativeUsd)
            {
                methodsWithMissingNativeUsd.Add(firstCashId);
            }
        }

        // Actividad real del turno: cualquier fila del libro (aunque netee cero o sea electrónica)
        // y cualquier apertura física con fondo en la sesión abierta de la ventana cuentan como
        // movimiento para la metadata ciega; los métodos activos sin uso quedan fuera.
        var cashTransactionActivityMethodIds = await _context.CashTransactions
            .AsNoTracking()
            .Where(ct => ct.PaymentMethodId != null
                && ct.TransactionTime >= startUtc
                && ct.TransactionTime < endUtc)
            .Select(ct => ct.PaymentMethodId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken);
        methodsWithActivity.UnionWith(cashTransactionActivityMethodIds);

        var openSessionsInWindow = await _context.CashDrawerSessions
            .AsNoTracking()
            .Where(session => session.Status == CashDrawerStatus.Open
                && session.OpenedAt >= startUtc
                && session.OpenedAt < endUtc)
            .Select(session => new
            {
                session.Id,
                session.OpeningBalanceLocal,
                session.OpeningBalanceUsd
            })
            .ToListAsync(cancellationToken);
        foreach (var openSession in openSessionsInWindow)
        {
            var sessionOpeningRows = await _context.CashDrawerSessionMethodBalances
                .AsNoTracking()
                .Where(balance => balance.CashDrawerSessionId == openSession.Id)
                .Select(balance => new { balance.PaymentMethodId, balance.OpeningAmount })
                .ToListAsync(cancellationToken);
            if (sessionOpeningRows.Count > 0)
            {
                foreach (var row in sessionOpeningRows.Where(row => row.OpeningAmount > 0m))
                {
                    methodsWithActivity.Add(row.PaymentMethodId);
                }
            }
            else
            {
                // Legacy session without per-method rows: mark the methods that would receive
                // its opening headers under the same currency fallback used by blind closures.
                var physicalMethods = allMethods.Where(method => method.IsCash).ToList();
                if (ClosureTolerancePolicy.IsUsdCurrency(localCurrency))
                {
                    var usdMethod = physicalMethods.FirstOrDefault(method =>
                        ClosureTolerancePolicy.IsUsdCurrency(
                            PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name)));
                    if (usdMethod is not null && openSession.OpeningBalanceLocal > 0m)
                    {
                        methodsWithActivity.Add(usdMethod.Id);
                    }
                }
                else
                {
                    var localMethod = physicalMethods.FirstOrDefault(method =>
                        !ClosureTolerancePolicy.IsUsdCurrency(
                            PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name))
                        && string.Equals(
                            PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name),
                            localCurrency,
                            StringComparison.OrdinalIgnoreCase))
                        ?? physicalMethods.FirstOrDefault(method =>
                            !ClosureTolerancePolicy.IsUsdCurrency(
                                PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name)));
                    if (localMethod is not null && openSession.OpeningBalanceLocal > 0m)
                    {
                        methodsWithActivity.Add(localMethod.Id);
                    }

                    var usdMethod = physicalMethods.FirstOrDefault(method =>
                        ClosureTolerancePolicy.IsUsdCurrency(
                            PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name)));
                    if (usdMethod is not null && openSession.OpeningBalanceUsd > 0m)
                    {
                        methodsWithActivity.Add(usdMethod.Id);
                    }
                }
            }
        }

        // Caja chica: cada gasto Active de la ventana se deduce UNA vez del método cash de su
        // moneda exacta (sin heurística del primer efectivo). Cancelados y su reversa netean cero
        // y no participan del esperado ni del renglón OPEX.
        var pettyCashExpenses = await _context.PettyCashExpenses
            .AsNoTracking()
            .Where(expense => expense.Status == PettyCashStatus.Active
                && expense.CreatedAtUtc >= startUtc
                && expense.CreatedAtUtc < endUtc)
            .Select(expense => new PettyCashExpenseAmount(expense.Currency, expense.AmountBsS, expense.AmountUsd))
            .ToListAsync(cancellationToken);

        foreach (var pettyCashDeduction in ResolvePettyCashDeductions(pettyCashExpenses, allMethods, localCurrency))
        {
            methodsWithActivity.Add(pettyCashDeduction.Key);
            expectedByMethod[pettyCashDeduction.Key] =
                expectedByMethod.GetValueOrDefault(pettyCashDeduction.Key) - pettyCashDeduction.Value.AmountBsS;
            expectedUsdByMethod[pettyCashDeduction.Key] =
                expectedUsdByMethod.GetValueOrDefault(pettyCashDeduction.Key) - pettyCashDeduction.Value.AmountUsd;
            if (pettyCashDeduction.Value.MissingNativeUsd)
            {
                methodsWithMissingNativeUsd.Add(pettyCashDeduction.Key);
            }
        }

        var relevantMethods = allMethods
            .Where(p => p.IsActive
                || expectedByMethod.ContainsKey(p.Id)
                || expectedUsdByMethod.ContainsKey(p.Id)
                || methodsWithActivity.Contains(p.Id)
                || p.Id == firstCashMethodId)
            .ToList();

        return relevantMethods
            .Select(method =>
            {
                // 8.211-T3b2 (S8): la moneda persistida manda; el nombre solo es fallback legacy.
                string methodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name);
                bool isCash = method.IsCash;
                decimal expectedBsS = expectedByMethod.GetValueOrDefault(method.Id);
                decimal expectedNativeUsd = expectedUsdByMethod.GetValueOrDefault(method.Id);
                // Los métodos electrónicos son solo cobros entrantes: nunca quedan negativos por
                // salidas legadas o reclasificaciones de la ventana.
                if (!isCash)
                {
                    expectedBsS = Math.Max(0m, expectedBsS);
                    expectedNativeUsd = Math.Max(0m, expectedNativeUsd);
                }

                decimal? nativeUsd = methodCurrency == PaymentMethodCurrencyResolver.Usd
                    && !methodsWithMissingNativeUsd.Contains(method.Id)
                    ? expectedNativeUsd
                    : null;

                // Single-rate closure valuation: USD expected totals are compared against the
                // closing-rate declaration, never against the historical Bs.S sum of each payment.
                decimal expectedBsSForClosure = methodCurrency == PaymentMethodCurrencyResolver.Usd
                    && nativeUsd.HasValue
                    && closingExchangeRate is > 0m
                        ? PricingCalculator.ToBsS(nativeUsd.Value, closingExchangeRate.Value)
                        : expectedBsS;

                return new ExpectedTotalDto
                {
                    PaymentMethodId = method.Id,
                    PaymentMethodName = method.Name,
                    ExpectedAmountBsS = expectedBsSForClosure,
                    ExpectedAmountUsd = nativeUsd,
                    PaymentMethodCurrency = methodCurrency,
                    IsCash = isCash,
                    HasActivity = methodsWithActivity.Contains(method.Id)
                };
            })
            .ToList();
    }

    /// <summary>
    /// Atribución explícita de la caja chica por moneda. <see cref="PettyCashCurrency.BsS"/> es el
    /// efectivo local del perfil (COP en Dual USD/COP) y <see cref="PettyCashCurrency.Usd"/> la
    /// gaveta dólar. Si no existe un método de efectivo de la moneda del gasto se omite solo esa
    /// deducción (fail-safe) y se registra el aviso; entre métodos de la misma moneda se usa el de
    /// menor Id, el mismo criterio de PettyCashService.
    /// </summary>
    private static Dictionary<int, (decimal AmountBsS, decimal AmountUsd, bool MissingNativeUsd)> ResolvePettyCashDeductions(
        IReadOnlyList<PettyCashExpenseAmount> expenses,
        IReadOnlyList<PaymentMethod> methods,
        string localCurrency)
    {
        var deductions = new Dictionary<int, (decimal AmountBsS, decimal AmountUsd, bool MissingNativeUsd)>();

        foreach (var currencyGroup in expenses.GroupBy(expense => expense.Currency))
        {
            string expectedCurrency = currencyGroup.Key == PettyCashCurrency.Usd
                ? PaymentMethodCurrencyResolver.Usd
                : localCurrency;

            PaymentMethod? target = methods
                .Where(method => method.IsCash
                    && MonetaryRateResolver.IsSameCurrency(
                        PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name),
                        expectedCurrency))
                .OrderBy(method => method.Id)
                .FirstOrDefault();

            if (target is null)
            {
                Core.Logging.AppLogger.LogWarn(
                    $"[DailyClosureService] No existe un método de pago de efectivo {expectedCurrency} para atribuir la caja chica del cierre; se omite la deducción de {currencyGroup.Sum(expense => expense.AmountBsS):0.00} {localCurrency}.",
                    "DailyClosure");
                continue;
            }

            deductions[target.Id] = (
                currencyGroup.Sum(expense => expense.AmountBsS),
                currencyGroup.Sum(expense => expense.AmountUsd),
                currencyGroup.Any(expense => expense.AmountUsd == 0m && expense.AmountBsS != 0m));
        }

        return deductions;
    }

    /// <summary>Proyección liviana del gasto para el cálculo del esperado del cierre.</summary>
    private sealed record PettyCashExpenseAmount(PettyCashCurrency Currency, decimal AmountBsS, decimal AmountUsd);

    // Model A (S4): per-cashier breakdown of a persisted closure. The money sources and their
    // dedup/exclusion rules mirror GetExpectedTotalsForWindowAsync exactly (sale payments by
    // real payment date with the legacy floor fallback, voided-credit rule, incoming non-cash
    // advances only, then the physical ledger without SalePayment-Income / CreditPayment /
    // PettyCash*), partitioned by the attributed user instead of by method. Electronic refunds
    // and electronic change outflows stay out of incoming expected totals. Petty cash deducts
    // once through PettyCashExpenses (their ledger rows are excluded), and refund rows feed only
    // the returns bucket because their payout already flows through the physical ledger
    // contributions or the dedicated refunds audit — subtracting them again would double count.
    public async Task<DailyClosureCashierBreakdownDto?> GetCashierBreakdownByClosureIdAsync(
        int closureId,
        CancellationToken cancellationToken = default)
    {
        var closure = await LoadClosureEntityAsync(closureId, cancellationToken);
        return closure is null ? null : await BuildCashierBreakdownAsync(closure, cancellationToken);
    }

    public async Task<DailyClosureCashierBreakdownDto?> GetCashierBreakdownByDateAsync(
        DateOnly localDate,
        CancellationToken cancellationToken = default)
    {
        var tz = await ResolveClosureTimeZoneAsync(cancellationToken);
        var startOfDayUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localDate.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified),
            tz);
        var endExclusiveUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localDate.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified),
            tz);

        var closure = await _context.DailyClosures
            .AsNoTracking()
            .AsSplitQuery()
            .Include(dc => dc.Details)
            .ThenInclude(detail => detail.PaymentMethod)
            .Where(dc => dc.ClosureDate >= startOfDayUtc && dc.ClosureDate < endExclusiveUtc)
            .OrderByDescending(dc => dc.ClosureDate)
            .ThenByDescending(dc => dc.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return closure is null ? null : await BuildCashierBreakdownAsync(closure, cancellationToken);
    }

    private sealed record CashTransactionBreakdownRow(
        int Id,
        CashTransactionType Type,
        CashTransactionSource Source,
        decimal AmountLocal,
        decimal AmountUsd,
        int? PaymentMethodId,
        bool IsPhysicalCash,
        int? SaleId,
        int? PettyCashExpenseId,
        DateTime TransactionTime);

    private sealed class CashierBreakdownAccumulator
    {
        public HashSet<int> SaleIds { get; } = new();
        public decimal GrossSalesLocal { get; set; }
        public decimal GrossSalesUsd { get; set; }
        public decimal CollectionsLocal { get; set; }
        public decimal CollectionsUsd { get; set; }
        public int ReturnsCount { get; set; }
        public decimal ReturnsLocal { get; set; }
        public decimal ReturnsUsd { get; set; }
        public decimal PettyCashLocal { get; set; }
        public decimal PettyCashUsd { get; set; }
        public decimal NetExpectedLocal { get; set; }
        public decimal NetExpectedUsd { get; set; }
        public decimal GrossInvoiceSalesLocal { get; set; }
        public decimal GrossInvoiceSalesUsd { get; set; }
        public decimal RoundingGainLocal { get; set; }
        public decimal RoundingGainUsd { get; set; }
        public decimal RoundingShortfallLocal { get; set; }
        public decimal RoundingShortfallUsd { get; set; }
        public decimal NetRoundingAdjustmentLocal { get; set; }
        public decimal NetRoundingAdjustmentUsd { get; set; }
        public Dictionary<int, decimal> MethodNativeAmounts { get; } = new();
    }

    private sealed class ShiftRoundingSaleRow
    {
        public int? CashierId { get; init; }
        public decimal TotalBsS { get; init; }
        public decimal TotalUSD { get; init; }
        public decimal AppliedRate { get; init; }
        public decimal RoundingAdjustment { get; init; }
        public decimal FinalPaidAmountBsS { get; init; }
        public bool HasReceivable { get; init; }
    }

    private sealed record ShiftRoundingSummary(
        decimal GrossInvoiceSalesBsS,
        decimal GrossInvoiceSalesUsd,
        decimal RoundingGainBsS,
        decimal RoundingGainUsd,
        decimal RoundingShortfallBsS,
        decimal RoundingShortfallUsd,
        decimal NetRoundingAdjustmentBsS,
        decimal NetRoundingAdjustmentUsd);

    private sealed record ShiftRoundingContribution(
        decimal GrossLocal,
        decimal GrossUsd,
        decimal GainLocal,
        decimal GainUsd,
        decimal ShortfallLocal,
        decimal ShortfallUsd,
        decimal NetLocal,
        decimal NetUsd);

    /// <summary>
    /// Persisted issued sales of the shift window for the informational billing/rounding summary.
    /// Credit sales are included in the nominal invoiced total but never contribute cash rounding:
    /// their stored RoundingAdjustment holds the financed remainder, not a settling residual.
    /// </summary>
    private async Task<List<ShiftRoundingSaleRow>> LoadShiftInvoiceSalesAsync(
        DateTime startUtc,
        DateTime endUtc,
        bool endInclusive,
        CancellationToken cancellationToken)
    {
        var query = _context.Sales
            .AsNoTracking()
            .Where(sale =>
                sale.SaleType == SaleType.Merchandise
                && sale.InvoiceNumber != null
                && sale.Status == SaleStatus.Completed
                && sale.CancelledAtUtc == null
                && sale.Date >= startUtc);
        query = endInclusive
            ? query.Where(sale => sale.Date <= endUtc)
            : query.Where(sale => sale.Date < endUtc);

        return await query
            .Select(sale => new ShiftRoundingSaleRow
            {
                CashierId = sale.CashierId,
                TotalBsS = sale.TotalBsS,
                TotalUSD = sale.TotalUSD,
                AppliedRate = sale.AppliedRate,
                RoundingAdjustment = sale.RoundingAdjustment,
                FinalPaidAmountBsS = sale.FinalPaidAmountBsS,
                HasReceivable = _context.Receivables.Any(receivable => receivable.SaleId == sale.Id)
            })
            .ToListAsync(cancellationToken);
    }

    private static ShiftRoundingContribution ComputeShiftRoundingContribution(ShiftRoundingSaleRow row)
    {
        var grossUsd = PricingCalculator.EffectiveUsdFromBsS(row.TotalBsS, row.AppliedRate, row.TotalUSD);
        var rounding = row.HasReceivable ? 0m : row.RoundingAdjustment;
        if (rounding == 0m
            && !row.HasReceivable
            && row.FinalPaidAmountBsS > 0m
            && row.FinalPaidAmountBsS < row.TotalBsS)
        {
            rounding = row.FinalPaidAmountBsS - row.TotalBsS;
        }

        var roundingUsd = rounding != 0m && row.AppliedRate > 0m
            ? PricingCalculator.ToUSD(rounding, row.AppliedRate, decimals: 4)
            : 0m;
        var gainLocal = rounding > 0m ? rounding : 0m;
        var gainUsd = roundingUsd > 0m ? roundingUsd : 0m;
        var shortfallLocal = rounding < 0m ? -rounding : 0m;
        var shortfallUsd = roundingUsd < 0m ? -roundingUsd : 0m;

        return new ShiftRoundingContribution(
            row.TotalBsS,
            grossUsd,
            gainLocal,
            gainUsd,
            shortfallLocal,
            shortfallUsd,
            gainLocal - shortfallLocal,
            gainUsd - shortfallUsd);
    }

    private async Task<ShiftRoundingSummary> BuildShiftRoundingSummaryAsync(
        DateTime startUtc,
        DateTime endUtc,
        bool endInclusive,
        CancellationToken cancellationToken)
    {
        var rows = await LoadShiftInvoiceSalesAsync(startUtc, endUtc, endInclusive, cancellationToken);
        var grossLocal = 0m;
        var grossUsd = 0m;
        var gainLocal = 0m;
        var gainUsd = 0m;
        var shortfallLocal = 0m;
        var shortfallUsd = 0m;
        foreach (var row in rows)
        {
            var contribution = ComputeShiftRoundingContribution(row);
            grossLocal += contribution.GrossLocal;
            grossUsd += contribution.GrossUsd;
            gainLocal += contribution.GainLocal;
            gainUsd += contribution.GainUsd;
            shortfallLocal += contribution.ShortfallLocal;
            shortfallUsd += contribution.ShortfallUsd;
        }

        return new ShiftRoundingSummary(
            grossLocal,
            grossUsd,
            gainLocal,
            gainUsd,
            shortfallLocal,
            shortfallUsd,
            gainLocal - shortfallLocal,
            gainUsd - shortfallUsd);
    }

    private static DailyClosureResponseDto ApplyShiftRoundingSummary(
        DailyClosureResponseDto dto,
        ShiftRoundingSummary summary) => dto with
        {
            GrossInvoiceSalesBsS = summary.GrossInvoiceSalesBsS,
            GrossInvoiceSalesUsd = summary.GrossInvoiceSalesUsd,
            RoundingGainBsS = summary.RoundingGainBsS,
            RoundingGainUsd = summary.RoundingGainUsd,
            RoundingShortfallBsS = summary.RoundingShortfallBsS,
            RoundingShortfallUsd = summary.RoundingShortfallUsd,
            NetRoundingAdjustmentBsS = summary.NetRoundingAdjustmentBsS,
            NetRoundingAdjustmentUsd = summary.NetRoundingAdjustmentUsd
        };

    private async Task<DailyClosureResponseDto> EnrichClosureRoundingSummaryAsync(
        DailyClosureResponseDto dto,
        DailyClosure closure,
        CancellationToken cancellationToken)
    {
        var (startUtc, effectiveEndUtc, endInclusive) = await ResolvePersistedClosureWindowAsync(closure, cancellationToken);
        var summary = await BuildShiftRoundingSummaryAsync(startUtc, effectiveEndUtc, endInclusive, cancellationToken);
        return ApplyShiftRoundingSummary(dto, summary);
    }

    private async Task<DailyClosureCashierBreakdownDto> BuildCashierBreakdownAsync(
        DailyClosure closure,
        CancellationToken cancellationToken)
    {
        var (startUtc, effectiveEndUtc, endInclusive) = await ResolvePersistedClosureWindowAsync(closure, cancellationToken);
        bool InWindow(DateTime timestampUtc)
            => timestampUtc >= startUtc && (endInclusive ? timestampUtc <= effectiveEndUtc : timestampUtc < effectiveEndUtc);

        MonetaryProfileDto? monetaryProfile = await GetMonetaryProfileAsync(cancellationToken);
        string localCurrency = MonetaryRateResolver.ResolveLocalCurrency(monetaryProfile);
        DateTime voidCutoffUtc = effectiveEndUtc;

        var allMethods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(p => !p.IsDeleted)
            .OrderBy(p => p.DisplayOrder)
            .ThenBy(p => p.Name)
            .ToListAsync(cancellationToken);
        var methodsById = allMethods.ToDictionary(method => method.Id);
        var currencyByMethodId = allMethods.ToDictionary(
            method => method.Id,
            method => PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name));
        var firstCashMethodId = allMethods.FirstOrDefault(p => p.IsActive && p.IsCash)?.Id
            ?? allMethods.FirstOrDefault(p => p.IsCash)?.Id;

        var buckets = new Dictionary<int, CashierBreakdownAccumulator>();
        var unattributedBucket = new CashierBreakdownAccumulator();

        CashierBreakdownAccumulator BucketFor(int? userId)
        {
            if (userId is null)
            {
                return unattributedBucket;
            }

            if (!buckets.TryGetValue(userId.Value, out var accumulator))
            {
                accumulator = new CashierBreakdownAccumulator();
                buckets[userId.Value] = accumulator;
            }

            return accumulator;
        }

        void AddContribution(int? userId, int? paymentMethodId, decimal amountLocal, decimal amountUsd)
        {
            var accumulator = BucketFor(userId);
            accumulator.NetExpectedLocal += amountLocal;
            accumulator.NetExpectedUsd += amountUsd;
            if (paymentMethodId is int methodId
                && currencyByMethodId.TryGetValue(methodId, out string? currencyCode))
            {
                decimal nativeAmount = string.Equals(currencyCode, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal)
                    ? amountUsd
                    : amountLocal;
                accumulator.MethodNativeAmounts[methodId] =
                    accumulator.MethodNativeAmounts.GetValueOrDefault(methodId) + nativeAmount;
            }
        }

        // Sale payments by real payment date; legacy rows below the floor fall back to the
        // sale date (same rule as the expected totals). SQL uses a superset window and the
        // exact inclusive/exclusive end is applied in memory.
        var salePaymentRows = await _context.SalePayments
            .AsNoTracking()
            .Where(sp => sp.Sale != null
                && sp.PaymentMethodId != null
                && ((sp.CreatedAt >= startUtc && sp.CreatedAt <= effectiveEndUtc)
                    || (sp.CreatedAt < LegacyPaymentTimestampFloor
                        && sp.Sale.Date >= startUtc
                        && sp.Sale.Date <= effectiveEndUtc)))
            .Select(sp => new
            {
                sp.SaleId,
                CashierId = sp.Sale!.CashierId,
                PaymentMethodId = sp.PaymentMethodId!.Value,
                sp.Amount,
                sp.AmountBsS,
                sp.CreatedAt,
                SaleDate = sp.Sale!.Date
            })
            .ToListAsync(cancellationToken);

        foreach (var row in salePaymentRows)
        {
            DateTime timestampUtc = row.CreatedAt < LegacyPaymentTimestampFloor ? row.SaleDate : row.CreatedAt;
            if (!InWindow(timestampUtc))
            {
                continue;
            }

            var accumulator = BucketFor(row.CashierId);
            accumulator.SaleIds.Add(row.SaleId);
            accumulator.GrossSalesLocal += row.AmountBsS;
            accumulator.GrossSalesUsd += row.Amount;
            AddContribution(row.CashierId, row.PaymentMethodId, row.AmountBsS, row.Amount);
        }

        // Receivable (CxC) collections, with the same voided-payment rule as the expected totals.
        var creditPaymentRows = await _context.ReceivablePayments
            .AsNoTracking()
            .Where(payment => payment.PaymentMethodId != null
                && payment.ReceivedAtUtc >= startUtc
                && payment.ReceivedAtUtc <= effectiveEndUtc
                && (!payment.IsVoided
                    || payment.CashTransactionId != null
                    || (payment.VoidedAtUtc.HasValue && payment.VoidedAtUtc.Value >= voidCutoffUtc)))
            .Select(payment => new
            {
                payment.ReceivedByUserId,
                PaymentMethodId = payment.PaymentMethodId!.Value,
                payment.AmountBsS,
                payment.AmountUSD,
                payment.ReceivedAtUtc
            })
            .ToListAsync(cancellationToken);

        foreach (var row in creditPaymentRows)
        {
            if (!InWindow(row.ReceivedAtUtc))
            {
                continue;
            }

            var accumulator = BucketFor(row.ReceivedByUserId);
            accumulator.CollectionsLocal += row.AmountBsS;
            accumulator.CollectionsUsd += row.AmountUSD;
            AddContribution(row.ReceivedByUserId, row.PaymentMethodId, row.AmountBsS, row.AmountUSD);
        }

        // Ledger movements classified exactly like the expected totals: non-cash advances and
        // electronic credit refunds by their own method; the physical ledger without the
        // SalePayment-Income / CreditPayment / PettyCash* sources already counted elsewhere.
        var cashTransactionRows = await _context.CashTransactions
            .AsNoTracking()
            .Where(ct => ct.TransactionTime >= startUtc && ct.TransactionTime <= effectiveEndUtc)
            .Select(ct => new CashTransactionBreakdownRow(
                ct.Id,
                ct.Type,
                ct.Source,
                ct.AmountLocal,
                ct.AmountUsd,
                ct.PaymentMethodId,
                ct.IsPhysicalCash,
                ct.SaleId,
                ct.PettyCashExpenseId,
                ct.TransactionTime))
            .ToListAsync(cancellationToken);
        var inWindowCashTransactions = cashTransactionRows
            .Where(row => InWindow(row.TransactionTime))
            .ToList();

        var cashTransactionIds = inWindowCashTransactions.Select(row => row.Id).ToList();
        var saleCashierBySaleId = new Dictionary<int, int?>();
        var referencedSaleIds = inWindowCashTransactions
            .Where(row => row.SaleId.HasValue)
            .Select(row => row.SaleId!.Value)
            .Distinct()
            .ToList();
        if (referencedSaleIds.Count > 0)
        {
            var saleRows = await _context.Sales
                .AsNoTracking()
                .Where(sale => referencedSaleIds.Contains(sale.Id))
                .Select(sale => new { sale.Id, sale.CashierId })
                .ToListAsync(cancellationToken);
            foreach (var saleRow in saleRows)
            {
                saleCashierBySaleId[saleRow.Id] = saleRow.CashierId;
            }
        }

        var pettyCreatorByExpenseId = new Dictionary<int, int>();
        var referencedPettyExpenseIds = inWindowCashTransactions
            .Where(row => row.PettyCashExpenseId.HasValue)
            .Select(row => row.PettyCashExpenseId!.Value)
            .Distinct()
            .ToList();
        if (referencedPettyExpenseIds.Count > 0)
        {
            var pettyRows = await _context.PettyCashExpenses
                .AsNoTracking()
                .Where(expense => referencedPettyExpenseIds.Contains(expense.Id))
                .Select(expense => new { expense.Id, expense.CreatedByUserId })
                .ToListAsync(cancellationToken);
            foreach (var pettyRow in pettyRows)
            {
                pettyCreatorByExpenseId[pettyRow.Id] = pettyRow.CreatedByUserId;
            }
        }

        async Task<Dictionary<int, int>> ResolveLinkedUsersAsync<T>(
            IQueryable<T> query,
            Func<T, int> transactionIdOf,
            Func<T, int?> userIdOf)
        {
            var rows = await query.ToListAsync(cancellationToken);
            var linked = new Dictionary<int, int>();
            foreach (var row in rows)
            {
                if (userIdOf(row) is int linkedUserId)
                {
                    linked.TryAdd(transactionIdOf(row), linkedUserId);
                }
            }

            return linked;
        }

        Dictionary<int, int> creditMovementUserByTransaction = new();
        Dictionary<int, int> receivableUserByTransaction = new();
        Dictionary<int, int> creditReturnUserByTransaction = new();
        Dictionary<int, int> salesReturnUserByTransaction = new();
        if (cashTransactionIds.Count > 0)
        {
            creditMovementUserByTransaction = await ResolveLinkedUsersAsync(
                _context.CustomerCreditMovements
                    .AsNoTracking()
                    .Where(movement => movement.CashTransactionId != null && cashTransactionIds.Contains(movement.CashTransactionId.Value))
                    .Select(movement => new { TransactionId = movement.CashTransactionId!.Value, movement.UserId }),
                row => row.TransactionId,
                row => (int?)row.UserId);
            receivableUserByTransaction = await ResolveLinkedUsersAsync(
                _context.ReceivablePayments
                    .AsNoTracking()
                    .Where(payment => payment.CashTransactionId != null && cashTransactionIds.Contains(payment.CashTransactionId.Value))
                    .Select(payment => new { TransactionId = payment.CashTransactionId!.Value, payment.ReceivedByUserId }),
                row => row.TransactionId,
                row => row.ReceivedByUserId);
            creditReturnUserByTransaction = await ResolveLinkedUsersAsync(
                _context.CreditReturns
                    .AsNoTracking()
                    .Where(returnRow => returnRow.CashTransactionId != null && cashTransactionIds.Contains(returnRow.CashTransactionId.Value))
                    .Select(returnRow => new { TransactionId = returnRow.CashTransactionId!.Value, returnRow.CreatedByUserId }),
                row => row.TransactionId,
                row => row.CreatedByUserId);
            salesReturnUserByTransaction = await ResolveLinkedUsersAsync(
                _context.SalesReturns
                    .AsNoTracking()
                    .Where(returnRow => returnRow.RefundCashTransactionId != null && cashTransactionIds.Contains(returnRow.RefundCashTransactionId.Value))
                    .Select(returnRow => new { TransactionId = returnRow.RefundCashTransactionId!.Value, returnRow.CreatedByUserId }),
                row => row.TransactionId,
                row => row.CreatedByUserId);
        }

        int? ResolveCashTransactionUser(CashTransactionBreakdownRow row)
        {
            if (row.SaleId is int saleId
                && saleCashierBySaleId.TryGetValue(saleId, out int? saleCashierId))
            {
                return saleCashierId;
            }

            if (row.PettyCashExpenseId is int pettyExpenseId
                && pettyCreatorByExpenseId.TryGetValue(pettyExpenseId, out int pettyCreatorId))
            {
                return pettyCreatorId;
            }

            if (creditMovementUserByTransaction.TryGetValue(row.Id, out int creditMovementUserId))
            {
                return creditMovementUserId;
            }

            if (receivableUserByTransaction.TryGetValue(row.Id, out int receivableUserId))
            {
                return receivableUserId;
            }

            if (creditReturnUserByTransaction.TryGetValue(row.Id, out int creditReturnUserId))
            {
                return creditReturnUserId;
            }

            if (salesReturnUserByTransaction.TryGetValue(row.Id, out int salesReturnUserId))
            {
                return salesReturnUserId;
            }

            return null;
        }

        foreach (var movement in cashTransactionRows)
        {
            if (!InWindow(movement.TransactionTime))
            {
                continue;
            }

            if (!movement.IsPhysicalCash)
            {
                if (movement.PaymentMethodId is null)
                {
                    continue;
                }

                // Same incoming-only rule as expected totals: only incoming non-cash customer
                // advances contribute; electronic refunds/change outflows are never netted.
                bool isIncomingAdvance = movement.Source == CashTransactionSource.CustomerAdvance
                    && movement.Type == CashTransactionType.Income;
                if (!isIncomingAdvance)
                {
                    continue;
                }

                AddContribution(ResolveCashTransactionUser(movement), movement.PaymentMethodId, movement.AmountLocal, movement.AmountUsd);
                continue;
            }

            if (movement.Source is CashTransactionSource.Opening or CashTransactionSource.Closing)
            {
                continue;
            }

            if (movement.Source == CashTransactionSource.CreditPayment)
            {
                continue;
            }

            if (movement.Source == CashTransactionSource.SalePayment
                && movement.Type == CashTransactionType.Income)
            {
                continue;
            }

            if (movement.Source is CashTransactionSource.PettyCashExpense or CashTransactionSource.PettyCashReversal)
            {
                continue;
            }

            decimal signedAmount = movement.Type == CashTransactionType.Expense ? -movement.AmountLocal : movement.AmountLocal;
            decimal signedUsdAmount = movement.Type == CashTransactionType.Expense ? -movement.AmountUsd : movement.AmountUsd;
            int? attributedMethodId = movement.PaymentMethodId ?? firstCashMethodId;
            AddContribution(ResolveCashTransactionUser(movement), attributedMethodId, signedAmount, signedUsdAmount);
        }

        // Petty cash: each Active expense deducts once from the cash method of its own currency
        // (lowest Id, same rule as ResolvePettyCashDeductions); the ledger rows are excluded above.
        var pettyCashRows = await _context.PettyCashExpenses
            .AsNoTracking()
            .Where(expense => expense.Status == PettyCashStatus.Active
                && expense.CreatedAtUtc >= startUtc
                && expense.CreatedAtUtc <= effectiveEndUtc)
            .Select(expense => new
            {
                expense.CreatedByUserId,
                expense.Currency,
                expense.AmountBsS,
                expense.AmountUsd,
                expense.CreatedAtUtc
            })
            .ToListAsync(cancellationToken);

        foreach (var expense in pettyCashRows)
        {
            if (!InWindow(expense.CreatedAtUtc))
            {
                continue;
            }

            var accumulator = BucketFor(expense.CreatedByUserId);
            accumulator.PettyCashLocal += expense.AmountBsS;
            accumulator.PettyCashUsd += expense.AmountUsd;

            string expectedCurrency = expense.Currency == PettyCashCurrency.Usd
                ? PaymentMethodCurrencyResolver.Usd
                : localCurrency;
            var targetMethod = allMethods
                .Where(method => method.IsCash
                    && MonetaryRateResolver.IsSameCurrency(
                        PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name),
                        expectedCurrency))
                .OrderBy(method => method.Id)
                .FirstOrDefault();
            if (targetMethod is not null)
            {
                AddContribution(expense.CreatedByUserId, targetMethod.Id, -expense.AmountBsS, -expense.AmountUsd);
            }
        }

        // Returns bucket: payout snapshots of sales/credit returns in the window (informational;
        // the money itself already counted through the ledger contributions above).
        var salesReturnRows = await _context.SalesReturns
            .AsNoTracking()
            .Where(returnRow => returnRow.CreatedAtUtc >= startUtc && returnRow.CreatedAtUtc <= effectiveEndUtc)
            .Select(returnRow => new
            {
                returnRow.CreatedByUserId,
                returnRow.RefundedLocal,
                returnRow.RefundedUsd,
                returnRow.CreatedAtUtc
            })
            .ToListAsync(cancellationToken);

        foreach (var returnRow in salesReturnRows)
        {
            if (!InWindow(returnRow.CreatedAtUtc))
            {
                continue;
            }

            var accumulator = BucketFor(returnRow.CreatedByUserId);
            accumulator.ReturnsCount++;
            accumulator.ReturnsLocal += returnRow.RefundedLocal;
            accumulator.ReturnsUsd += returnRow.RefundedUsd;
        }

        var creditReturnRows = await _context.CreditReturns
            .AsNoTracking()
            .Where(returnRow => returnRow.CreatedAtUtc >= startUtc && returnRow.CreatedAtUtc <= effectiveEndUtc)
            .Select(returnRow => new
            {
                returnRow.CreatedByUserId,
                returnRow.RefundedBsS,
                returnRow.RefundedUSD,
                returnRow.CreatedAtUtc
            })
            .ToListAsync(cancellationToken);

        foreach (var returnRow in creditReturnRows)
        {
            if (!InWindow(returnRow.CreatedAtUtc))
            {
                continue;
            }

            var accumulator = BucketFor(returnRow.CreatedByUserId);
            accumulator.ReturnsCount++;
            accumulator.ReturnsLocal += returnRow.RefundedBsS;
            accumulator.ReturnsUsd += returnRow.RefundedUSD;
        }

        // Informational billing vs. cash-rounding summary per attributed cashier.
        var invoiceSaleRows = await LoadShiftInvoiceSalesAsync(
            startUtc, effectiveEndUtc, endInclusive, cancellationToken);
        foreach (var saleRow in invoiceSaleRows)
        {
            var contribution = ComputeShiftRoundingContribution(saleRow);
            var accumulator = BucketFor(saleRow.CashierId);
            accumulator.GrossInvoiceSalesLocal += contribution.GrossLocal;
            accumulator.GrossInvoiceSalesUsd += contribution.GrossUsd;
            accumulator.RoundingGainLocal += contribution.GainLocal;
            accumulator.RoundingGainUsd += contribution.GainUsd;
            accumulator.RoundingShortfallLocal += contribution.ShortfallLocal;
            accumulator.RoundingShortfallUsd += contribution.ShortfallUsd;
            accumulator.NetRoundingAdjustmentLocal += contribution.NetLocal;
            accumulator.NetRoundingAdjustmentUsd += contribution.NetUsd;
        }

        // Identities resolve ignoring query filters so historical actors stay named.
        var identityByUserId = new Dictionary<int, (string Name, string? Cedula)>();
        var bucketUserIds = buckets.Keys.Distinct().ToList();
        if (bucketUserIds.Count > 0)
        {
            var identityRows = await _context.Users
                .AsNoTracking()
                .IgnoreQueryFilters()
                .Where(user => bucketUserIds.Contains(user.Id))
                .Select(user => new { user.Id, user.Name, user.FullName, user.Cedula, user.Username })
                .ToListAsync(cancellationToken);
            foreach (var identity in identityRows)
            {
                string displayName = !string.IsNullOrWhiteSpace(identity.Name)
                    ? identity.Name
                    : !string.IsNullOrWhiteSpace(identity.FullName)
                        ? identity.FullName
                        : identity.Username;
                string? cedula = !string.IsNullOrWhiteSpace(identity.Cedula)
                    ? identity.Cedula
                    : (!string.IsNullOrWhiteSpace(identity.Username) ? identity.Username : null);
                identityByUserId[identity.Id] = (displayName, cedula);
            }
        }

        CashierBreakdownUserDto ToDto(int? userId, CashierBreakdownAccumulator accumulator, string? forcedName = null)
        {
            string cashierName;
            string? cashierCedula = null;
            if (forcedName is not null)
            {
                cashierName = forcedName;
            }
            else if (userId is null)
            {
                cashierName = "Sin atribuir";
            }
            else if (identityByUserId.TryGetValue(userId.Value, out var identity))
            {
                cashierName = identity.Name;
                cashierCedula = identity.Cedula;
            }
            else
            {
                cashierName = $"Usuario #{userId.Value}";
            }

            var methodBreakdown = accumulator.MethodNativeAmounts
                .Select(entry => (Method: methodsById.GetValueOrDefault(entry.Key), Amount: entry.Value))
                .Where(entry => entry.Method is not null)
                .OrderBy(entry => entry.Method!.DisplayOrder)
                .ThenBy(entry => entry.Method!.Name, StringComparer.OrdinalIgnoreCase)
                .Select(entry => new CashierBreakdownMethodDto
                {
                    PaymentMethod = entry.Method!.Name,
                    CurrencyCode = currencyByMethodId[entry.Method.Id],
                    ExpectedAmount = entry.Amount
                })
                .ToList();

            return new CashierBreakdownUserDto
            {
                UserId = userId,
                CashierName = cashierName,
                CashierCedula = cashierCedula,
                SalesCount = accumulator.SaleIds.Count,
                GrossSalesLocal = accumulator.GrossSalesLocal,
                GrossSalesUsd = accumulator.GrossSalesUsd,
                CollectionsLocal = accumulator.CollectionsLocal,
                CollectionsUsd = accumulator.CollectionsUsd,
                ReturnsCount = accumulator.ReturnsCount,
                ReturnsLocal = accumulator.ReturnsLocal,
                ReturnsUsd = accumulator.ReturnsUsd,
                PettyCashLocal = accumulator.PettyCashLocal,
                PettyCashUsd = accumulator.PettyCashUsd,
                NetExpectedLocal = accumulator.NetExpectedLocal,
                NetExpectedUsd = accumulator.NetExpectedUsd,
                GrossInvoiceSalesLocal = accumulator.GrossInvoiceSalesLocal,
                GrossInvoiceSalesUsd = accumulator.GrossInvoiceSalesUsd,
                RoundingGainLocal = accumulator.RoundingGainLocal,
                RoundingGainUsd = accumulator.RoundingGainUsd,
                RoundingShortfallLocal = accumulator.RoundingShortfallLocal,
                RoundingShortfallUsd = accumulator.RoundingShortfallUsd,
                NetRoundingAdjustmentLocal = accumulator.NetRoundingAdjustmentLocal,
                NetRoundingAdjustmentUsd = accumulator.NetRoundingAdjustmentUsd,
                MethodBreakdown = methodBreakdown
            };
        }

        var users = buckets
            .Select(bucket => ToDto(bucket.Key, bucket.Value))
            .OrderBy(user => user.CashierName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(user => user.UserId)
            .ToList();

        var unattributed = ToDto(null, BucketFor(null));

        var grandTotalAccumulator = new CashierBreakdownAccumulator();
        foreach (var accumulator in buckets.Values.Append(unattributedBucket))
        {
            foreach (int saleId in accumulator.SaleIds)
            {
                grandTotalAccumulator.SaleIds.Add(saleId);
            }

            grandTotalAccumulator.GrossSalesLocal += accumulator.GrossSalesLocal;
            grandTotalAccumulator.GrossSalesUsd += accumulator.GrossSalesUsd;
            grandTotalAccumulator.CollectionsLocal += accumulator.CollectionsLocal;
            grandTotalAccumulator.CollectionsUsd += accumulator.CollectionsUsd;
            grandTotalAccumulator.ReturnsCount += accumulator.ReturnsCount;
            grandTotalAccumulator.ReturnsLocal += accumulator.ReturnsLocal;
            grandTotalAccumulator.ReturnsUsd += accumulator.ReturnsUsd;
            grandTotalAccumulator.PettyCashLocal += accumulator.PettyCashLocal;
            grandTotalAccumulator.PettyCashUsd += accumulator.PettyCashUsd;
            grandTotalAccumulator.NetExpectedLocal += accumulator.NetExpectedLocal;
            grandTotalAccumulator.NetExpectedUsd += accumulator.NetExpectedUsd;
            grandTotalAccumulator.GrossInvoiceSalesLocal += accumulator.GrossInvoiceSalesLocal;
            grandTotalAccumulator.GrossInvoiceSalesUsd += accumulator.GrossInvoiceSalesUsd;
            grandTotalAccumulator.RoundingGainLocal += accumulator.RoundingGainLocal;
            grandTotalAccumulator.RoundingGainUsd += accumulator.RoundingGainUsd;
            grandTotalAccumulator.RoundingShortfallLocal += accumulator.RoundingShortfallLocal;
            grandTotalAccumulator.RoundingShortfallUsd += accumulator.RoundingShortfallUsd;
            grandTotalAccumulator.NetRoundingAdjustmentLocal += accumulator.NetRoundingAdjustmentLocal;
            grandTotalAccumulator.NetRoundingAdjustmentUsd += accumulator.NetRoundingAdjustmentUsd;
            foreach (var entry in accumulator.MethodNativeAmounts)
            {
                grandTotalAccumulator.MethodNativeAmounts[entry.Key] =
                    grandTotalAccumulator.MethodNativeAmounts.GetValueOrDefault(entry.Key) + entry.Value;
            }
        }

        var storeGrandTotal = ToDto(null, grandTotalAccumulator, forcedName: "Total tienda");

        return new DailyClosureCashierBreakdownDto
        {
            ClosureId = closure.Id,
            ClosureDate = closure.ClosureDate,
            Observation = closure.Observation,
            WindowStartUtc = startUtc,
            WindowEndUtc = effectiveEndUtc,
            Users = users,
            Unattributed = unattributed,
            StoreGrandTotal = storeGrandTotal
        };
    }

    private async Task<(DateTime StartUtc, DateTime EndExclusiveUtc, int? SessionId, bool HasLaterOpenSession)> ResolveClosureWindowAsync(
        DateTime dateUtc,
        CancellationToken cancellationToken)
    {
        var lastClosure = await _context.DailyClosures
            .AsNoTracking()
            .OrderByDescending(dc => dc.ClosureDate)
            .FirstOrDefaultAsync(cancellationToken);

        var activeSession = await _context.CashDrawerSessions
            .AsNoTracking()
            .Where(s => s.Status == CashDrawerStatus.Open)
            .OrderByDescending(s => s.OpenedAt)
            .FirstOrDefaultAsync(cancellationToken);

        var (startUtc, endUtc) = ClosureWindowResolver.Resolve(
            dateUtc,
            activeSession?.OpenedAt,
            lastClosure?.ClosureDate,
            await ResolveClosureTimeZoneAsync(cancellationToken));

        // #4: Una sesión abierta cuya apertura es >= endUtc pertenece a un día posterior al del
        // cierre retroactivo; nunca debe anclarse, bloquearse ni cerrarse desde esta ventana.
        bool activeSessionBelongsToWindow = activeSession is not null && activeSession.OpenedAt < endUtc;
        bool hasLaterOpenSession = activeSession is not null && !activeSessionBelongsToWindow;

        // Quick win 8.188: la sesion abierta es la que el cierre cierra; su Id queda persistido
        // como ancla exacta del renglon OPEX al releer el cierre.
        return (startUtc, endUtc, activeSessionBelongsToWindow ? activeSession!.Id : null, hasLaterOpenSession);
    }

    public async Task<DailyClosureResponseDto?> GetClosureAsync(int id, CancellationToken cancellationToken = default)
    {
        var closure = await LoadClosureEntityAsync(id, cancellationToken);
        return closure is null ? null : await BuildClosureResponseAsync(closure, cancellationToken);
    }

    public async Task<DailyClosureResponseDto?> GetClosureByDateAsync(DateOnly localDate, CancellationToken cancellationToken = default)
    {
        var tz = await ResolveClosureTimeZoneAsync(cancellationToken);
        var startOfDayUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localDate.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified),
            tz);
        var endExclusiveUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localDate.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified),
            tz);

        var closure = await _context.DailyClosures
            .AsNoTracking()
            .AsSplitQuery()
            .Include(dc => dc.Details)
            .ThenInclude(detail => detail.PaymentMethod)
            .Where(dc => dc.ClosureDate >= startOfDayUtc && dc.ClosureDate < endExclusiveUtc)
            .OrderByDescending(dc => dc.ClosureDate)
            .ThenByDescending(dc => dc.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return closure is null ? null : await BuildClosureResponseAsync(closure, cancellationToken);
    }

    private async Task<DailyClosure?> LoadClosureEntityAsync(int id, CancellationToken cancellationToken = default)
    {
        return await _context.DailyClosures
            .AsNoTracking()
            .AsSplitQuery()
            .Include(dc => dc.Details)
            // 8.211-T3b2 (S8/S10): el cierre conserva la moneda persistida de cada método para que
            // reportes, recibos y PDF no tengan que reinterpretar el nombre.
            .ThenInclude(detail => detail.PaymentMethod)
            .FirstOrDefaultAsync(dc => dc.Id == id, cancellationToken);
    }

    public async Task<DailyClosureResponseDto?> GetLatestClosureAsync(CancellationToken cancellationToken = default)
    {
        var closure = await _context.DailyClosures
            .AsNoTracking()
            .AsSplitQuery()
            .Include(dc => dc.Details)
            // 8.211-T3b2 (S8/S10): la lectura del último cierre también publica la moneda
            // persistida; sin este include el DTO caería al fallback por nombre.
            .ThenInclude(detail => detail.PaymentMethod)
            .OrderByDescending(dc => dc.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return closure is null ? null : await BuildClosureResponseAsync(closure, cancellationToken);
    }

    private async Task<DailyClosureResponseDto> BuildClosureResponseAsync(
        DailyClosure closure,
        CancellationToken cancellationToken)
    {
        var pettyCashSummary = await BuildPersistedClosurePettyCashSummaryAsync(closure, cancellationToken);
        var creditSummary = await BuildPersistedClosureCustomerCreditSummaryAsync(closure, cancellationToken);
        var refunds = await BuildPersistedClosureRefundsAsync(closure, cancellationToken);
        var electronicChangeOutflows = await BuildPersistedClosureElectronicChangeOutflowsAsync(closure, cancellationToken);
        var dto = ShiftReportMapper.MapClosure(
            closure,
            pettyCashSummary,
            creditSummary,
            refunds.ElectronicRefunds,
            refunds.Summary,
            refunds.Summary.ByMethod,
            refunds.Summary.Items);
        if (electronicChangeOutflows is { Count: > 0 })
        {
            dto = dto with { ElectronicChangeOutflows = electronicChangeOutflows };
        }

        dto = await EnrichClosureRoundingSummaryAsync(dto, closure, cancellationToken);
        return await EnrichMissingCashierIdentityAsync(dto, cancellationToken);
    }

    private async Task<DailyClosureResponseDto> EnrichMissingCashierIdentityAsync(
        DailyClosureResponseDto dto,
        CancellationToken cancellationToken)
    {
        if ((!string.IsNullOrWhiteSpace(dto.CashierName) && !string.IsNullOrWhiteSpace(dto.CashierCedula))
            || !int.TryParse(dto.UserId, out int parsedUserId))
        {
            return dto;
        }

        var identity = await GetCashierIdentityAsync(parsedUserId, cancellationToken);
        if (identity is null)
        {
            return dto;
        }

        string? cashierName = !string.IsNullOrWhiteSpace(dto.CashierName)
            ? dto.CashierName
            : (!string.IsNullOrWhiteSpace(identity.Value.Name) ? identity.Value.Name : null);
        string? cashierCedula = !string.IsNullOrWhiteSpace(dto.CashierCedula)
            ? dto.CashierCedula
            : (!string.IsNullOrWhiteSpace(identity.Value.Cedula) ? identity.Value.Cedula : null);

        return dto with
        {
            CashierName = cashierName,
            CashierCedula = cashierCedula
        };
    }

    /// <summary>
    /// T2b (S2): ventana del cierre ya persistido. Al releerlo no existe la sesion cerrada; se
    /// reconstruye con el cierre inmediatamente anterior como ancla (el rollover abre la sesion
    /// siguiente en ese mismo instante). La ventana siempre termina al final del dia local.
    /// Quick win 8.188: si el cierre conoce su sesion (SessionId), el renglon OPEX se calcula por
    /// identidad EXACTA de sesion (gastos Active del turno), sin depender de la ventana; los
    /// cierres legados (SessionId null) conservan el fallback de ventana.
    /// </summary>
    private async Task<PettyCashSummaryDto> BuildPersistedClosurePettyCashSummaryAsync(
        DailyClosure closure,
        CancellationToken cancellationToken)
    {
        if (closure.SessionId.HasValue)
        {
            var sessionExpenses = await _context.PettyCashExpenses
                .AsNoTracking()
                .Where(expense => expense.SessionId == closure.SessionId.Value
                    && expense.Status == PettyCashStatus.Active)
                .ToListAsync(cancellationToken);

            return ShiftReportMapper.MapPettyCashSummary(sessionExpenses);
        }

        DateTime? previousClosureDate = await _context.DailyClosures
            .AsNoTracking()
            .Where(candidate => candidate.Id != closure.Id
                && candidate.ClosureDate < closure.ClosureDate)
            .OrderByDescending(candidate => candidate.ClosureDate)
            .Select(candidate => (DateTime?)candidate.ClosureDate)
            .FirstOrDefaultAsync(cancellationToken);

        var (startUtc, endUtc) = ClosureWindowResolver.Resolve(
            closure.ClosureDate,
            activeSessionOpenedAtUtc: null,
            previousClosureDate,
            await ResolveClosureTimeZoneAsync(cancellationToken));

        bool endInclusive = closure.ClosureDate < endUtc;
        var effectiveEndUtc = endInclusive ? closure.ClosureDate : endUtc;

        return await BuildPettyCashSummaryAsync(startUtc, effectiveEndUtc, cancellationToken, endInclusive);
    }

    private async Task<PettyCashSummaryDto> BuildPettyCashSummaryAsync(
        DateTime startUtc,
        DateTime endUtc,
        CancellationToken cancellationToken,
        bool endInclusive = false)
    {
        // Solo Active: los gastos anulados no forman parte del renglon OPEX (S2/S5).
        var expenses = await _context.PettyCashExpenses
            .AsNoTracking()
            .Where(expense => expense.Status == PettyCashStatus.Active
                && expense.CreatedAtUtc >= startUtc
                && (endInclusive ? expense.CreatedAtUtc <= endUtc : expense.CreatedAtUtc < endUtc))
            .ToListAsync(cancellationToken);

        return ShiftReportMapper.MapPettyCashSummary(expenses);
    }

    public async Task<string?> GetCashierDisplayNameAsync(int userId, CancellationToken cancellationToken = default)
    {
        var user = await _context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        return user?.Name;
    }

    public async Task<(string Name, string? Cedula)?> GetCashierIdentityAsync(int userId, CancellationToken cancellationToken = default)
    {
        var user = await _context.Users
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(u => u.Id == userId)
            .Select(u => new { u.Name, u.Cedula, u.Username })
            .FirstOrDefaultAsync(cancellationToken);

        if (user is null)
        {
            return null;
        }

        string? cedula = !string.IsNullOrWhiteSpace(user.Cedula)
            ? user.Cedula
            : (!string.IsNullOrWhiteSpace(user.Username) ? user.Username : null);

        return (user.Name, cedula);
    }

    public Task<CloseShiftResult> CreateClosureFromCommandAsync(
        CreateClosureCommand command,
        CancellationToken cancellationToken)
        => CreateClosureCoreAsync(command, idempotencyKey: null, payloadHash: null, requestPath: null, responseBodyFactory: null, cancellationToken);

    public Task<CloseShiftResult> CreateClosureFromCommandAtomicAsync(
        CreateClosureCommand command,
        string? idempotencyKey,
        byte[]? payloadHash,
        string? requestPath,
        Func<CloseShiftResult, string>? responseBodyFactory,
        CancellationToken cancellationToken)
        => CreateClosureCoreAsync(command, idempotencyKey, payloadHash, requestPath, responseBodyFactory, cancellationToken);

    private async Task<CloseShiftResult> CreateClosureCoreAsync(
        CreateClosureCommand command,
        string? idempotencyKey,
        byte[]? payloadHash,
        string? requestPath,
        Func<CloseShiftResult, string>? responseBodyFactory,
        CancellationToken cancellationToken)
    {
        MonetaryProfileDto? monetaryProfile = await GetMonetaryProfileAsync(cancellationToken);
        var resolvedRate = await MonetaryRateResolver.ResolveTodayRateForProfileAsync(
            monetaryProfile,
            _currencyRateService,
            _rateProvider.GetEffectiveTodayRateAsync,
            "el cierre de caja",
            cancellationToken);

        if (resolvedRate.CalculationRate <= 0m)
        {
            string message = string.Equals(resolvedRate.Source, MonetaryRateResolver.BcvSource, StringComparison.Ordinal)
                ? "No se puede cerrar el turno: no existe una tasa BCV registrada para hoy. Registre la tasa del día antes de cerrar la caja."
                : "No se puede cerrar el turno: no existe una tasa de cambio válida para el perfil monetario actual. Verifique la configuración monetaria antes de cerrar la caja.";
            throw new InvalidOperationException(message);
        }

        string localCurrency = MonetaryRateResolver.ResolveLocalCurrency(monetaryProfile);

        if (_context.Database.CurrentTransaction is not null)
        {
            return await ExecuteClosureCommandAsync(command, resolvedRate, localCurrency, idempotencyKey, payloadHash, requestPath, responseBodyFactory, cancellationToken);
        }

        var strategy = _context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(() =>
        {
            _context.ChangeTracker.Clear();
            return ExecuteClosureCommandAsync(command, resolvedRate, localCurrency, idempotencyKey, payloadHash, requestPath, responseBodyFactory, cancellationToken);
        });
    }

    private async Task<IDbContextTransaction?> OpenSerializableTransactionAsync(CancellationToken cancellationToken)
    {
        if (_context.Database.CurrentTransaction is not null)
        {
            return null;
        }

        if (_context.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) == true)
        {
            return null;
        }

        return await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
    }

    private async Task<CloseShiftResult> ExecuteClosureCommandAsync(
        CreateClosureCommand command,
        MonetaryRateResolver.ResolvedMonetaryRate resolvedRate,
        string localCurrency,
        string? idempotencyKey,
        byte[]? payloadHash,
        string? requestPath,
        Func<CloseShiftResult, string>? responseBodyFactory,
        CancellationToken cancellationToken)
    {
        // Residual 8.187-8.188: el conteo USD es opcional, pero si se informa debe ser un arqueo
        // fisico valido (mismo contrato que el cierre de sesion de caja).
        if (command.ActualClosingBalanceUsd is < 0m)
        {
            throw new ArgumentException(
                "El saldo final de arqueo de caja en USD no puede ser negativo.",
                nameof(command));
        }

        // Model A (S2): the optional next-shift opening fund must be >= 0 when provided.
        // Blind cashier overrides are ignored entirely so counted physical existences govern.
        if (!command.IsBlindCashier && command.NextOpeningFundLocal is < 0m)
        {
            throw new ArgumentException(
                "El fondo de apertura del turno siguiente no puede ser negativo.",
                nameof(command));
        }

        if (!command.IsBlindCashier && command.NextOpeningFundUsd is < 0m)
        {
            throw new ArgumentException(
                "El fondo de apertura en USD del turno siguiente no puede ser negativo.",
                nameof(command));
        }

        string? normalizedObservation = string.IsNullOrWhiteSpace(command.Observation)
            ? null
            : command.Observation.Trim();
        if (normalizedObservation is { Length: > 500 })
        {
            throw new ArgumentException(
                "La observación del cierre no puede exceder los 500 caracteres.",
                nameof(command));
        }

        var tolerances = await ClosureTolerancePolicy.ResolveAsync(_systemSettingsService, cancellationToken);

        IDbContextTransaction? transaction = await OpenSerializableTransactionAsync(cancellationToken);

        try
        {
            // 8.203 (R-05): un lock de cierre global evita que dos fechas distintas intercalen el
            // rollover de la misma sesión (cerrar la sesión que abrió el otro cierre).
            if (_context.Database.IsNpgsql())
            {
                await _context.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock({0}, {1})",
                    new object[] { ClosureAdvisoryLockClass, ClosureAdvisoryLockKey },
                    cancellationToken);
            }

            // T2b (S2): la ventana del OPEX es la misma que usa el esperado; se resuelve una sola
            // vez ANTES de persistir para no depender del estado posterior al guardado/rollover.
            // Quick win 8.188: la sesion abierta tambien viaja para anclar el cierre.
            var (pettyCashWindowStartUtc, pettyCashWindowEndUtc, pettyCashSessionId, hasLaterOpenSession) =
                await ResolveClosureWindowAsync(command.ClosureDateUtc, cancellationToken);

            if (pettyCashSessionId.HasValue)
            {
                await _cashDrawerService.LockOpenSessionForWriteAsync(pettyCashSessionId.Value, cancellationToken);
            }

            // SRE-10: el duplicado se evalúa por sesión de caja. El sistema soporta varios
            // cierres por día (turnos); lo que no puede repetirse es el cierre de la misma
            // sesión. Sin sesión activa se conserva el guard exacto por timestamp.
            bool closureTaken = pettyCashSessionId.HasValue
                ? await _context.DailyClosures
                    .AsNoTracking()
                    .AnyAsync(dc => dc.SessionId == pettyCashSessionId.Value, cancellationToken)
                : await _context.DailyClosures
                    .AsNoTracking()
                    .AnyAsync(dc => dc.ClosureDate == command.ClosureDateUtc, cancellationToken);
            if (closureTaken)
            {
                throw new InvalidOperationException(DuplicateClosureDateMessage);
            }

            var voidCutoffUtc = command.ClosureDateUtc < pettyCashWindowEndUtc
                ? command.ClosureDateUtc
                : pettyCashWindowEndUtc;
            var expectedTotals = await GetExpectedTotalsForWindowAsync(
                pettyCashWindowStartUtc,
                pettyCashWindowEndUtc,
                localCurrency,
                cancellationToken,
                voidCutoffUtc,
                resolvedRate.CalculationRate);
            if (command.IsBlindCashier)
            {
                // S6: physical expected existence includes the active session's opening float for
                // blind cashier closures only; Admin/Manager keep the legacy expected totals.
                expectedTotals = await ApplyBlindOpeningFloatAsync(
                    expectedTotals,
                    pettyCashSessionId,
                    localCurrency,
                    resolvedRate.CalculationRate,
                    cancellationToken);
            }

            var expectedById = expectedTotals.ToDictionary(e => e.PaymentMethodId);
            var details = new List<ClosureDetail>();
            var reportDetails = new List<ShiftReportDetailResult>();
            var methodEntities = await _context.PaymentMethods
                .AsNoTracking()
                .Where(p => !p.IsDeleted)
                .ToDictionaryAsync(p => p.Id, cancellationToken);

            if (command.IsBlindCashier)
            {
                BuildBlindClosureDetails(
                    command.Declarations,
                    expectedTotals,
                    expectedById,
                    resolvedRate.CalculationRate,
                    tolerances,
                    details,
                    reportDetails);

                bool hasOutsidePhysicalVariance = reportDetails.Any(detail =>
                    expectedById[detail.PaymentMethodId].IsCash
                    && Math.Abs(detail.Difference) > tolerances.ForCurrency(detail.Currency));
                if (hasOutsidePhysicalVariance)
                {
                    if (!command.ConfirmDiscrepancy)
                    {
                        throw new BlindRecountRequiredException();
                    }

                    if (string.IsNullOrWhiteSpace(normalizedObservation))
                    {
                        throw new ArgumentException(
                            "Debe ingresar una observación explicando la diferencia antes de confirmar el cierre.");
                    }
                }
            }
            else
            {
                ValidateDeclaredMethods(command.Declarations, expectedById);

                // 8.211-T3c4 (S7/F3c3d): las conversiones esperado/declarado usan la tasa de calculo
                // (8dp en par manual); el snapshot 4dp solo se persiste.
                BuildDeclaredDetails(
                    command.Declarations,
                    expectedById,
                    resolvedRate.CalculationRate,
                    tolerances,
                    details,
                    reportDetails);

                var existingMethodIds = details.Select(d => d.PaymentMethodId).ToHashSet();
                MergeMissingMethodsWithReport(
                    details,
                    reportDetails,
                    expectedTotals,
                    existingMethodIds,
                    methodEntities,
                    resolvedRate.CalculationRate,
                    tolerances,
                    localCurrency);
            }

            // Residual 8.187-8.188: USD expected/actual/difference fields. Admin/Manager keep the
            // legacy optional USD count against the drawer bucket; a blind cashier omitting USD
            // derives it from the declared physical USD methods so a single USD figure governs.
            decimal? actualClosingBalanceUsd = command.ActualClosingBalanceUsd is { } actualUsd
                ? Math.Round(actualUsd, 4, MidpointRounding.AwayFromZero)
                : null;
            decimal? expectedClosingBalanceUsd = null;
            decimal? differenceUsd = null;
            if (command.IsBlindCashier)
            {
                var physicalUsdMethodIds = expectedById.Values
                    .Where(expected =>
                        expected.IsCash
                        && ClosureTolerancePolicy.IsUsdCurrency(ResolveExpectedCurrency(expected)))
                    .Select(expected => expected.PaymentMethodId)
                    .ToHashSet();
                if (physicalUsdMethodIds.Count > 0)
                {
                    if (!actualClosingBalanceUsd.HasValue)
                    {
                        decimal declaredPhysicalUsd = reportDetails
                            .Where(detail => physicalUsdMethodIds.Contains(detail.PaymentMethodId))
                            .Sum(detail => detail.DeclaredAmount);
                        actualClosingBalanceUsd = Math.Round(declaredPhysicalUsd, 4, MidpointRounding.AwayFromZero);
                    }

                    decimal expectedPhysicalUsd = expectedById.Values
                        .Where(expected => physicalUsdMethodIds.Contains(expected.PaymentMethodId))
                        .Sum(expected => expected.ExpectedAmountUsd
                            ?? PricingCalculator.ToUSD(expected.ExpectedAmountBsS, resolvedRate.CalculationRate, 4));
                    expectedClosingBalanceUsd = Math.Round(expectedPhysicalUsd, 4, MidpointRounding.AwayFromZero);
                    if (actualClosingBalanceUsd.HasValue)
                    {
                        differenceUsd = Math.Round(
                            actualClosingBalanceUsd.Value - expectedClosingBalanceUsd.Value,
                            4,
                            MidpointRounding.AwayFromZero);
                    }
                }
            }
            else if (actualClosingBalanceUsd.HasValue && pettyCashSessionId.HasValue)
            {
                decimal physicalUsd = await _cashDrawerService.GetPhysicalBalanceAsync(
                    pettyCashSessionId.Value,
                    PettyCashCurrency.Usd,
                    cancellationToken);
                expectedClosingBalanceUsd = Math.Round(physicalUsd, 4, MidpointRounding.AwayFromZero);
                differenceUsd = Math.Round(
                    actualClosingBalanceUsd.Value - expectedClosingBalanceUsd.Value,
                    4,
                    MidpointRounding.AwayFromZero);
            }

            // Lote 20: el rollover recibe solo el arqueo declarado nativo de los métodos físicos.
            // Evita reconstruir el USD dividiendo por el snapshot de tasa y el faltante fantasma.
            var declaredNativeAmounts = reportDetails
                .Where(detail =>
                    expectedById.TryGetValue(detail.PaymentMethodId, out var expectedMethod)
                    && expectedMethod is { IsCash: true })
                .GroupBy(detail => detail.PaymentMethodId)
                .ToDictionary(group => group.Key, group => group.First().DeclaredAmount);

            var resolvedUser = await ResolveUserDetailsAsync(command.UserId, cancellationToken);

            var dailyClosure = new DailyClosure
            {
                ClosureDate = command.ClosureDateUtc,
                UserId = resolvedUser.UserId,
                CashierName = NormalizeSnapshotField(resolvedUser.CashierName, 150),
                CashierCedula = NormalizeSnapshotField(resolvedUser.CashierCedula, 20),
                Observation = normalizedObservation,
                // 8.211-T3c4 (S7/F3c3d): la columna 18,4 guarda el snapshot de 4dp, no la tasa de
                // calculo de 8dp del par manual.
                ExchangeRate = resolvedRate.SnapshotRate,
                SessionId = pettyCashSessionId,
                ExpectedClosingBalanceUsd = expectedClosingBalanceUsd,
                ActualClosingBalanceUsd = actualClosingBalanceUsd,
                DifferenceUsd = differenceUsd,
                Details = details
            };

            RecalculateTotals(dailyClosure);

            var savedClosure = await PersistClosureCoreAsync(
                dailyClosure,
                pettyCashWindowStartUtc,
                pettyCashWindowEndUtc,
                cancellationToken);
            // #4: Un cierre retroactivo mientras existe una sesión abierta de hoy no debe cerrar ni
            // rotar la caja viva del día actual; sin sesión activa previa se conserva el rollover.
            if (!hasLaterOpenSession)
            {
                // Lote 20: el rollover lee el cierre recién persistido y abre la caja siguiente con
                // el efectivo contado por método, liquidando el faltante/sobrante en esta sesión.
                // Model A (S2): an explicit next-shift fund uses the dedicated overload; both
                // null keeps the legacy 3-argument rollover (declared carry-over) untouched.
                // S6: blind cashier explicit opening-fund overrides are ignored so the next
                // session always opens with the counted physical existences.
                bool useExplicitOpeningFunds = !command.IsBlindCashier
                    && (command.NextOpeningFundLocal.HasValue || command.NextOpeningFundUsd.HasValue);
                if (useExplicitOpeningFunds)
                {
                    await _cashDrawerService.RolloverSessionAfterClosureAsync(
                        resolvedRate.SnapshotRate,
                        declaredNativeAmounts,
                        command.NextOpeningFundLocal,
                        command.NextOpeningFundUsd,
                        cancellationToken);
                }
                else
                {
                    await _cashDrawerService.RolloverSessionAfterClosureAsync(
                        resolvedRate.SnapshotRate,
                        declaredNativeAmounts,
                        cancellationToken);
                }
            }

            var refundsSummary = savedClosure.RefundsSummary ?? RefundsSummaryDto.Empty;
            var result = new CloseShiftResult(
                savedClosure.Id,
                resolvedUser.CashierName,
                resolvedUser.CashierCedula,
                savedClosure.ClosureDate,
                resolvedRate.SnapshotRate,
                reportDetails,
                expectedClosingBalanceUsd,
                actualClosingBalanceUsd,
                differenceUsd,
                savedClosure.ElectronicRefunds ?? Array.Empty<ElectronicRefundClosureDto>(),
                refundsSummary,
                savedClosure.RefundsByMethod ?? refundsSummary.ByMethod,
                savedClosure.RefundItems ?? refundsSummary.Items,
                savedClosure.Observation,
                savedClosure.ElectronicChangeOutflows,
                GrossInvoiceSalesBsS: savedClosure.GrossInvoiceSalesBsS,
                GrossInvoiceSalesUsd: savedClosure.GrossInvoiceSalesUsd,
                RoundingGainBsS: savedClosure.RoundingGainBsS,
                RoundingGainUsd: savedClosure.RoundingGainUsd,
                RoundingShortfallBsS: savedClosure.RoundingShortfallBsS,
                RoundingShortfallUsd: savedClosure.RoundingShortfallUsd,
                NetRoundingAdjustmentBsS: savedClosure.NetRoundingAdjustmentBsS,
                NetRoundingAdjustmentUsd: savedClosure.NetRoundingAdjustmentUsd);

            // SRE-02a: el registro de idempotencia se persiste dentro de la MISMA transacción
            // Serializable que el cierre. Si el proceso cae antes del commit, no queda ni cierre
            // ni clave huérfana; si cae después, ambos quedaron confirmados.
            if (!string.IsNullOrWhiteSpace(idempotencyKey) && payloadHash != null)
            {
                int? actorUserId = int.TryParse(command.UserId, out var parsedUserId) ? parsedUserId : null;
                _context.IdempotentRequests.Add(new IdempotentRequest
                {
                    Key = idempotencyKey,
                    RequestPath = requestPath ?? "/api/dailyclosure",
                    PayloadHash = payloadHash,
                    StatusCode = 200,
                    ResponseBody = responseBodyFactory?.Invoke(result)
                        ?? System.Text.Json.JsonSerializer.Serialize(result),
                    UserId = actorUserId,
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.Add(_idempotencyTtl)
                });
                await _context.SaveChangesAsync(cancellationToken);
            }

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            // 8.7-B5: los comprobantes se escriben DESPUÉS del commit, fuera de la transacción Serializable.
            // #2: el resultado de la escritura se informa al cliente, pero nunca revierte el cierre.
            bool receiptsSaved = await WriteClosedClosureReceiptsAsync(savedClosure, resolvedUser.Role, cancellationToken);
            result = result with { ReceiptSaved = receiptsSaved };

            return result;
        }
        catch
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            throw;
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    private async Task<(string UserId, string CashierName, string CashierCedula, UserRole? Role)> ResolveUserDetailsAsync(
        string? inputUserId, CancellationToken cancellationToken)
    {
        string userId = inputUserId ?? "Cajero";
        string cashierName = "Cajero Activo";
        string cashierCedula = "V-00000000";
        UserRole? role = inputUserId != null && inputUserId.Contains("Cajero", StringComparison.OrdinalIgnoreCase)
            ? UserRole.Cashier
            : null;

        if (int.TryParse(userId, out int userIdInt))
        {
            var user = await _context.Users.AsNoTracking()
                .IgnoreQueryFilters()
                .Where(u => u.Id == userIdInt)
                .Select(u => new { u.Id, u.Name, u.Cedula, u.Username, u.Role })
                .FirstOrDefaultAsync(cancellationToken);
            if (user != null)
            {
                cashierName = !string.IsNullOrWhiteSpace(user.Name)
                    ? user.Name
                    : (!string.IsNullOrWhiteSpace(user.Username) ? user.Username : "Cajero Activo");
                cashierCedula = !string.IsNullOrWhiteSpace(user.Cedula)
                    ? user.Cedula
                    : (!string.IsNullOrWhiteSpace(user.Username) ? user.Username : "V-00000000");
                userId = user.Id.ToString();
                role = user.Role;
            }
        }

        return (
            userId,
            NormalizeSnapshotField(cashierName, 150) ?? "Cajero Activo",
            NormalizeSnapshotField(cashierCedula, 20) ?? "V-00000000",
            role);
    }

    private static string? NormalizeSnapshotField(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private async Task<DailyClosureResponseDto> PersistClosureCoreAsync(
        DailyClosure closure,
        DateTime pettyCashWindowStartUtc,
        DateTime pettyCashWindowEndUtc,
        CancellationToken cancellationToken)
    {
        _context.DailyClosures.Add(closure);
        await _context.SaveChangesAsync(cancellationToken);

        var persisted = (await LoadClosureEntityAsync(closure.Id, cancellationToken))!;
        var pettyCashSummary = await BuildPettyCashSummaryAsync(
            pettyCashWindowStartUtc,
            pettyCashWindowEndUtc,
            cancellationToken);
        var creditSummary = await BuildCustomerCreditSummaryAsync(
            pettyCashWindowStartUtc,
            pettyCashWindowEndUtc,
            cancellationToken);
        var refunds = await BuildPersistedClosureRefundsAsync(persisted, cancellationToken);
        var electronicChangeOutflows = await BuildElectronicChangeOutflowsAsync(
            pettyCashWindowStartUtc,
            pettyCashWindowEndUtc,
            cancellationToken);

        var dto = ShiftReportMapper.MapClosure(
            persisted,
            pettyCashSummary,
            creditSummary,
            refunds.ElectronicRefunds,
            refunds.Summary,
            refunds.Summary.ByMethod,
            refunds.Summary.Items);
        if (electronicChangeOutflows.Count > 0)
        {
            dto = dto with { ElectronicChangeOutflows = electronicChangeOutflows };
        }

        return await EnrichClosureRoundingSummaryAsync(dto, persisted, cancellationToken);
    }

    private async Task<(DateTime StartUtc, DateTime EffectiveEndUtc, bool EndInclusive)> ResolvePersistedClosureWindowAsync(
        DailyClosure closure,
        CancellationToken cancellationToken)
    {
        DateTime? previousClosureDate = await _context.DailyClosures
            .AsNoTracking()
            .Where(candidate => candidate.Id != closure.Id
                && candidate.ClosureDate < closure.ClosureDate)
            .OrderByDescending(candidate => candidate.ClosureDate)
            .Select(candidate => (DateTime?)candidate.ClosureDate)
            .FirstOrDefaultAsync(cancellationToken);

        var (startUtc, endUtc) = ClosureWindowResolver.Resolve(
            closure.ClosureDate,
            activeSessionOpenedAtUtc: null,
            previousClosureDate,
            await ResolveClosureTimeZoneAsync(cancellationToken));

        bool endInclusive = closure.ClosureDate < endUtc;
        var effectiveEndUtc = endInclusive ? closure.ClosureDate : endUtc;
        return (startUtc, effectiveEndUtc, endInclusive);
    }

    private async Task<CustomerCreditClosureSummaryDto?> BuildPersistedClosureCustomerCreditSummaryAsync(
        DailyClosure closure,
        CancellationToken cancellationToken)
    {
        var (startUtc, effectiveEndUtc, endInclusive) = await ResolvePersistedClosureWindowAsync(closure, cancellationToken);
        return await BuildCustomerCreditSummaryAsync(startUtc, effectiveEndUtc, cancellationToken, endInclusive);
    }

    private sealed record ClosureRefundsSnapshot(
        IReadOnlyList<ElectronicRefundClosureDto> ElectronicRefunds,
        RefundsSummaryDto Summary);

    private async Task<ClosureRefundsSnapshot> BuildPersistedClosureRefundsAsync(
        DailyClosure closure,
        CancellationToken cancellationToken)
    {
        var (startUtc, effectiveEndUtc, endInclusive) = await ResolvePersistedClosureWindowAsync(closure, cancellationToken);
        return await BuildRefundsSnapshotAsync(startUtc, effectiveEndUtc, cancellationToken, endInclusive);
    }

    private async Task<IReadOnlyList<ElectronicChangeClosureDto>?> BuildPersistedClosureElectronicChangeOutflowsAsync(
        DailyClosure closure,
        CancellationToken cancellationToken)
    {
        var (startUtc, effectiveEndUtc, endInclusive) = await ResolvePersistedClosureWindowAsync(closure, cancellationToken);
        var outflows = await BuildElectronicChangeOutflowsAsync(startUtc, effectiveEndUtc, cancellationToken, endInclusive);
        return outflows.Count > 0 ? outflows : null;
    }

    // Multi-leg Change (S5): dedicated electronic-change audit surface for the window. Rows
    // are non-physical SalePayment expenses persisted by checkout's explicit ChangeLegs.
    private async Task<IReadOnlyList<ElectronicChangeClosureDto>> BuildElectronicChangeOutflowsAsync(
        DateTime startUtc,
        DateTime endUtc,
        CancellationToken cancellationToken,
        bool endInclusive = false)
    {
        var transactions = await _context.CashTransactions
            .AsNoTracking()
            .AsSplitQuery()
            .Include(ct => ct.Sale)
                .ThenInclude(sale => sale!.Cashier)
            .Include(ct => ct.PaymentMethod)
            .Where(ct => !ct.IsPhysicalCash
                && ct.Source == CashTransactionSource.SalePayment
                && ct.Type == CashTransactionType.Expense
                && ct.SaleId != null
                && ct.TransactionTime >= startUtc
                && (endInclusive ? ct.TransactionTime <= endUtc : ct.TransactionTime < endUtc))
            .OrderBy(ct => ct.TransactionTime)
            .ThenBy(ct => ct.Id)
            .ToListAsync(cancellationToken);

        return transactions
            .Select(ct => new ElectronicChangeClosureDto(
                ct.SaleId!.Value,
                ct.Sale?.InvoiceNumber,
                ct.TransactionTime,
                ct.PaymentMethod?.Name ?? (ct.PaymentMethodId.HasValue ? $"Método #{ct.PaymentMethodId.Value}" : "Desconocido"),
                ct.CurrencyCode
                    ?? (ct.PaymentMethod != null
                        ? PaymentMethodCurrencyResolver.ResolveStoredOrName(ct.PaymentMethod.Currency, ct.PaymentMethod.Name)
                        : PaymentMethodCurrencyResolver.LocalCurrency),
                ct.ReferenceNumber,
                ct.AmountUsd,
                ct.AmountLocal,
                ct.Sale?.Cashier?.Name ?? (ct.Sale?.CashierId is int cashierId ? $"Usuario #{cashierId}" : "Sistema")))
            .ToList();
    }

    // Strict Payments vs Refunds separation: dedicated Devoluciones snapshot for the window,
    // derived deterministically from persisted SalesReturn settlement rows (physical + electronic).
    private async Task<ClosureRefundsSnapshot> BuildRefundsSnapshotAsync(
        DateTime startUtc,
        DateTime endUtc,
        CancellationToken cancellationToken,
        bool endInclusive = false)
    {
        var returns = await _context.SalesReturns
            .AsNoTracking()
            .AsSplitQuery()
            .Include(r => r.OriginalOrder)
            .Include(r => r.CreatedByUser)
            .Include(r => r.AuthorizedByUser)
            .Include(r => r.RefundPayoutMethod)
            .Where(r => r.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
                && (r.RefundedLocal != 0m || r.RefundedUsd != 0m)
                && r.CreatedAtUtc >= startUtc
                && (endInclusive ? r.CreatedAtUtc <= endUtc : r.CreatedAtUtc < endUtc))
            .OrderBy(r => r.CreatedAtUtc)
            .ThenBy(r => r.Id)
            .ToListAsync(cancellationToken);

        var items = new List<RefundItemDto>(returns.Count);
        var electronicRefunds = new List<ElectronicRefundClosureDto>();
        foreach (var returnRow in returns)
        {
            bool isPhysicalCash = returnRow.RefundIsPhysicalCash != false;
            string methodName = ResolveRefundMethodName(returnRow);
            string currencyCode = ResolveRefundCurrencyCode(returnRow);
            string cashierName = returnRow.CreatedByUser?.Name
                ?? (returnRow.CreatedByUserId.HasValue ? $"Usuario #{returnRow.CreatedByUserId.Value}" : "Sistema");
            string? authorizerName = returnRow.AuthorizedByUser?.Name
                ?? (returnRow.AuthorizedByUserId.HasValue ? $"Usuario #{returnRow.AuthorizedByUserId.Value}" : null);

            items.Add(new RefundItemDto(
                returnRow.Id,
                returnRow.ReturnNumber,
                returnRow.OriginalOrderId,
                returnRow.OriginalOrder?.InvoiceNumber,
                returnRow.CreatedAtUtc,
                returnRow.RefundPayoutMethodId,
                methodName,
                currencyCode,
                isPhysicalCash,
                returnRow.RefundReferenceNumber,
                returnRow.RefundedLocal,
                returnRow.RefundedUsd,
                cashierName,
                authorizerName));

            if (!isPhysicalCash)
            {
                electronicRefunds.Add(new ElectronicRefundClosureDto(
                    returnRow.ReturnNumber,
                    returnRow.OriginalOrderId,
                    returnRow.OriginalOrder?.InvoiceNumber,
                    returnRow.CreatedAtUtc,
                    methodName,
                    currencyCode,
                    returnRow.RefundReferenceNumber,
                    returnRow.RefundedUsd,
                    returnRow.RefundedLocal,
                    cashierName,
                    authorizerName));
            }
        }

        decimal totalLocal = Math.Round(items.Sum(item => item.AmountBsS), 2, MidpointRounding.AwayFromZero);
        decimal totalUsd = Math.Round(items.Sum(item => item.AmountUsd), 4, MidpointRounding.AwayFromZero);
        var physicalItems = items.Where(item => item.IsPhysicalCash).ToList();
        var electronicItems = items.Where(item => !item.IsPhysicalCash).ToList();
        decimal physicalLocal = Math.Round(physicalItems.Sum(item => item.AmountBsS), 2, MidpointRounding.AwayFromZero);
        decimal physicalUsd = Math.Round(physicalItems.Sum(item => item.AmountUsd), 4, MidpointRounding.AwayFromZero);
        decimal electronicLocal = Math.Round(electronicItems.Sum(item => item.AmountBsS), 2, MidpointRounding.AwayFromZero);
        decimal electronicUsd = Math.Round(electronicItems.Sum(item => item.AmountUsd), 4, MidpointRounding.AwayFromZero);

        var byMethod = items
            .GroupBy(item => new
            {
                item.PaymentMethodId,
                MethodNameWhenIdMissing = item.PaymentMethodId.HasValue ? string.Empty : item.PaymentMethodName,
                item.CurrencyCode,
                item.IsPhysicalCash
            })
            .Select(group => new RefundByMethodDto(
                group.Key.PaymentMethodId,
                group.First().PaymentMethodName,
                group.Key.CurrencyCode,
                group.Key.IsPhysicalCash,
                !group.Key.IsPhysicalCash,
                group.Count(),
                Math.Round(group.Sum(item => item.AmountBsS), 2, MidpointRounding.AwayFromZero),
                Math.Round(group.Sum(item => item.AmountUsd), 4, MidpointRounding.AwayFromZero)))
            .OrderBy(group => group.PaymentMethodName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.CurrencyCode, StringComparer.Ordinal)
            .ThenBy(group => group.IsPhysicalCash)
            .ToList();

        var summary = new RefundsSummaryDto(
            totalLocal,
            totalUsd,
            physicalLocal,
            physicalUsd,
            electronicLocal,
            electronicUsd,
            byMethod,
            items);

        return new ClosureRefundsSnapshot(electronicRefunds, summary);
    }

    private static string ResolveRefundMethodName(SalesReturn salesReturn)
    {
        if (!string.IsNullOrWhiteSpace(salesReturn.RefundPayoutMethodName))
        {
            return salesReturn.RefundPayoutMethodName!;
        }

        if (salesReturn.RefundPayoutMethod is not null && !string.IsNullOrWhiteSpace(salesReturn.RefundPayoutMethod.Name))
        {
            return salesReturn.RefundPayoutMethod.Name;
        }

        return salesReturn.RefundPayoutMethodId.HasValue
            ? $"Método #{salesReturn.RefundPayoutMethodId.Value}"
            : "Desconocido";
    }

    private static string ResolveRefundCurrencyCode(SalesReturn salesReturn)
    {
        if (!string.IsNullOrWhiteSpace(salesReturn.RefundCurrencyCode))
        {
            return salesReturn.RefundCurrencyCode!;
        }

        if (salesReturn.RefundPayoutMethod is not null)
        {
            return PaymentMethodCurrencyResolver.ResolveStoredOrName(
                salesReturn.RefundPayoutMethod.Currency,
                salesReturn.RefundPayoutMethod.Name);
        }

        return PaymentMethodCurrencyResolver.LocalCurrency;
    }

    private async Task<CustomerCreditClosureSummaryDto?> BuildCustomerCreditSummaryAsync(
        DateTime startUtc,
        DateTime endUtc,
        CancellationToken cancellationToken,
        bool endInclusive = false)
    {
        var movements = await _context.CustomerCreditMovements
            .AsNoTracking()
            .Where(m => m.CreatedAtUtc >= startUtc
                && (endInclusive ? m.CreatedAtUtc <= endUtc : m.CreatedAtUtc < endUtc))
            .Select(m => new { m.MovementType, m.Currency, m.AmountSigned })
            .ToListAsync(cancellationToken);

        var salesReturns = await _context.SalesReturns
            .AsNoTracking()
            .Where(r => r.CreatedAtUtc >= startUtc
                && (endInclusive ? r.CreatedAtUtc <= endUtc : r.CreatedAtUtc < endUtc))
            .Select(r => new { r.CreditNoteGeneratedBsS, r.ExchangeAppliedBsS, r.CxcDebtReducedUsd })
            .ToListAsync(cancellationToken);

        if (movements.Count == 0 && salesReturns.Count == 0)
        {
            return null;
        }

        static bool IsUsd(string currency) => string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase);

        decimal advLocal = movements.Where(m => m.MovementType == CustomerCreditMovementType.AdvanceDeposit && !IsUsd(m.Currency)).Sum(m => m.AmountSigned);
        decimal advUsd = movements.Where(m => m.MovementType == CustomerCreditMovementType.AdvanceDeposit && IsUsd(m.Currency)).Sum(m => m.AmountSigned);
        decimal posLocal = movements.Where(m => m.MovementType == CustomerCreditMovementType.PosConsumption && !IsUsd(m.Currency)).Sum(m => Math.Abs(m.AmountSigned));
        decimal posUsd = movements.Where(m => m.MovementType == CustomerCreditMovementType.PosConsumption && IsUsd(m.Currency)).Sum(m => Math.Abs(m.AmountSigned));
        decimal cxcLocal = movements.Where(m => m.MovementType == CustomerCreditMovementType.CxcConsumption && !IsUsd(m.Currency)).Sum(m => Math.Abs(m.AmountSigned));
        decimal cxcUsd = movements.Where(m => m.MovementType == CustomerCreditMovementType.CxcConsumption && IsUsd(m.Currency)).Sum(m => Math.Abs(m.AmountSigned));
        decimal voidsLocal = movements.Where(m => (m.MovementType == CustomerCreditMovementType.AdvanceVoid || m.MovementType == CustomerCreditMovementType.AdminCashRefund) && !IsUsd(m.Currency)).Sum(m => Math.Abs(m.AmountSigned));
        decimal voidsUsd = movements.Where(m => (m.MovementType == CustomerCreditMovementType.AdvanceVoid || m.MovementType == CustomerCreditMovementType.AdminCashRefund) && IsUsd(m.Currency)).Sum(m => Math.Abs(m.AmountSigned));
        decimal returnCreditLocal = salesReturns.Sum(r => r.CreditNoteGeneratedBsS);
        decimal returnMerchLocal = salesReturns.Sum(r => r.ExchangeAppliedBsS);
        decimal returnCxcUsd = salesReturns.Sum(r => r.CxcDebtReducedUsd);

        if (advLocal == 0m && advUsd == 0m && posLocal == 0m && posUsd == 0m && cxcLocal == 0m && cxcUsd == 0m
            && voidsLocal == 0m && voidsUsd == 0m && returnCreditLocal == 0m && returnMerchLocal == 0m && returnCxcUsd == 0m)
        {
            return null;
        }

        return new CustomerCreditClosureSummaryDto(
            advLocal, advUsd, posLocal, posUsd, cxcLocal, cxcUsd, voidsLocal, voidsUsd,
            returnCreditLocal, returnMerchLocal, returnCxcUsd);
    }
}
