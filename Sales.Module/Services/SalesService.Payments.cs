using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class SalesService
{


    public async Task<SaleDto> AddPaymentToHoldSaleAsync(
        int saleId,
        AddPaymentRequestDto request,
        string? idempotencyKey = null,
        byte[]? idempotencyPayloadHash = null,
        int? actingUserId = null,
        System.Threading.CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return await AddPaymentsToHoldSaleCoreAsync(
            saleId,
            new List<AddPaymentRequestDto> { request },
            idempotencyKey,
            idempotencyPayloadHash,
            actingUserId,
            idempotencyRequestPath: $"/api/sales/{saleId}/payments",
            operationName: "AddPaymentToHoldSale",
            cancellationToken);
    }

    // 8.29-A05: abonos atómicos por lote. La validación y la persistencia de todos los abonos del
    // lote comparten UNA sola transacción (rollback conjunto) y UNA sola SaveChanges; el advisory
    // lock por venta serializa el cálculo contra el estado fresco. Idempotency: un único
    // Idempotency-Key por lote.
    public async Task<SaleDto> AddPaymentsBatchToHoldSaleAsync(
        int saleId,
        List<AddPaymentRequestDto> payments,
        string? idempotencyKey = null,
        byte[]? idempotencyPayloadHash = null,
        int? actingUserId = null,
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (payments == null || payments.Count == 0)
            throw new ArgumentException("Debe enviar al menos un abono.");

        if (payments.Count > 50)
            throw new ArgumentException("El lote de abonos supera el máximo permitido (50).");

        return await AddPaymentsToHoldSaleCoreAsync(
            saleId,
            payments,
            idempotencyKey,
            idempotencyPayloadHash,
            actingUserId,
            idempotencyRequestPath: $"/api/sales/{saleId}/payments/batch",
            operationName: "AddPaymentsBatchToHoldSale",
            cancellationToken);
    }

    private async Task<SaleDto> AddPaymentsToHoldSaleCoreAsync(
        int saleId,
        IReadOnlyList<AddPaymentRequestDto> payments,
        string? idempotencyKey,
        byte[]? idempotencyPayloadHash,
        int? actingUserId,
        string idempotencyRequestPath,
        string operationName,
        System.Threading.CancellationToken cancellationToken)
    {
        // Unified closure control center: held-order payment mutations obey the sales lock and
        // physical-cash legs (non-credit-pocket) obey the cash lock.
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);
        var cashPaymentMethodIds = payments
            .Where(payment => payment is not null
                && (payment.AmountUSD > 0m || payment.AmountBsS > 0m)
                && string.IsNullOrWhiteSpace(payment.CustomerCreditCurrency)
                && payment.PaymentMethodId > 0)
            .Select(payment => (int?)payment.PaymentMethodId)
            .ToList();
        await _shiftOperationalLockGuard.EnsureCashOperationsAllowedForPaymentMethodsAsync(
            cashPaymentMethodIds,
            cancellationToken);

        // 8.211-T3c3b2 (S7): Single add-payment support is deferred; reject before any mutation.
        var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
        EnsureSupportedCheckoutMonetaryProfile(monetaryProfile, allowSingle: false);
        string localCurrencyCode = ResolveLocalCurrencyCode(monetaryProfile);

        Sale? sale = null;
        if (!_context.Database.IsRelational())
        {
            sale = await GetSaleEntityAsync(saleId);
            EnsureHoldClaimAccess(sale, actingUserId);
            if (sale.Status != SaleStatus.OnHold)
                throw new InvalidOperationException("Solo se pueden agregar abonos a ventas en estado en espera.");
        }

        // 8.9-B4: execution strategy para reintentos completos ante fallos transitorios.
        int paymentRetryAttempt = 0;
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            if (paymentRetryAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
                sale = await GetSaleEntityAsync(saleId);
                EnsureHoldClaimAccess(sale, actingUserId);
                if (sale.Status != SaleStatus.OnHold)
                    throw new InvalidOperationException("Solo se pueden agregar abonos a ventas en estado en espera.");
            }
            IDbContextTransaction? dbTransaction = null;
            if (_context.Database.ProviderName != null && !_context.Database.ProviderName.Contains("InMemory"))
            {
                dbTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            }

            try
            {
                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 2, saleId }, cancellationToken);
                }

                var freshSale = await _context.Sales
                    .Where(s => s.Id == saleId)
                    .Select(s => new { s.Status, s.TotalUSD, s.TotalBsS, s.AppliedRate, s.CustomerId })
                    .FirstOrDefaultAsync(cancellationToken);
                if (freshSale == null)
                {
                    throw new KeyNotFoundException($"Sale {saleId} not found.");
                }
                if (freshSale.Status != SaleStatus.OnHold)
                {
                    throw new InvalidOperationException("Solo se pueden agregar abonos a ventas en estado en espera.");
                }

                // 8.185-T3 (guard dual): remanentes en ambos dominios contra el total EFECTIVO Bs.S.
                var existingPayments = await _context.SalePayments
                    .Where(sp => sp.SaleId == saleId)
                    .Select(sp => new { sp.Amount, sp.AmountBsS })
                    .ToListAsync(cancellationToken);
                decimal runningPaidUsd = existingPayments.Sum(p => p.Amount);
                decimal runningPaidBsS = existingPayments.Sum(p => p.AmountBsS > 0m ? p.AmountBsS : PricingCalculator.ToBsS(p.Amount, freshSale.AppliedRate));

                var requestedMethodIds = payments
                    .Where(p => p != null && string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
                    .Select(p => p.PaymentMethodId)
                    .Distinct()
                    .ToList();
                var preloadedMethods = requestedMethodIds.Count > 0
                    ? await _context.PaymentMethods
                        .AsNoTracking()
                        .IgnoreQueryFilters()
                        .Where(pm => requestedMethodIds.Contains(pm.Id))
                        .ToDictionaryAsync(pm => pm.Id, cancellationToken)
                    : new Dictionary<int, PaymentMethod>();
                bool hasConfiguredPaymentMethods = preloadedMethods.Count > 0
                    || await _context.PaymentMethods.AsNoTracking().IgnoreQueryFilters().AnyAsync(cancellationToken);

                var computedInputs = new List<(AddPaymentRequestDto Request, ComputedPaymentInput Input)>(payments.Count);
                foreach (var request in payments)
                {
                    ArgumentNullException.ThrowIfNull(request);
                    var input = await ComputePaymentInputsAsync(saleId, monetaryProfile, freshSale.TotalUSD, freshSale.TotalBsS, freshSale.AppliedRate, runningPaidUsd, runningPaidBsS, request, operationName, preloadedMethods, hasConfiguredPaymentMethods);
                    runningPaidUsd += input.AmountUsd;
                    runningPaidBsS += input.AmountBsS;
                    computedInputs.Add((request, input));
                }

                bool hasCustomerCredit = computedInputs.Any(ci => !string.IsNullOrWhiteSpace(ci.Request.CustomerCreditCurrency));
                if (hasCustomerCredit)
                {
                    if (_customerCreditService == null)
                    {
                        throw new InvalidOperationException("El servicio de saldo a favor no está configurado en esta instancia.");
                    }

                    if (!freshSale.CustomerId.HasValue)
                    {
                        throw new ArgumentException("La venta en espera debe tener un cliente registrado para consumir Saldo a Favor.");
                    }

                    if (_context.Database.IsNpgsql())
                    {
                        await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 3, freshSale.CustomerId.Value }, cancellationToken);
                    }
                }

                // Paso 14 (F2-S5): contextos de comision cargados una sola vez para
                // todos los metodos distintos; cada abono calcula su snapshot en memoria.
                var commercialMethodIds = computedInputs
                    .Where(item => string.IsNullOrWhiteSpace(item.Request.CustomerCreditCurrency))
                    .Select(item => item.Request.PaymentMethodId)
                    .Distinct()
                    .ToList();
                var feeRuleContexts = commercialMethodIds.Count > 0
                    ? await PaymentMethodFeeResolver.LoadRuleContextsAsync(
                        _context,
                        commercialMethodIds,
                        DateTime.UtcNow,
                        cancellationToken)
                    : new Dictionary<int, PaymentMethodFeeRuleContext>();

                // 22A-S2: un lock cubre todos los tenders (efectivo, electrónico o
                // Saldo a Favor) antes de asignar CreatedAt a cualquier SalePayment.
                CashDrawerSessionResponseDto? activeSession = null;
                var firstTenderInput = computedInputs.FirstOrDefault(ci => ci.Input.AmountUsd > 0m || ci.Input.AmountBsS > 0m);
                if (firstTenderInput.Input != null && _cashDrawerService != null)
                {
                    activeSession = await _cashDrawerService.GetOrCreateActiveSessionAsync(firstTenderInput.Input.Rate, cancellationToken);
                    if (activeSession != null)
                    {
                        await _cashDrawerService.LockOpenSessionForWriteAsync(activeSession.Id, cancellationToken);
                    }
                }

                foreach (var (request, input) in computedInputs)
                {
                    if (!string.IsNullOrWhiteSpace(request.CustomerCreditCurrency))
                    {
                        var normalizedIso = Core.Common.CurrencyCodeNormalizer.NormalizeToIso(request.CustomerCreditCurrency)
                            ?? request.CustomerCreditCurrency.Trim().ToUpperInvariant();
                        bool isUsdPocket = string.Equals(normalizedIso, "USD", StringComparison.OrdinalIgnoreCase);
                        decimal pocketDebit = isUsdPocket
                            ? Math.Round(input.AmountUsd, 2, MidpointRounding.AwayFromZero)
                            : Math.Round(input.AmountBsS, 2, MidpointRounding.AwayFromZero);

                        var debit = await _customerCreditService!.DebitPocketInTransactionAsync(
                            freshSale.CustomerId!.Value,
                            request.CustomerCreditCurrency!,
                            pocketDebit,
                            CustomerCreditMovementType.PosConsumption,
                            input.Rate,
                            actingUserId ?? sale?.CashierId ?? 1,
                            relatedSaleId: sale!.Id,
                            reason: $"Abono Pedido #{sale.Id}",
                            cancellationToken: cancellationToken);

                        string creditCurrencyCode = string.Equals(debit.CanonicalCurrency, "VES", StringComparison.OrdinalIgnoreCase)
                            ? "Bs.S"
                            : debit.CanonicalCurrency;

                        var creditPaymentEntity = new SalePayment
                        {
                            SaleId = sale.Id,
                            PaymentMethodId = null,
                            CustomerCreditMovementId = debit.PrimaryMovementId,
                            Amount = Math.Round(input.AmountUsd, 2, MidpointRounding.AwayFromZero),
                            AmountBsS = Math.Round(input.AmountBsS, 2, MidpointRounding.AwayFromZero),
                            ExchangeRate = input.Rate,
                            ReferenceNumber = PaymentReferenceRules.Normalize(request.ReferenceNumber),
                            CreatedAt = DateTime.UtcNow,
                            CurrencyCode = creditCurrencyCode,
                            OriginalAmount = pocketDebit
                        };
                        creditPaymentEntity.ApplyFeeSnapshot(PaymentMethodFeeSnapshot.None);
                        _context.SalePayments.Add(creditPaymentEntity);
                        continue;
                    }

                    var currencyCode = ResolvePaymentMethodCurrency(input.Method);
                    var paymentEntity = new SalePayment
                    {
                        SaleId = sale!.Id,
                        PaymentMethodId = request.PaymentMethodId,
                        Amount = Math.Round(input.AmountUsd, 2, MidpointRounding.AwayFromZero),
                        AmountBsS = Math.Round(input.AmountBsS, 2, MidpointRounding.AwayFromZero),
                        ExchangeRate = input.Rate,
                        ReferenceNumber = PaymentReferenceRules.Normalize(request.ReferenceNumber),
                        CreatedAt = DateTime.UtcNow,
                        CurrencyCode = currencyCode,
                        OriginalAmount = ResolveOriginalAmount(input.AmountUsd, input.AmountBsS, currencyCode)
                    };

                    // Paso 14 (S7/F2-S5): snapshot de comision por cada abono, calculado
                    // desde el contexto precargado. La transaccion es unica:
                    // la comision no altera montos ni caja.
                    var feeSnapshot = feeRuleContexts.TryGetValue(request.PaymentMethodId, out var feeRuleContext)
                        ? PaymentMethodFeeResolver.ComputeSnapshot(
                            feeRuleContext,
                            input.AmountUsd,
                            input.AmountBsS,
                            input.Rate,
                            localCurrencyCode)
                        : PaymentMethodFeeSnapshot.None;
                    paymentEntity.ApplyFeeSnapshot(feeSnapshot);

                    _context.SalePayments.Add(paymentEntity);

                    if (input.Method != null && input.Method.IsCash && (input.AmountUsd > 0m || input.AmountBsS > 0m) && activeSession != null)
                    {
                        var cashTx = new CashTransaction
                        {
                            SessionId = activeSession.Id,
                            Type = CashTransactionType.Income,
                            Source = CashTransactionSource.SalePayment,
                            AmountUsd = input.AmountUsd,
                            ExchangeRate = input.Rate,
                            AmountLocal = Math.Round(input.AmountBsS, 2, MidpointRounding.AwayFromZero),
                            IsPhysicalCash = true,
                            Description = $"Abono Venta #{saleId}",
                            TransactionTime = DateTime.UtcNow,
                            SaleId = sale.Id,
                            PaymentMethodId = request.PaymentMethodId,
                            // 8.211-T3b3 (S6): snapshot de la moneda fisica del abono.
                            CurrencyCode = currencyCode,
                            ReferenceNumber = paymentEntity.ReferenceNumber
                        };
                        _context.CashTransactions.Add(cashTx);
                    }
                }

                var resultDto = await PersistHoldPaymentWithIdempotencyAsync(
                    sale!,
                    idempotencyKey,
                    idempotencyPayloadHash,
                    idempotencyRequestPath,
                    actingUserId,
                    cancellationToken);

                if (dbTransaction != null)
                {
                    await dbTransaction.CommitAsync(cancellationToken);
                }

                await NotifyHoldOrdersChangedAsync();
                return resultDto;
            }
            catch (Exception ex)
            {
                if (dbTransaction != null)
                {
                    await dbTransaction.RollbackAsync(cancellationToken);
                }

                if (string.Equals(operationName, "AddPaymentToHoldSale", StringComparison.Ordinal))
                {
                    _logger?.LogError(ex, "[SalesService] Error al registrar abono en venta #{SaleId}. Transacción revertida.", saleId);
                }
                else
                {
                    _logger?.LogError(ex, "[SalesService] Error al registrar abonos por lote en venta #{SaleId}. Transacción revertida.", saleId);
                }
                throw;
            }
            finally
            {
                dbTransaction?.Dispose();
            }
        }, cancellationToken);
    }

    private async Task<SaleDto> PersistHoldPaymentWithIdempotencyAsync(
        Sale sale,
        string? idempotencyKey,
        byte[]? idempotencyPayloadHash,
        string requestPath,
        int? actingUserId,
        System.Threading.CancellationToken cancellationToken)
    {
        // Save payments first so the DB/InMemory assigns real SalePayment.Id values before serializing the replay.
        await _context.SaveChangesAsync(cancellationToken);

        var resultDto = MapToDto(sale);
        if (!string.IsNullOrWhiteSpace(idempotencyKey) && idempotencyPayloadHash != null)
        {
            RegisterIdempotencyRecord(
                idempotencyKey,
                idempotencyPayloadHash,
                requestPath,
                JsonSerializer.Serialize(resultDto),
                actingUserId);
            await _context.SaveChangesAsync(cancellationToken);
        }

        return resultDto;
    }

    // Cálculo y validación compartidos de un abono individual (tasa anclada BCV, montos,
    // límite acumulado y regla de efectivo a montos enteros). Se usa tanto en el flujo de
    // abono simple como en el batch; `runningPaidUsd`/`runningPaidBsS` son lo ya abonado +
    // abonos del lote en cada dominio.
    private async Task<ComputedPaymentInput> ComputePaymentInputsAsync(
        int saleId,
        MonetaryProfileSnapshot monetaryProfile,
        decimal saleTotalUsd,
        decimal saleTotalBsS,
        decimal saleAppliedRate,
        decimal runningPaidUsd,
        decimal runningPaidBsS,
        AddPaymentRequestDto request,
        string contextLabel,
        Dictionary<int, PaymentMethod>? preloadedMethods = null,
        bool? preloadedHasConfiguredMethods = null)
    {
        // 8.6-B3/8.5-A5: Tasa del abono anclada a la BCV del día cuando el cliente la envía.
        // 8.211-T6-U4: a manual pair needs its 8dp calculation quote. Falling back to the 4dp
        // persisted snapshot silently loses precision; require the client to send the rate.
        if (request.ExchangeRate <= 0m && UsesManualPairRate(monetaryProfile))
        {
            throw new ArgumentException(
                "La tasa de cálculo de 8 decimales es obligatoria para abonar una venta con par manual.");
        }

        decimal rate = request.ExchangeRate > 0
            ? await ResolveAnchoredRateAsync(request.ExchangeRate, contextLabel: contextLabel, referenceId: saleId)
            : saleAppliedRate;
        decimal amountUsd = request.AmountUSD > 0
            ? Math.Round(request.AmountUSD, 2, MidpointRounding.AwayFromZero)
            : (rate > 0 ? Math.Round(request.AmountBsS / rate, 2, MidpointRounding.AwayFromZero) : 0m);

        if (amountUsd <= 0 && request.AmountBsS <= 0)
        {
            throw new ArgumentException("El monto del abono debe ser mayor a cero.");
        }

        var (resolvedAmountUsd, resolvedAmountBsS) = ResolveConsistentPaymentAmounts(amountUsd, request.AmountBsS, rate);

        // 8.185-T3 (decisión mantenedor): guard DUAL — el exceso en USD que proviene del escalón de
        // la política cash no rechaza si el dominio Bs.S todavía cubre el total EFECTIVO (misma
        // familia que el gate de cobertura del completar venta). Con ExactMath (efectivo == canónico)
        // el comportamiento queda como hoy; subpagos y lote conservan su semántica.
        bool exceedsUsd = runningPaidUsd + resolvedAmountUsd > saleTotalUsd + 0.05m;
        bool exceedsBsS = runningPaidBsS + resolvedAmountBsS > saleTotalBsS + 0.05m * rate;
        if (exceedsUsd && exceedsBsS)
        {
            throw new ArgumentException("El monto del abono excede el total pendiente de la venta.");
        }

        if (!string.IsNullOrWhiteSpace(request.CustomerCreditCurrency))
        {
            return new ComputedPaymentInput(rate, resolvedAmountUsd, resolvedAmountBsS, null);
        }

        // SEC-11: Validate payment method is active and not soft-deleted.
        PaymentMethod? method;
        bool hasConfiguredPaymentMethods;
        if (preloadedMethods != null)
        {
            preloadedMethods.TryGetValue(request.PaymentMethodId, out method);
            hasConfiguredPaymentMethods = preloadedHasConfiguredMethods
                ?? (method != null || await _context.PaymentMethods.AsNoTracking().IgnoreQueryFilters().AnyAsync());
        }
        else
        {
            method = await _context.PaymentMethods
                .AsNoTracking()
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(pm => pm.Id == request.PaymentMethodId);
            hasConfiguredPaymentMethods = method != null || await _context.PaymentMethods.AsNoTracking().IgnoreQueryFilters().AnyAsync();
        }
        if (hasConfiguredPaymentMethods && (method == null || !method.IsActive || method.IsDeleted))
        {
            throw new ArgumentException($"Método de pago inválido o inactivo: PaymentMethodId={request.PaymentMethodId}. Verifique la configuración de métodos de pago.");
        }

        if (method != null)
        {
            EnsurePaymentMethodCurrencyMatchesProfile(monetaryProfile, method);
            PaymentValidationHelper.NormalizeAndValidateReference(method, request.ReferenceNumber);
        }

        // Multi-leg Change (S1): local cash accepts 2-decimal amounts (no integer-only rule).
        return new ComputedPaymentInput(rate, resolvedAmountUsd, resolvedAmountBsS, method);
    }

    private const decimal PaymentAmountConsistencyToleranceUsd = PaymentValidationHelper.PaymentAmountConsistencyToleranceUsd;

    private static (decimal AmountUsd, decimal AmountBsS) ResolveConsistentPaymentAmounts(decimal amountUsd, decimal amountBsS, decimal rate)
        => PaymentValidationHelper.ResolveConsistentPaymentAmounts(amountUsd, amountBsS, rate);

    // 8.211-T3b1 (S6/S8): moneda congelada del abono. La autoridad es la moneda PERSISTIDA del
    // método; el nombre solo se usa como fallback legacy; un método ausente cae a la moneda local.
    private static string ResolvePaymentMethodCurrency(PaymentMethod? method)
        => method is null
            ? PaymentMethodCurrencyResolver.LocalCurrency
            : PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name);

    // 8.211-T3c2/T3c3c1 (S6): importe original del abono en la moneda del medio de pago. USD usa
    // el monto dólar; cualquier moneda local/secundaria (Bs.S, COP, MXN, EUR) usa el monto local.
    private static decimal ResolveOriginalAmount(decimal amountUsd, decimal amountLocal, string? currencyCode)
        => string.Equals(currencyCode, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal)
            ? amountUsd
            : amountLocal;

    private sealed record ComputedPaymentInput(decimal Rate, decimal AmountUsd, decimal AmountBsS, PaymentMethod? Method);
}
