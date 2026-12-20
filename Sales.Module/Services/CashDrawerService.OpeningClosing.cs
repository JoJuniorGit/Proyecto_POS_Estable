using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Exceptions;

namespace Sales.Module.Services;

public partial class CashDrawerService
{
    /// <inheritdoc />
    public async Task<CashDrawerSessionHeaderDto?> GetActiveSessionHeaderAsync(CancellationToken cancellationToken = default)
    {
        var header = await _context.CashDrawerSessions
            .AsNoTracking()
            .Where(s => s.Status == CashDrawerStatus.Open)
            .Select(s => new CashDrawerSessionHeaderDto
            {
                Id = s.Id,
                OpenedAt = s.OpenedAt,
                Status = s.Status,
                OpeningBalanceLocal = s.OpeningBalanceLocal,
                OpeningBalanceUsd = s.OpeningBalanceUsd,
                OpeningExchangeRate = s.OpeningExchangeRate,
                IsCashOperationsLocked = s.IsCashOperationsLocked,
                CashLockedAtUtc = s.CashLockedAtUtc,
                CashLockedByUserId = s.CashLockedByUserId,
                IsSalesLocked = s.IsSalesLocked,
                SalesLockedAtUtc = s.SalesLockedAtUtc,
                SalesLockedByUserId = s.SalesLockedByUserId
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (header is null)
        {
            return null;
        }

        var (cashLockedByName, salesLockedByName) = await ResolveLockedByNamesAsync(
            header.CashLockedByUserId,
            header.SalesLockedByUserId,
            cancellationToken);

        return header with
        {
            CashLockedByName = cashLockedByName,
            SalesLockedByName = salesLockedByName
        };
    }

    private async Task<(string? CashLockedByName, string? SalesLockedByName)> ResolveLockedByNamesAsync(
        int? cashLockedByUserId,
        int? salesLockedByUserId,
        CancellationToken cancellationToken)
    {
        var userIds = new[] { cashLockedByUserId, salesLockedByUserId }
            .Where(userId => userId.HasValue)
            .Select(userId => userId!.Value)
            .Distinct()
            .ToList();
        if (userIds.Count == 0)
        {
            return (null, null);
        }

        var names = await _context.Users
            .AsNoTracking()
            .Where(user => userIds.Contains(user.Id))
            .Select(user => new { user.Id, user.Name })
            .ToDictionaryAsync(user => user.Id, user => user.Name, cancellationToken);

        return (
            cashLockedByUserId.HasValue ? names.GetValueOrDefault(cashLockedByUserId.Value) : null,
            salesLockedByUserId.HasValue ? names.GetValueOrDefault(salesLockedByUserId.Value) : null);
    }

    private async Task<CashDrawerSession?> LoadActiveSessionEntityAsync(CancellationToken cancellationToken = default)
    {
        return await _context.CashDrawerSessions
            .FirstOrDefaultAsync(s => s.Status == CashDrawerStatus.Open, cancellationToken);
    }

    public async Task<CashDrawerSessionResponseDto?> GetActiveSessionWithTransactionsAsync(CancellationToken cancellationToken = default)
    {
        var session = await _context.CashDrawerSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Status == CashDrawerStatus.Open, cancellationToken);

        if (session == null) return null;

        // Lote 21 (S6): recent rows only. The projection joins Sale just to read InvoiceNumber;
        // no full Sale entity is materialized.
        var transactions = await _context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SessionId == session.Id && t.IsPhysicalCash)
            .OrderByDescending(t => t.TransactionTime)
            .ThenByDescending(t => t.Id)
            .Take(RecentPhysicalTransactionsLimit)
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

        var (totalIncomeLocal, totalExpenseLocal) = await GetPhysicalSessionTotalsAsync(session.Id, cancellationToken);
        var methodBalances = await _balances.GetPhysicalMethodBalancesAsync(session.Id, cancellationToken);
        var currencySummaries = await GetCurrencySummaryProjectionAsync(session, cancellationToken);
        var (cashLockedByName, salesLockedByName) = await ResolveLockedByNamesAsync(
            session.CashLockedByUserId,
            session.SalesLockedByUserId,
            cancellationToken);
        return MapSession(session) with
        {
            Transactions = transactions,
            TotalPhysicalIncomeLocal = totalIncomeLocal,
            TotalPhysicalExpenseLocal = totalExpenseLocal,
            PhysicalMethodBalances = methodBalances.Count == 0 ? null : methodBalances,
            CurrencySummaries = currencySummaries,
            CashLockedByName = cashLockedByName,
            SalesLockedByName = salesLockedByName
        };
    }

    private async Task<(decimal IncomeLocal, decimal ExpenseLocal)> GetPhysicalSessionTotalsAsync(
        int sessionId,
        CancellationToken cancellationToken)
    {
        decimal income = await _context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SessionId == sessionId
                && t.IsPhysicalCash
                && t.Type == CashTransactionType.Income
                && t.Source != CashTransactionSource.Opening)
            .SumAsync(t => (decimal?)t.AmountLocal, cancellationToken) ?? 0m;

        decimal expense = await _context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SessionId == sessionId
                && t.IsPhysicalCash
                && t.Type == CashTransactionType.Expense
                && t.Source != CashTransactionSource.Closing)
            .SumAsync(t => (decimal?)t.AmountLocal, cancellationToken) ?? 0m;

        return (income, expense);
    }

    /// <inheritdoc />
    public async Task<CashDrawerSessionResponseDto> LockOpenSessionForWriteAsync(int sessionId, CancellationToken cancellationToken = default)
    {
        // 8.202-H1 (S2): el lock debe adquirirse ANTES de leer el estado. La relectura posterior
        // garantiza que un cierre que ganó la carrera no deje pasar una escritura sobre la sesión
        // ya cerrada (TOCTOU del chequeo previo al lock).
        if (_context.Database.IsNpgsql())
        {
            if (_context.Database.CurrentTransaction is null)
            {
                throw new InvalidOperationException(
                    "La sesión de caja debe bloquearse dentro de una transacción activa para que el advisory lock sea efectivo.");
            }

            await _context.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock({0})",
                new object[] { sessionId },
                cancellationToken);
        }

        var session = await _context.CashDrawerSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken)
            ?? throw new InvalidOperationException("La sesión de caja indicada no existe.");

        if (session.Status != CashDrawerStatus.Open)
        {
            throw new InvalidOperationException("No se pueden registrar movimientos en una sesión de caja cerrada.");
        }

        return MapSession(session);
    }

    public async Task<CashDrawerSessionResponseDto> GetOrCreateActiveSessionAsync(decimal currentExchangeRate, CancellationToken cancellationToken = default)
    {
        var session = await LoadActiveSessionEntityAsync(cancellationToken);
        if (session != null) return MapSession(session);

        var lastSession = await _context.CashDrawerSessions
            .AsNoTracking()
            .OrderByDescending(s => s.ClosedAt ?? s.OpenedAt)
            .FirstOrDefaultAsync(cancellationToken);

        decimal carryOverBalance = 0;
        decimal carryOverBalanceUsd = 0;
        if (lastSession != null)
        {
            carryOverBalance = lastSession.ClosingBalanceLocal ?? await GetCurrentBalanceLocalAsync(lastSession.Id, cancellationToken);
            // La gaveta USD sobrevive al turno: sin conteo informado se transfiere el saldo
            // físico teórico por moneda, nunca el agregado local.
            carryOverBalanceUsd = lastSession.ClosingBalanceUsd ?? await GetPhysicalBalanceAsync(lastSession.Id, PettyCashCurrency.Usd, cancellationToken);
        }

        try
        {
            return await OpenSessionAsync(carryOverBalance, currentExchangeRate, cancellationToken, carryOverBalanceUsd);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
        {
            var concurrentSession = await LoadActiveSessionEntityAsync(cancellationToken);
            if (concurrentSession != null)
            {
                return MapSession(concurrentSession);
            }
            throw;
        }
    }

    public async Task<CashDrawerSessionResponseDto> OpenSessionAsync(
        decimal openingBalanceLocal,
        decimal currentExchangeRate,
        CancellationToken cancellationToken = default,
        decimal openingBalanceUsd = 0m,
        IReadOnlyList<OpenSessionMethodBalanceRequest>? requestedMethodBalances = null,
        CashDrawerSessionIdempotency? idempotency = null)
    {
        if (openingBalanceLocal < 0)
        {
            throw new ArgumentException("El saldo inicial de apertura de caja no puede ser negativo.", nameof(openingBalanceLocal));
        }

        if (openingBalanceUsd < 0m)
        {
            throw new ArgumentException("El saldo inicial de apertura de caja en USD no puede ser negativo.", nameof(openingBalanceUsd));
        }

        if (currentExchangeRate <= 0)
        {
            throw new ArgumentException("La tasa de cambio para apertura de caja debe ser mayor a cero.", nameof(currentExchangeRate));
        }

        if (idempotency is not null)
        {
            ValidateIdempotencyFields(idempotency.Key, idempotency.RequestPath, idempotency.PayloadHash, nameof(idempotency));
        }

        // 8.211-T3c3d (S4/S5): the session rate is a persisted snapshot (18,4). BCV 2dp inputs
        // keep their value; a manual 8dp pair is frozen at 4dp.
        currentExchangeRate = PricingCalculator.RoundExchangeRate(currentExchangeRate, PricingCalculator.RateSnapshotDecimals);

        // 8.211-T6-U1 / 8.212-WU1: resolve the profile once before creating the session; a
        // settings failure must not leave an opening session behind.
        var monetaryProfile = await ResolveMonetaryProfileOrNullAsync(cancellationToken);
        var localDrawerCurrency = monetaryProfile is null
            ? PaymentMethodCurrencyResolver.LocalCurrency
            : CashDrawerBalanceService.ResolveLocalCurrency(monetaryProfile);

        // Replay antes del guard de sesión activa: en un reintento tras corte de red la sesión ya
        // existe y debe devolverse sin fallar con "Ya existe una sesión de caja activa".
        if (idempotency is not null)
        {
            var replay = await _idempotency.TryReadAsync(idempotency, cancellationToken);
            if (replay is not null)
            {
                return replay;
            }
        }

        if (await GetActiveSessionHeaderAsync(cancellationToken) != null)
        {
            throw new InvalidOperationException("Ya existe una sesión de caja activa.");
        }

        bool isInMemory = _context.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) == true;
        var ambientTransaction = _context.Database.CurrentTransaction;
        bool ownsTransaction = !isInMemory && ambientTransaction == null;

        if (idempotency is not null && !ownsTransaction && !isInMemory)
        {
            throw new InvalidOperationException(
                "La idempotencia transaccional de la apertura de caja requiere que el servicio controle su propia transacción.");
        }

        async Task<CashDrawerSessionResponseDto> ExecuteWithinTransactionAsync()
        {
            IDbContextTransaction? ownTransaction = null;
            if (ownsTransaction)
            {
                ownTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            }

            try
            {
                if (_context.Database.IsNpgsql())
                {
                    // SRE-02: Bloqueo consultivo en PostgreSQL para serializar la apertura concurrente de sesiones de caja
                    // (tanto bajo transacción propia como bajo transacción ambiente). Provider-safe: se omite en SQLite/InMemory.
                    await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(999888777)", cancellationToken);
                }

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

                if (await GetActiveSessionHeaderAsync(cancellationToken) != null)
                {
                    throw new InvalidOperationException("Ya existe una sesión de caja activa.");
                }

                var methodBalanceRows = await BuildSessionMethodBalancesAsync(
                    monetaryProfile,
                    localDrawerCurrency,
                    openingBalanceLocal,
                    openingBalanceUsd,
                    requestedMethodBalances,
                    cancellationToken);

                var session = new CashDrawerSession
                {
                    OpenedAt = DateTime.UtcNow,
                    OpeningBalanceLocal = openingBalanceLocal,
                    OpeningBalanceUsd = openingBalanceUsd,
                    OpeningExchangeRate = currentExchangeRate,
                    Status = CashDrawerStatus.Open
                };

                foreach (var methodBalance in methodBalanceRows)
                {
                    session.MethodBalances.Add(methodBalance);
                }

                _context.CashDrawerSessions.Add(session);
                await _context.SaveChangesAsync(cancellationToken);

                await AddTransactionAsync(
                    session.Id,
                    CashTransactionType.Income,
                    CashTransactionSource.Opening,
                    openingBalanceLocal,
                    currentExchangeRate > 0 ? openingBalanceLocal / currentExchangeRate : 0,
                    currentExchangeRate,
                    "Monto de apertura de caja",
                    cancellationToken: cancellationToken,
                    resolvedCurrencyCode: localDrawerCurrency
                );

                var dto = MapSession(session);
                if (idempotency is not null)
                {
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
                var replay = await TryRecoverAfterIdempotencyCollisionAsync(ownTransaction, idempotency);
                if (replay is not null)
                {
                    return replay;
                }

                throw;
            }
            catch (DbUpdateException ex)
            {
                if (ownTransaction != null)
                {
                    await ownTransaction.RollbackAsync(CancellationToken.None);
                }
                throw new InvalidOperationException("Ya existe una sesión de caja activa.", ex);
            }
            catch
            {
                if (ownTransaction != null)
                {
                    await ownTransaction.RollbackAsync(CancellationToken.None);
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

        return await ExecuteIdempotentSessionOperationAsync(
            ownsTransaction,
            idempotency,
            ExecuteWithinTransactionAsync,
            cancellationToken);
    }

    public Task<CashDrawerSessionResponseDto> CloseSessionAsync(
        decimal actualClosingBalanceLocal,
        decimal currentExchangeRate,
        decimal? actualClosingBalanceUsd = null,
        CancellationToken cancellationToken = default,
        int? expectedSessionId = null,
        CashDrawerSessionIdempotency? idempotency = null)
        => CloseSessionCoreAsync(
            actualClosingBalanceLocal,
            currentExchangeRate,
            actualClosingBalanceUsd,
            requireDailyClosure: true,
            expectedSessionId,
            idempotency,
            nextOpeningFundLocal: null,
            nextOpeningFundUsd: null,
            cancellationToken);

    /// <inheritdoc />
    public Task<CashDrawerSessionResponseDto> CloseSessionAsync(
        decimal actualClosingBalanceLocal,
        decimal currentExchangeRate,
        decimal? actualClosingBalanceUsd,
        decimal? nextOpeningFundLocal,
        decimal? nextOpeningFundUsd,
        CancellationToken cancellationToken = default,
        int? expectedSessionId = null,
        CashDrawerSessionIdempotency? idempotency = null)
        => CloseSessionCoreAsync(
            actualClosingBalanceLocal,
            currentExchangeRate,
            actualClosingBalanceUsd,
            requireDailyClosure: true,
            expectedSessionId,
            idempotency,
            nextOpeningFundLocal,
            nextOpeningFundUsd,
            cancellationToken);

    /// <summary>
    /// 22A-S3: <paramref name="requireDailyClosure"/> es true para el cierre manual (exige Reporte
    /// Z con actividad) y false para el rollover interno posterior a un Cierre Diario, que ya tiene
    /// su <see cref="DailyClosure"/> o conserva el camino legacy de arrastre directo.
    /// </summary>
    private async Task<CashDrawerSessionResponseDto> CloseSessionCoreAsync(
        decimal actualClosingBalanceLocal,
        decimal currentExchangeRate,
        decimal? actualClosingBalanceUsd,
        bool requireDailyClosure,
        int? expectedSessionId,
        CashDrawerSessionIdempotency? idempotency,
        decimal? nextOpeningFundLocal,
        decimal? nextOpeningFundUsd,
        CancellationToken cancellationToken)
    {
        if (actualClosingBalanceLocal < 0)
        {
            throw new ArgumentException("El saldo final de arqueo de caja no puede ser negativo.", nameof(actualClosingBalanceLocal));
        }

        // Model A (S2): the operator-specified next-shift fund, when provided, must be >= 0.
        if (nextOpeningFundLocal is < 0m)
        {
            throw new ArgumentException("El fondo de apertura del turno siguiente no puede ser negativo.", nameof(nextOpeningFundLocal));
        }

        if (nextOpeningFundUsd is < 0m)
        {
            throw new ArgumentException("El fondo de apertura en USD del turno siguiente no puede ser negativo.", nameof(nextOpeningFundUsd));
        }

        // T2b (Paso 13 / 8.188, S2): arqueo fisico de la gaveta USD. Opcional para no romper las
        // llamadas previas (null = sin conteo USD, se conserva el comportamiento anterior).
        if (actualClosingBalanceUsd is < 0m)
        {
            throw new ArgumentException("El saldo final de arqueo de caja en USD no puede ser negativo.", nameof(actualClosingBalanceUsd));
        }

        if (currentExchangeRate <= 0)
        {
            throw new ArgumentException("La tasa de cambio para cierre de caja debe ser mayor a cero.", nameof(currentExchangeRate));
        }

        if (idempotency is not null)
        {
            ValidateIdempotencyFields(idempotency.Key, idempotency.RequestPath, idempotency.PayloadHash, nameof(idempotency));
        }

        // 8.211-T3c3d (S4/S5): closing mirrors the opening snapshot scale (18,4).
        currentExchangeRate = PricingCalculator.RoundExchangeRate(currentExchangeRate, PricingCalculator.RateSnapshotDecimals);

        // Replay antes de buscar sesión abierta: en un reintento tras corte de red la sesión ya fue
        // cerrada y debe responderse con el DTO persistido sin fallar por falta de sesión abierta.
        if (idempotency is not null)
        {
            var replay = await _idempotency.TryReadAsync(idempotency, cancellationToken);
            if (replay is not null)
            {
                return replay;
            }
        }

        bool isInMemory = _context.Database.ProviderName?.Contains("InMemory", StringComparison.OrdinalIgnoreCase) == true;
        var ambientTransaction = _context.Database.CurrentTransaction;
        bool ownsTransaction = !isInMemory && ambientTransaction == null;

        if (idempotency is not null && !ownsTransaction && !isInMemory)
        {
            throw new InvalidOperationException(
                "La idempotencia transaccional del cierre de caja requiere que el servicio controle su propia transacción.");
        }

        async Task<CashDrawerSessionResponseDto> ExecuteWithinTransactionAsync()
        {
            IDbContextTransaction? ownTransaction = null;
            if (ownsTransaction)
            {
                ownTransaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            }

            try
            {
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

                var session = await LoadActiveSessionEntityAsync(cancellationToken);
                if (session == null)
                {
                    throw expectedSessionId.HasValue
                        ? new CashDrawerSessionConflictException(expectedSessionId.Value, null)
                        : new InvalidOperationException("No hay una sesión de caja activa para cerrar.");
                }

                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", new object[] { session.Id }, cancellationToken);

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

                    // El advisory lock sólo serializa la sección crítica: una escritura
                    // concurrente (lock operativo) pudo commitear después de nuestra lectura
                    // inicial. Hay que descartar la instancia rastreada (el identity map
                    // devolvería el xmin viejo) y recargar fresco antes de mutar y guardar.
                    int sessionId = session.Id;
                    _context.Entry(session).State = EntityState.Detached;
                    session = await _context.CashDrawerSessions
                        .FirstOrDefaultAsync(s => s.Id == sessionId && s.Status == CashDrawerStatus.Open, cancellationToken);
                    if (session == null)
                    {
                        throw expectedSessionId.HasValue
                            ? new CashDrawerSessionConflictException(expectedSessionId.Value, null)
                            : new InvalidOperationException("No hay una sesión de caja activa para cerrar.");
                    }
                }

                if (expectedSessionId.HasValue && session.Id != expectedSessionId.Value)
                {
                    throw new CashDrawerSessionConflictException(expectedSessionId.Value, session.Id);
                }

                // 22A-S3: el cierre manual exige Reporte Z cuando la sesión tuvo actividad
                // financiera. El rollover posterior a un Cierre Diario ya tiene su DailyClosure y
                // sigue funcionando; una sesión vacía (solo Opening/Closing) puede cerrarse.
                if (requireDailyClosure)
                {
                    bool hasDailyClosure = await _context.DailyClosures
                        .AsNoTracking()
                        .AnyAsync(closure => closure.SessionId == session.Id, cancellationToken);
                    if (!hasDailyClosure && await HasSessionActivityAsync(session, DateTime.UtcNow, cancellationToken))
                    {
                        throw new InvalidOperationException(
                            "La sesión de caja tiene actividad financiera y no tiene Cierre Diario (Reporte Z). Ejecute el Cierre Diario antes de cerrar la caja manualmente.");
                    }
                }


                var methodBalances = await _balances.GetMethodBalancesAsync(session.Id, cancellationToken);
                foreach (var (methodBalance, balance) in methodBalances)
                {
                    methodBalance.ClosingAmount = balance;
                }
                session.ClosedAt = DateTime.UtcNow;
                session.ClosingBalanceLocal = actualClosingBalanceLocal;
                // null conserva el comportamiento previo (sin conteo USD informado).
                session.ClosingBalanceUsd = actualClosingBalanceUsd;
                session.ClosingExchangeRate = currentExchangeRate;
                session.Status = CashDrawerStatus.Closed;

                await AddTransactionAsync(
                    session.Id,
                    CashTransactionType.Expense,
                    CashTransactionSource.Closing,
                    actualClosingBalanceLocal,
                    currentExchangeRate > 0 ? actualClosingBalanceLocal / currentExchangeRate : 0,
                    currentExchangeRate,
                    "Cierre de caja",
                    cancellationToken: cancellationToken
                );

                await _context.SaveChangesAsync(cancellationToken);

                var dto = MapSession(session);
                if (idempotency is not null)
                {
                    await _idempotency.PersistAsync(idempotency, dto, cancellationToken);
                }

                // Model A (S2): either fund present opens the next session clean (only its
                // opening snapshot, no carried movements or petty cash) in this same
                // transaction; both null keeps the legacy stay-closed behavior. The internal
                // rollover passes null here because it opens its own next session below.
                if (nextOpeningFundLocal.HasValue || nextOpeningFundUsd.HasValue)
                {
                    var explicitOpening = await BuildExplicitNextOpeningBalancesAsync(
                        nextOpeningFundLocal ?? 0m,
                        nextOpeningFundUsd ?? 0m,
                        carriedAmountsByMethodId: null,
                        carriedCurrencyByMethodId: null,
                        cancellationToken);
                    await OpenSessionAsync(
                        explicitOpening.TotalLocal,
                        currentExchangeRate,
                        cancellationToken,
                        explicitOpening.TotalUsd,
                        explicitOpening.Requested);
                }

                if (ownTransaction != null)
                {
                    await ownTransaction.CommitAsync(cancellationToken);
                }

                return dto;
            }
            catch (DbUpdateException ex) when (idempotency is not null && CashDrawerIdempotencyStore.IsUniqueViolation(ex))
            {
                var replay = await TryRecoverAfterIdempotencyCollisionAsync(ownTransaction, idempotency);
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
                    await ownTransaction.RollbackAsync(CancellationToken.None);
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

        return await ExecuteIdempotentSessionOperationAsync(
            ownsTransaction,
            idempotency,
            ExecuteWithinTransactionAsync,
            cancellationToken);
    }

    /// <summary>
    /// 22A-S3: actividad financiera de la sesión dentro de su ventana [OpenedAt, now). Incluye
    /// ventas completadas, pagos de venta, abonos CxC y movimientos de caja distintos de la
    /// apertura/cierre. Un turno solo con apertura se considera vacío y puede cerrarse a mano.
    /// </summary>
    private async Task<bool> HasSessionActivityAsync(
        CashDrawerSession session,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        DateTime openedAtUtc = session.OpenedAt;

        if (await _context.Sales
            .AsNoTracking()
            .AnyAsync(s => s.Status == SaleStatus.Completed
                && s.Date >= openedAtUtc
                && s.Date < nowUtc, cancellationToken))
        {
            return true;
        }

        if (await _context.SalePayments
            .AsNoTracking()
            .AnyAsync(payment => payment.CreatedAt >= openedAtUtc
                && payment.CreatedAt < nowUtc, cancellationToken))
        {
            return true;
        }

        if (await _context.ReceivablePayments
            .AsNoTracking()
            .AnyAsync(payment => payment.ReceivedAtUtc >= openedAtUtc
                && payment.ReceivedAtUtc < nowUtc, cancellationToken))
        {
            return true;
        }

        return await _context.CashTransactions
            .AsNoTracking()
            .AnyAsync(transaction => transaction.SessionId == session.Id
                && transaction.Source != CashTransactionSource.Opening
                && transaction.Source != CashTransactionSource.Closing
                && transaction.TransactionTime >= openedAtUtc
                && transaction.TransactionTime < nowUtc, cancellationToken);
    }
}
