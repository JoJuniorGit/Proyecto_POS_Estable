using Core.Common;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class CashDrawerService
{
    public async Task<CashTransactionResponseDto> AddTransactionAsync(
        int sessionId,
        CashTransactionType type,
        CashTransactionSource source,
        decimal amountLocal,
        decimal amountUsd,
        decimal exchangeRate,
        string description,
        int? referenceId = null,
        bool isPhysicalCash = true,
        int? paymentMethodId = null,
        CancellationToken cancellationToken = default,
        CashTransactionIdempotency? idempotency = null,
        string? resolvedCurrencyCode = null)
    {
        // Opening/Closing snapshots belong to the internal open/close/rollover lifecycle and must
        // keep working while the cash lock is active; every other physical movement is guarded.
        if (isPhysicalCash && source is not (CashTransactionSource.Opening or CashTransactionSource.Closing))
        {
            await _shiftOperationalLockGuard.EnsureCashOperationsAllowedAsync(cancellationToken);
        }

        return await AddTransactionCoreAsync(
            sessionId: sessionId,
            type: type,
            source: source,
            amountLocal: amountLocal,
            amountUsd: amountUsd,
            exchangeRate: exchangeRate,
            description: description,
            referenceId: referenceId,
            isPhysicalCash: isPhysicalCash,
            paymentMethodId: paymentMethodId,
            referenceNumber: null,
            validateMethodReference: true,
            cancellationToken: cancellationToken,
            idempotency: idempotency,
            resolvedCurrencyCode: resolvedCurrencyCode);
    }

    /// <summary>
    /// Variante con referencia de pago para movimientos manuales de caja: normaliza/valida la
    /// referencia contra PaymentMethod.RequiresReference y la persiste recortada en el movimiento.
    /// </summary>
    public async Task<CashTransactionResponseDto> AddTransactionWithReferenceAsync(
        int sessionId,
        CashTransactionType type,
        CashTransactionSource source,
        decimal amountLocal,
        decimal amountUsd,
        decimal exchangeRate,
        string description,
        string? referenceNumber,
        int? referenceId = null,
        bool isPhysicalCash = true,
        int? paymentMethodId = null,
        CancellationToken cancellationToken = default,
        CashTransactionIdempotency? idempotency = null,
        string? resolvedCurrencyCode = null)
    {
        if (isPhysicalCash && source is not (CashTransactionSource.Opening or CashTransactionSource.Closing))
        {
            await _shiftOperationalLockGuard.EnsureCashOperationsAllowedAsync(cancellationToken);
        }

        return await AddTransactionCoreAsync(
            sessionId: sessionId,
            type: type,
            source: source,
            amountLocal: amountLocal,
            amountUsd: amountUsd,
            exchangeRate: exchangeRate,
            description: description,
            referenceId: referenceId,
            isPhysicalCash: isPhysicalCash,
            paymentMethodId: paymentMethodId,
            referenceNumber: referenceNumber,
            validateMethodReference: true,
            cancellationToken: cancellationToken,
            idempotency: idempotency,
            resolvedCurrencyCode: resolvedCurrencyCode);
    }

    private async Task<CashTransactionResponseDto> AddTransactionCoreAsync(
        int sessionId,
        CashTransactionType type,
        CashTransactionSource source,
        decimal amountLocal,
        decimal amountUsd,
        decimal exchangeRate,
        string description,
        int? referenceId,
        bool isPhysicalCash,
        int? paymentMethodId,
        string? referenceNumber,
        bool validateMethodReference,
        CancellationToken cancellationToken,
        CashTransactionIdempotency? idempotency,
        string? resolvedCurrencyCode)
    {
        if (amountLocal <= 0 && source != CashTransactionSource.Closing && source != CashTransactionSource.Opening)
        {
            throw new ArgumentException("El monto de la transacción debe ser mayor a cero.", nameof(amountLocal));
        }

        if (idempotency is not null)
        {
            ValidateIdempotencyFields(idempotency.Key, idempotency.RequestPath, idempotency.PayloadHash, nameof(idempotency));
        }

        // 8.212-WU2 follow-up: a physical manual movement (CASH IN/OUT, adjustment, petty cash)
        // without an explicit method must land in the drawer bucket of its currency. Otherwise the
        // total balance includes it while the per-method breakdown does not, and the daily-closure
        // rollover rejects the opening breakdown. Opening/Closing are session-level snapshots and
        // stay method-less by design.
        if (isPhysicalCash
            && paymentMethodId is null
            && source is not (CashTransactionSource.Opening or CashTransactionSource.Closing))
        {
            string movementCurrency = await ResolveTransactionCurrencyCodeAsync(
                type,
                source,
                paymentMethodId,
                cancellationToken,
                resolvedCurrencyCode);
            paymentMethodId = await ResolveDefaultPhysicalPaymentMethodIdAsync(
                movementCurrency,
                cancellationToken);
        }

        string? normalizedReference = PaymentReferenceRules.Normalize(referenceNumber);
        if (validateMethodReference && paymentMethodId is int methodIdForReference)
        {
            var referenceMethod = await _context.PaymentMethods
                .AsNoTracking()
                .FirstOrDefaultAsync(method => method.Id == methodIdForReference, cancellationToken);
            if (referenceMethod is not null)
            {
                normalizedReference = PaymentValidationHelper.NormalizeAndValidateReference(referenceMethod, referenceNumber);
            }
        }

        bool isInMemory = _context.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) == true;
        var ambientTransaction = _context.Database.CurrentTransaction;
        bool ownsTransaction = !isInMemory && ambientTransaction == null;

        if (idempotency is not null && !ownsTransaction && !isInMemory)
        {
            throw new InvalidOperationException(
                "La idempotencia transaccional del movimiento manual requiere que el servicio controle su propia transacción.");
        }

        async Task<CashTransactionResponseDto> ExecuteWithinTransactionAsync()
        {
            IDbContextTransaction? ownTransaction = null;
            if (ownsTransaction)
            {
                ownTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            }

            try
            {
                // 8.202-H1 (S1): el lock se toma ANTES de validar el estado de la sesión. Si un
                // cierre gana la carrera mientras esperamos, la relectura posterior lo detecta y
                // aborta la escritura en lugar de persistir sobre una sesión ya cerrada.
                if (isPhysicalCash && source != CashTransactionSource.Closing && _context.Database.IsNpgsql())
                {
                    if (_context.Database.CurrentTransaction is null)
                    {
                        throw new InvalidOperationException(
                            "La transacción de caja debe ejecutarse dentro de una transacción activa para que el advisory lock sea efectivo.");
                    }

                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0})",
                        new object[] { sessionId },
                        cancellationToken);
                }

                if (source != CashTransactionSource.Closing)
                {
                    var targetSession = await _context.CashDrawerSessions
                        .AsNoTracking()
                        .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
                    if (targetSession == null)
                    {
                        throw new InvalidOperationException("La sesión de caja indicada no existe.");
                    }
                    if (targetSession.Status != CashDrawerStatus.Open)
                    {
                        throw new InvalidOperationException("No se pueden registrar movimientos en una sesión de caja cerrada.");
                    }
                }

                // 8.202-H2 (S4): replay bajo el lock de sesión. El chequeo del controlador ocurrió
                // antes del lock; esta relectura cierra la ventana entre dos peticiones concurrentes
                // con la MISMA clave sin ejecutar el efecto una segunda vez.
                if (idempotency is not null)
                {
                    var replay = await _idempotency.TryReadAsync(idempotency, cancellationToken);
                    if (replay is not null)
                    {
                        if (ownTransaction is not null)
                        {
                            await ownTransaction.RollbackAsync(CancellationToken.None);
                        }
                        return replay;
                    }
                }

                string currencyCode = await ResolveTransactionCurrencyCodeAsync(type, source, paymentMethodId, cancellationToken, resolvedCurrencyCode);

                if (type == CashTransactionType.Expense && isPhysicalCash && source != CashTransactionSource.Closing)
                {
                    string localDrawerCurrency = await ResolveLocalDrawerCurrencyAsync(cancellationToken);
                    string? normalizedTxCurrency = Core.Common.CurrencyCodeNormalizer.NormalizeToIso(currencyCode) ?? currencyCode;
                    string? normalizedLocalDrawer = Core.Common.CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;
                    bool isUsdDrawerBucket = string.Equals(normalizedTxCurrency, "USD", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(normalizedLocalDrawer, "USD", StringComparison.OrdinalIgnoreCase);
                    decimal requiredAmount = isUsdDrawerBucket ? amountUsd : amountLocal;
                    PettyCashCurrency requiredCurrency = isUsdDrawerBucket ? PettyCashCurrency.Usd : PettyCashCurrency.BsS;
                    string bucketCurrency = isUsdDrawerBucket ? PaymentMethodCurrencyResolver.Usd : localDrawerCurrency;

                    // S2 (#9): the chosen physical method must cover the payout. A missing row
                    // (when the session does have method rows) counts as zero balance.
                    if (paymentMethodId.HasValue)
                    {
                        var methodBalances = await GetPhysicalMethodBalancesAsync(sessionId, cancellationToken);
                        if (methodBalances is { Count: > 0 })
                        {
                            var methodBalance = methodBalances
                                .FirstOrDefault(balance => balance.PaymentMethodId == paymentMethodId.Value);
                            // SalePayment expenses always leave the local bucket even when the
                            // row carries the sale's USD method id; only matching buckets compare.
                            bool compareMethod = methodBalance is null
                                || MonetaryRateResolver.IsSameCurrency(methodBalance.CurrencyCode, bucketCurrency);
                            if (compareMethod && (methodBalance?.CurrentBalance ?? 0m) < requiredAmount)
                            {
                                throw new InvalidOperationException("Saldo de efectivo en caja insuficiente para realizar el egreso.");
                            }
                        }
                    }

                    // The drawer-wide aggregate stays the legacy fallback for sessions without
                    // per-method rows and a secondary invariant for partially-attributed drawers.
                    decimal currentBalance = await GetPhysicalBalanceAsync(sessionId, requiredCurrency, cancellationToken);
                    if (currentBalance < requiredAmount)
                    {
                        throw new InvalidOperationException("Saldo de efectivo en caja insuficiente para realizar el egreso.");
                    }
                }

                var transaction = new CashTransaction
                {
                    SessionId = sessionId,
                    TransactionTime = DateTime.UtcNow,
                    Type = type,
                    Source = source,
                    AmountUsd = amountUsd,
                    AmountLocal = amountLocal,
                    ExchangeRate = exchangeRate,
                    Description = description,
                    SaleId = referenceId,
                    IsPhysicalCash = isPhysicalCash,
                    PaymentMethodId = paymentMethodId,
                    CurrencyCode = currencyCode,
                    ReferenceNumber = normalizedReference
                };

                _context.CashTransactions.Add(transaction);
                await _context.SaveChangesAsync(cancellationToken);

                var dto = MapTransaction(transaction);

                if (idempotency is not null)
                {
                    // Misma transacción que el movimiento: si el insert choca con una clave
                    // concurrente, el rollback revierte también el CashTransaction.
                    await _idempotency.PersistAsync(idempotency, dto, cancellationToken);
                }

                if (ownTransaction != null)
                {
                    await ownTransaction.CommitAsync(cancellationToken);
                }

                return dto;
            }
            catch (DbUpdateException ex) when (idempotency is not null && CashDrawerIdempotencyStore.IsUniqueViolation(ex))
            {
                // La clave la ganó otra transacción: se revierte este movimiento y se replica la
                // respuesta ya confirmada. PostgreSQL bloquea el insert hasta que la otra tx
                // commitea, por lo que al llegar acá el ganador ya es visible.
                if (ownTransaction is not null)
                {
                    try
                    {
                        await ownTransaction.RollbackAsync(CancellationToken.None);
                    }
                    catch
                    {
                        // La conexión puede haberse perdido; el dispose cierra el intento.
                    }
                }

                _context.ChangeTracker.Clear();
                var replay = await _idempotency.TryReadAsync(idempotency, CancellationToken.None);
                if (replay is not null)
                {
                    return replay;
                }

                throw;
            }
            catch
            {
                if (ownTransaction != null)
                {
                    await ownTransaction.RollbackAsync(cancellationToken);
                }
                throw;
            }
            finally
            {
                if (ownTransaction != null)
                {
                    await ownTransaction.DisposeAsync();
                }
            }
        }

        if (ownsTransaction)
        {
            var dto = await _context.Database.CreateExecutionStrategy().ExecuteAsync<object?, CashTransactionResponseDto?>(
                state: null,
                operation: async (_, _, _) => (CashTransactionResponseDto?)await ExecuteWithinTransactionAsync(),
                verifySucceeded: async (_, _, verifyToken) =>
                {
                    bool exists = await _idempotency.ExistsAsync(idempotency, verifyToken);
                    return new ExecutionResult<CashTransactionResponseDto?>(exists, default);
                },
                cancellationToken: cancellationToken);

            if (dto is not null)
            {
                return dto;
            }

            // verifySucceeded=true: el commit sí ocurrió aunque la conexión se cortó. Se recupera
            // la respuesta persistida en lugar de repetir el movimiento.
            _context.ChangeTracker.Clear();
            dto = await _idempotency.TryReadAsync(idempotency!, cancellationToken);
            return dto ?? throw new InvalidOperationException("No se pudo confirmar el resultado de la transacción de caja.");
        }

        return await ExecuteWithinTransactionAsync();
    }

    public async Task<CashTransactionResponseDto> RecordSaleChangeAsync(
        int sessionId,
        decimal changeUsd,
        decimal changeBsS,
        decimal exchangeRate,
        string description,
        int saleId,
        int? cashPaymentMethodId,
        decimal pendingCashIncomeBsS = 0m,
        CancellationToken cancellationToken = default)
    {
        // Change is always a physical cash payout from the drawer.
        await _shiftOperationalLockGuard.EnsureCashOperationsAllowedAsync(cancellationToken);

        if (changeBsS <= 0m)
        {
            throw new ArgumentException("El vuelto debe ser mayor a cero.", nameof(changeBsS));
        }
        if (exchangeRate <= 0m)
        {
            throw new ArgumentException("La tasa de cambio debe ser mayor a cero.", nameof(exchangeRate));
        }

        bool isInMemory = _context.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) == true;

        if (!isInMemory)
        {
            if (_context.Database.CurrentTransaction == null)
            {
                throw new InvalidOperationException("RecordSaleChangeAsync debe ejecutarse dentro de la transacción compartida del cobro para que el advisory lock sea efectivo.");
            }

            // 8.203 (auditoría R-04): no alcanza con tomar el lock; se revalida Open dentro de
            // la región bloqueada para que un cierre concurrente no reciba un vuelto tardío.
            await LockOpenSessionForWriteAsync(sessionId, cancellationToken);
        }
        else
        {
            var sessionStatus = await _context.CashDrawerSessions
                .AsNoTracking()
                .Where(session => session.Id == sessionId)
                .Select(session => (CashDrawerStatus?)session.Status)
                .FirstOrDefaultAsync(cancellationToken);
            if (sessionStatus != CashDrawerStatus.Open)
            {
                throw new InvalidOperationException("No se pueden registrar movimientos en una sesión de caja cerrada.");
            }
        }

        // 8.211-T3c3c1 (S4): the change belongs to the same local drawer currency used for the
        // movement and the operator-facing message (VES still displays as Bs.S).
        var localDrawerCurrency = await ResolveLocalDrawerCurrencyAsync(cancellationToken);
        if (cashPaymentMethodId is null)
        {
            // The change leaves the local physical drawer: attribute it to the canonical local
            // cash method so the per-method rollover keeps matching the total balance.
            cashPaymentMethodId = await ResolveDefaultPhysicalPaymentMethodIdAsync(
                localDrawerCurrency,
                cancellationToken);
        }

        var currentBalanceDb = await GetCurrentBalanceLocalAsync(sessionId, cancellationToken);
        decimal available = currentBalanceDb + pendingCashIncomeBsS;
        if (available < changeBsS)
        {
            // 8.153 (SEC-06): sin exponer el efectivo disponible (arqueo ciego); el vuelto requerido
            // es dato del propio operador que completa la venta.
            throw new InvalidOperationException($"Saldo de efectivo en caja insuficiente para registrar el vuelto de la venta #{saleId}. Vuelto requerido: {MoneyFormat.N2(changeBsS)} {localDrawerCurrency}.");
        }

        var changeTx = new CashTransaction
        {
            SessionId = sessionId,
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.SalePayment,
            AmountUsd = Math.Round(changeUsd, 2, MidpointRounding.AwayFromZero),
            AmountLocal = Math.Round(changeBsS, 2, MidpointRounding.AwayFromZero),
            ExchangeRate = exchangeRate,
            IsPhysicalCash = true,
            SaleId = saleId,
            PaymentMethodId = cashPaymentMethodId,
            Description = description,
            TransactionTime = DateTime.UtcNow,
            // 8.211-T3b3 (S6): el vuelto sale siempre de la gaveta local (primaria en Single y
            // secundaria normalizada en Dual).
            CurrencyCode = localDrawerCurrency
        };

        _context.CashTransactions.Add(changeTx);
        return MapTransaction(changeTx);
    }

    public async Task<System.Collections.Generic.List<CashTransactionResponseDto>> GetHistoryAsync(int limit = 300, CancellationToken cancellationToken = default)
    {
        return await _context.CashTransactions
            .AsNoTracking()
            .Where(t => t.IsPhysicalCash)
            .OrderByDescending(t => t.TransactionTime)
            .Take(limit)
            .Select(t => new CashTransactionResponseDto
            {
                Id = t.Id,
                SessionId = t.SessionId,
                TransactionTime = t.TransactionTime,
                Type = t.Type,
                Source = t.Source,
                AmountUsd = t.AmountUsd,
                ExchangeRate = t.ExchangeRate,
                AmountLocal = t.AmountLocal,
                Description = t.Description,
                ReferenceId = t.ReferenceId,
                SaleId = t.SaleId,
                InvoiceNumber = t.Sale != null ? t.Sale.InvoiceNumber : null,
                IsPhysicalCash = t.IsPhysicalCash,
                PaymentMethodId = t.PaymentMethodId,
                CurrencyCode = t.CurrencyCode,
                ReferenceNumber = t.ReferenceNumber
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<Core.DTOs.PagedResultDto<CashTransactionResponseDto>> GetHistoryPagedAsync(int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var defaultStartUtc = DateTime.UtcNow.AddDays(-SalesHistoryService.DefaultHistoryWindowDays);

        var query = _context.CashTransactions
            .AsNoTracking()
            .Where(t => t.IsPhysicalCash && t.TransactionTime >= defaultStartUtc);

        var totalCount = await query.CountAsync(cancellationToken);
        var hasMore = (page * pageSize) < totalCount;

        var items = await query
            .OrderByDescending(t => t.TransactionTime)
            // Lote 20: desempate estable para la paginación de movimientos con la misma marca de tiempo.
            .ThenByDescending(t => t.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(t => new CashTransactionResponseDto
            {
                Id = t.Id,
                SessionId = t.SessionId,
                TransactionTime = t.TransactionTime,
                Type = t.Type,
                Source = t.Source,
                AmountUsd = t.AmountUsd,
                ExchangeRate = t.ExchangeRate,
                AmountLocal = t.AmountLocal,
                Description = t.Description,
                ReferenceId = t.ReferenceId,
                SaleId = t.SaleId,
                InvoiceNumber = t.Sale != null ? t.Sale.InvoiceNumber : null,
                IsPhysicalCash = t.IsPhysicalCash,
                PaymentMethodId = t.PaymentMethodId,
                CurrencyCode = t.CurrencyCode,
                ReferenceNumber = t.ReferenceNumber
            })
            .ToListAsync(cancellationToken);

        return new Core.DTOs.PagedResultDto<CashTransactionResponseDto>(items, totalCount, hasMore);
    }

    /// <summary>
    /// Default drawer method for a physical movement without an explicit method. Prefers the
    /// canonical cash method of the movement currency (DisplayOrder, then Id) so the movement is
    /// attributed to a per-method bucket. Returns null only when the catalog has no active cash
    /// method for that currency.
    /// </summary>
    private async Task<int?> ResolveDefaultPhysicalPaymentMethodIdAsync(
        string currencyCode,
        CancellationToken cancellationToken)
    {
        var methods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(method => method.IsCash && method.IsActive && !method.IsDeleted)
            .OrderBy(method => method.DisplayOrder)
            .ThenBy(method => method.Id)
            .Select(method => new { method.Id, method.Currency, method.Name })
            .ToListAsync(cancellationToken);

        string? targetIso = CurrencyCodeNormalizer.NormalizeToIso(currencyCode);
        foreach (var method in methods)
        {
            string methodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(
                method.Currency,
                method.Name);
            if (string.Equals(
                    CurrencyCodeNormalizer.NormalizeToIso(methodCurrency),
                    targetIso,
                    StringComparison.Ordinal))
            {
                return method.Id;
            }
        }

        return null;
    }

    /// <summary>
    /// 8.211-T3b3 (S6): moneda fisica congelada del movimiento al momento de la escritura.
    /// Apertura, cierre, vuelto, adelanto, ajustes y cash-in/out usan la moneda local (la primaria
    /// del perfil en modo Single); un ingreso por venta efectiva, un abono CxC y un reembolso usan
    /// la moneda PERSISTIDA del metodo (el nombre solo resuelve filas legadas); sin metodo, todo cae
    /// a la moneda local. Caja chica y su reversa fijan su propia moneda en
    /// <see cref="PettyCashService"/>.
    /// </summary>
    private async Task<string> ResolveTransactionCurrencyCodeAsync(
        CashTransactionType type,
        CashTransactionSource source,
        int? paymentMethodId,
        CancellationToken cancellationToken,
        string? resolvedCurrencyCode = null)
    {
        // 8.211-T6-U3: opening already resolved the local drawer currency; reuse it instead of
        // reading the profile twice for the same logical operation.
        if (!string.IsNullOrWhiteSpace(resolvedCurrencyCode))
        {
            return resolvedCurrencyCode;
        }

        if (source == CashTransactionSource.SalePayment && type == CashTransactionType.Expense)
        {
            return await ResolveLocalDrawerCurrencyAsync(cancellationToken);
        }

        // 8.211-T3c3b2 (S6/S8): un CashIn/CashOut/ajuste manual con método persistido pertenece a
        // la gaveta de ESE método (p. ej. fondo USD de caja chica); sin método sigue siendo local.
        bool usesMethodCurrency = source is CashTransactionSource.SalePayment
            or CashTransactionSource.CreditPayment
            or CashTransactionSource.CreditRefund
            or CashTransactionSource.CashIn
            or CashTransactionSource.CashOut
            or CashTransactionSource.ManualAdjustment;

        if (!usesMethodCurrency || paymentMethodId is null)
        {
            return await ResolveLocalDrawerCurrencyAsync(cancellationToken);
        }

        var method = await _context.PaymentMethods
            .AsNoTracking()
            .Where(candidate => candidate.Id == paymentMethodId.Value)
            .Select(candidate => new { candidate.Currency, candidate.Name })
            .FirstOrDefaultAsync(cancellationToken);

        return method is null
            ? await ResolveLocalDrawerCurrencyAsync(cancellationToken)
            : PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name);
    }
}
