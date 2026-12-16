using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Core.Common;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Exceptions;
using Sales.Module.Interfaces;
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public class CashDrawerService : ICashDrawerService
{
    private readonly SalesDbContext _context;
    private readonly CashDrawerBalanceService _balances;
    private readonly CashDrawerIdempotencyStore _idempotency;
    // Lote 21 (S6): the active-session payload only carries recent rows; full totals are aggregated
    // in SQL and the paginated history endpoint stays the source for the complete ledger.
    private const int RecentPhysicalTransactionsLimit = 30;
    // 8.211-T3c3b1 (S4/S6): optional profile so local drawer rows snapshot the Single primary
    // currency. Null preserves the historical Bs.S local currency.
    private readonly IMonetaryProfileService? _monetaryProfileService;

    public CashDrawerService(
        SalesDbContext context,
        IMonetaryProfileService? monetaryProfileService = null,
        IdempotencyTtl? idempotencyTtl = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _balances = new CashDrawerBalanceService(_context, monetaryProfileService);
        _idempotency = new CashDrawerIdempotencyStore(_context, idempotencyTtl);
        _monetaryProfileService = monetaryProfileService;
    }

    /// <inheritdoc />
    public async Task<CashDrawerSessionHeaderDto?> GetActiveSessionHeaderAsync(CancellationToken cancellationToken = default)
    {
        return await _context.CashDrawerSessions
            .AsNoTracking()
            .Where(s => s.Status == CashDrawerStatus.Open)
            .Select(s => new CashDrawerSessionHeaderDto
            {
                Id = s.Id,
                OpenedAt = s.OpenedAt,
                Status = s.Status,
                OpeningBalanceLocal = s.OpeningBalanceLocal,
                OpeningBalanceUsd = s.OpeningBalanceUsd,
                OpeningExchangeRate = s.OpeningExchangeRate
            })
            .FirstOrDefaultAsync(cancellationToken);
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
                CurrencyCode = t.CurrencyCode
            })
            .ToListAsync(cancellationToken);

        var (totalIncomeLocal, totalExpenseLocal) = await GetPhysicalSessionTotalsAsync(session.Id, cancellationToken);
        var methodBalances = await _balances.GetPhysicalMethodBalancesAsync(session.Id, cancellationToken);
        var currencySummaries = await GetCurrencySummaryProjectionAsync(session, cancellationToken);
        return MapSession(session) with
        {
            Transactions = transactions,
            TotalPhysicalIncomeLocal = totalIncomeLocal,
            TotalPhysicalExpenseLocal = totalExpenseLocal,
            PhysicalMethodBalances = methodBalances.Count == 0 ? null : methodBalances,
            CurrencySummaries = currencySummaries
        };
    }

    private bool IsSqliteProvider => _context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";

    /// <summary>
    /// Lote 21 (S6): the per-currency summary needs the whole session, so it reads only the columns
    /// the summary builder consumes (no Includes, no Sale join) instead of the full ledger graph.
    /// </summary>
    private async Task<IReadOnlyList<CurrencySessionSummaryDto>> GetCurrencySummaryProjectionAsync(
        CashDrawerSession session,
        CancellationToken cancellationToken)
    {
        var summarySession = new CashDrawerSession
        {
            Id = session.Id,
            OpenedAt = session.OpenedAt,
            Status = session.Status,
            OpeningBalanceLocal = session.OpeningBalanceLocal,
            OpeningBalanceUsd = session.OpeningBalanceUsd
        };

        var physicalTransactions = _context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SessionId == session.Id && t.IsPhysicalCash);

        summarySession.Transactions = IsSqliteProvider
            ? await physicalTransactions
                .Select(t => new CashTransaction
                {
                    IsPhysicalCash = true,
                    Type = t.Type,
                    Source = t.Source,
                    AmountLocal = t.AmountLocal,
                    AmountUsd = t.AmountUsd,
                    ExchangeRate = t.ExchangeRate,
                    CurrencyCode = t.CurrencyCode
                })
                .ToListAsync(cancellationToken)
            : await physicalTransactions
                .GroupBy(t => new { t.Type, t.Source, t.CurrencyCode })
                .Select(g => new CashTransaction
                {
                    IsPhysicalCash = true,
                    Type = g.Key.Type,
                    Source = g.Key.Source,
                    CurrencyCode = g.Key.CurrencyCode,
                    AmountLocal = g.Sum(t => t.AmountLocal),
                    AmountUsd = g.Sum(t => t.AmountUsd != 0m
                        ? t.AmountUsd
                        : (t.ExchangeRate > 0m ? t.AmountLocal / t.ExchangeRate : 0m)),
                    ExchangeRate = 0m
                })
                .ToListAsync(cancellationToken);

        return await _balances.GetCurrencySessionSummariesAsync(summarySession, cancellationToken);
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

                    session = await _context.CashDrawerSessions
                        .FirstOrDefaultAsync(s => s.Id == session.Id && s.Status == CashDrawerStatus.Open, cancellationToken);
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

    private async Task<CashDrawerSessionResponseDto> ExecuteIdempotentSessionOperationAsync(
        bool ownsTransaction,
        CashDrawerSessionIdempotency? idempotency,
        Func<Task<CashDrawerSessionResponseDto>> executeWithinTransaction,
        CancellationToken cancellationToken)
    {
        if (!ownsTransaction)
        {
            return await executeWithinTransaction();
        }

        int attempt = 0;
        var dto = await _context.Database.CreateExecutionStrategy().ExecuteAsync<object?, CashDrawerSessionResponseDto?>(
            state: null,
            operation: async (_, _, _) =>
            {
                if (attempt++ > 0)
                {
                    _context.ChangeTracker.Clear();
                }

                return await executeWithinTransaction();
            },
            verifySucceeded: async (_, _, verifyToken) =>
            {
                bool exists = await _idempotency.ExistsAsync(idempotency, verifyToken);
                return new ExecutionResult<CashDrawerSessionResponseDto?>(exists, default);
            },
            cancellationToken: cancellationToken);

        if (dto is not null)
        {
            return dto;
        }

        _context.ChangeTracker.Clear();
        dto = await _idempotency.TryReadAsync(idempotency!, cancellationToken);
        return dto ?? throw new InvalidOperationException("No se pudo confirmar el resultado de la operación de caja.");
    }

    private async Task<CashDrawerSessionResponseDto?> TryRecoverAfterIdempotencyCollisionAsync(
        IDbContextTransaction? ownTransaction,
        CashDrawerSessionIdempotency idempotency)
    {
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
        return await _idempotency.TryReadAsync(idempotency, CancellationToken.None);
    }

    private static void ValidateIdempotencyFields(string key, string requestPath, byte[] payloadHash, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key, paramName);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestPath, paramName);
        if (payloadHash.Length == 0)
        {
            throw new ArgumentException("El hash del payload idempotente es obligatorio.", paramName);
        }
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

    public Task RolloverSessionAfterClosureAsync(decimal currentExchangeRate, CancellationToken cancellationToken = default)
        => RolloverSessionAfterClosureAsync(
            currentExchangeRate,
            declaredNativeAmountsByMethodId: null,
            cancellationToken: cancellationToken);

    public Task RolloverSessionAfterClosureAsync(
        decimal currentExchangeRate,
        IReadOnlyDictionary<int, decimal>? declaredNativeAmountsByMethodId,
        CancellationToken cancellationToken = default)
        => RolloverSessionAfterClosureCoreAsync(
            currentExchangeRate,
            declaredNativeAmountsByMethodId,
            nextOpeningFundLocal: null,
            nextOpeningFundUsd: null,
            cancellationToken);

    /// <inheritdoc />
    public Task RolloverSessionAfterClosureAsync(
        decimal currentExchangeRate,
        IReadOnlyDictionary<int, decimal>? declaredNativeAmountsByMethodId,
        decimal? nextOpeningFundLocal,
        decimal? nextOpeningFundUsd,
        CancellationToken cancellationToken = default)
        => RolloverSessionAfterClosureCoreAsync(
            currentExchangeRate,
            declaredNativeAmountsByMethodId,
            nextOpeningFundLocal,
            nextOpeningFundUsd,
            cancellationToken);

    private async Task RolloverSessionAfterClosureCoreAsync(
        decimal currentExchangeRate,
        IReadOnlyDictionary<int, decimal>? declaredNativeAmountsByMethodId,
        decimal? nextOpeningFundLocal,
        decimal? nextOpeningFundUsd,
        CancellationToken cancellationToken)
    {
        // Model A (S2): the operator-specified next-shift fund, when provided, must be >= 0.
        if (nextOpeningFundLocal is < 0m)
        {
            throw new ArgumentException("El fondo de apertura del turno siguiente no puede ser negativo.", nameof(nextOpeningFundLocal));
        }

        if (nextOpeningFundUsd is < 0m)
        {
            throw new ArgumentException("El fondo de apertura en USD del turno siguiente no puede ser negativo.", nameof(nextOpeningFundUsd));
        }

        var activeSession = await LoadActiveSessionEntityAsync(cancellationToken);
        if (activeSession == null) return;

        var carryOverMethodBalances = await _balances.GetMethodBalancesAsync(activeSession.Id, cancellationToken);

        decimal carryOverBalance = await GetCurrentBalanceLocalAsync(activeSession.Id, cancellationToken);
        decimal carryOverBalanceUsd = await GetPhysicalBalanceAsync(activeSession.Id, PettyCashCurrency.Usd, cancellationToken);

        string localDrawerCurrency = await ResolveLocalDrawerCurrencyAsync(cancellationToken);
        string localIso = CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;
        var profile = await ResolveMonetaryProfileOrNullAsync(cancellationToken);
        var allowedCurrencies = ResolveAllowedPhysicalCurrencies(profile, localDrawerCurrency);

        // Lote 20: el cierre recién persistido manda el arqueo real por método. Sin cierre
        // (rollover directo o legacy), se conserva el arrastre teórico histórico.
        var closure = await LoadLatestClosureForSessionAsync(activeSession.Id, cancellationToken);
        var declaredAmounts = closure is null
            ? new Dictionary<int, DeclaredSessionAmount>()
            : await ResolveDeclaredSessionAmountsAsync(
                closure,
                allowedCurrencies,
                declaredNativeAmountsByMethodId,
                cancellationToken);

        var openingAmountByMethodId = carryOverMethodBalances
            .ToDictionary(entry => entry.Row.PaymentMethodId, entry => entry.Balance);
        var currencyByMethodId = carryOverMethodBalances
            .ToDictionary(entry => entry.Row.PaymentMethodId, entry => entry.Row.CurrencyCode);

        decimal closingBalanceLocal = carryOverBalance;
        decimal closingBalanceUsd = carryOverBalanceUsd;

        if (declaredAmounts.Count > 0)
        {
            foreach (var (methodId, declared) in declaredAmounts)
            {
                if (openingAmountByMethodId.TryGetValue(methodId, out decimal theoretical))
                {
                    decimal difference = declared.Amount - theoretical;
                    if (difference != 0m)
                    {
                        // El faltante/sobrante se asienta en la sesión que cierra; la caja
                        // siguiente abre solo con lo contado y nunca hereda el descuadre.
                        await PostRolloverSettlementAsync(
                            activeSession.Id,
                            methodId,
                            declared,
                            theoretical,
                            difference,
                            currentExchangeRate,
                            closure!.Id,
                            cancellationToken);
                    }
                }

                openingAmountByMethodId[methodId] = declared.Amount;
                currencyByMethodId[methodId] = declared.CurrencyCode;
            }

            closingBalanceLocal = openingAmountByMethodId
                .Where(entry => string.Equals(currencyByMethodId[entry.Key], localIso, StringComparison.Ordinal))
                .Sum(entry => entry.Value);
            closingBalanceUsd = openingAmountByMethodId
                .Where(entry => string.Equals(currencyByMethodId[entry.Key], PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal))
                .Sum(entry => entry.Value);
        }

        await CloseSessionCoreAsync(
            closingBalanceLocal,
            currentExchangeRate,
            actualClosingBalanceUsd: closingBalanceUsd,
            requireDailyClosure: false,
            expectedSessionId: null,
            idempotency: null,
            nextOpeningFundLocal: null,
            nextOpeningFundUsd: null,
            cancellationToken: cancellationToken);

        // Model A (S2): an explicit fund overrides the declared carry-over opening entirely;
        // the just-closed session keeps its counted balances above, and the next session
        // opens clean with the specified funds (primary physical method per currency).
        if (nextOpeningFundLocal.HasValue || nextOpeningFundUsd.HasValue)
        {
            // Model A correction: a null side keeps the legacy declared-amount carry-over for
            // that currency (per method); only an explicit value replaces it (0 opens at zero).
            var explicitOpening = await BuildExplicitNextOpeningBalancesAsync(
                nextOpeningFundLocal,
                nextOpeningFundUsd,
                openingAmountByMethodId,
                currencyByMethodId,
                cancellationToken);
            await OpenSessionAsync(
                explicitOpening.TotalLocal,
                currentExchangeRate,
                cancellationToken,
                explicitOpening.TotalUsd,
                explicitOpening.Requested);
            return;
        }

        var requestedOpeningBalances = openingAmountByMethodId
            .Select(entry => new OpenSessionMethodBalanceRequest
            {
                PaymentMethodId = entry.Key,
                OpeningAmount = entry.Value
            })
            .ToList();

        // Lote 14A (S5): the new session must open a row for every active cash method of the
        // current regime. Methods that did not exist in the just-closed session start at zero,
        // so the breakdown stays complete when 2+ cash methods share a currency.
        if (carryOverMethodBalances.Count > 0)
        {
            var requestedMethodIds = requestedOpeningBalances
                .Select(request => request.PaymentMethodId)
                .ToHashSet();

            var activeCashMethods = await _context.PaymentMethods
                .AsNoTracking()
                .Where(method => method.IsCash && method.IsActive && !method.IsDeleted)
                .OrderBy(method => method.DisplayOrder)
                .ThenBy(method => method.Id)
                .ToListAsync(cancellationToken);

            foreach (var method in activeCashMethods)
            {
                var currency = CurrencyCodeNormalizer.NormalizeToIso(
                    PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name));
                if (currency is null || !allowedCurrencies.Contains(currency) || !requestedMethodIds.Add(method.Id))
                {
                    continue;
                }

                requestedOpeningBalances.Add(new OpenSessionMethodBalanceRequest
                {
                    PaymentMethodId = method.Id,
                    OpeningAmount = 0m
                });
            }
        }

        await OpenSessionAsync(
            closingBalanceLocal,
            currentExchangeRate,
            cancellationToken,
            closingBalanceUsd,
            requestedOpeningBalances.Count > 0 ? requestedOpeningBalances : null);
    }

    /// <summary>
    /// Model A (S2): per-method opening breakdown for an operator-specified next-shift fund.
    /// An explicit fund goes in full to the primary physical method of its currency
    /// (DisplayOrder, then Id, same ordering as session snapshots) and zeroes the sibling
    /// methods of that currency. A null side falls back to the carried per-method amounts when
    /// supplied (Daily Closure rollover), or to zero when no carry-over map exists (manual close).
    /// </summary>
    private async Task<(IReadOnlyList<OpenSessionMethodBalanceRequest>? Requested, decimal TotalLocal, decimal TotalUsd)>
        BuildExplicitNextOpeningBalancesAsync(
            decimal? nextOpeningFundLocal,
            decimal? nextOpeningFundUsd,
            IReadOnlyDictionary<int, decimal>? carriedAmountsByMethodId,
            IReadOnlyDictionary<int, string>? carriedCurrencyByMethodId,
            CancellationToken cancellationToken)
    {
        string localDrawerCurrency = await ResolveLocalDrawerCurrencyAsync(cancellationToken);
        string localIso = CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;
        bool localIsUsd = string.Equals(localIso, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);
        var profile = await ResolveMonetaryProfileOrNullAsync(cancellationToken);
        var allowedCurrencies = ResolveAllowedPhysicalCurrencies(profile, localDrawerCurrency);

        var activeCashMethods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(method => method.IsCash && method.IsActive && !method.IsDeleted)
            .OrderBy(method => method.DisplayOrder)
            .ThenBy(method => method.Id)
            .ToListAsync(cancellationToken);

        var candidates = new List<(PaymentMethod Method, string CurrencyCode)>();
        foreach (var method in activeCashMethods)
        {
            string? currency = CurrencyCodeNormalizer.NormalizeToIso(
                PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name));
            if (currency is null || !allowedCurrencies.Contains(currency))
            {
                continue;
            }

            candidates.Add((method, currency));
        }

        decimal CarriedAmount(int methodId)
            => carriedAmountsByMethodId is not null
                && carriedAmountsByMethodId.TryGetValue(methodId, out decimal carried)
                    ? carried
                    : 0m;

        decimal CarriedTotal(string currencyCode)
        {
            if (carriedAmountsByMethodId is null || carriedCurrencyByMethodId is null)
            {
                return 0m;
            }

            return carriedAmountsByMethodId
                .Where(entry => carriedCurrencyByMethodId.TryGetValue(entry.Key, out string? currency)
                    && string.Equals(currency, currencyCode, StringComparison.Ordinal))
                .Sum(entry => entry.Value);
        }

        if (candidates.Count == 0)
        {
            decimal fallbackLocal = nextOpeningFundLocal ?? CarriedTotal(localIso);
            decimal fallbackUsd = nextOpeningFundUsd
                ?? (localIsUsd ? 0m : CarriedTotal(PaymentMethodCurrencyResolver.Usd));
            return (null, fallbackLocal, fallbackUsd);
        }

        var primaryLocal = candidates.FirstOrDefault(candidate => candidate.CurrencyCode == localIso);
        var primaryUsd = candidates.FirstOrDefault(candidate =>
            candidate.CurrencyCode == PaymentMethodCurrencyResolver.Usd
            && candidate.Method.Id != primaryLocal.Method?.Id);

        decimal ResolveOpeningAmount((PaymentMethod Method, string CurrencyCode) candidate)
        {
            if (localIsUsd && candidate.CurrencyCode == PaymentMethodCurrencyResolver.Usd)
            {
                if (primaryLocal.Method is not null && candidate.Method.Id == primaryLocal.Method.Id)
                {
                    return nextOpeningFundLocal ?? CarriedAmount(candidate.Method.Id);
                }

                if (primaryUsd.Method is not null && candidate.Method.Id == primaryUsd.Method.Id)
                {
                    return nextOpeningFundUsd ?? CarriedAmount(candidate.Method.Id);
                }

                return CarriedAmount(candidate.Method.Id);
            }

            if (candidate.CurrencyCode == localIso)
            {
                if (nextOpeningFundLocal.HasValue)
                {
                    return candidate.Method.Id == primaryLocal.Method?.Id ? nextOpeningFundLocal.Value : 0m;
                }

                return CarriedAmount(candidate.Method.Id);
            }

            if (candidate.CurrencyCode == PaymentMethodCurrencyResolver.Usd)
            {
                if (nextOpeningFundUsd.HasValue)
                {
                    return candidate.Method.Id == primaryUsd.Method?.Id ? nextOpeningFundUsd.Value : 0m;
                }

                return CarriedAmount(candidate.Method.Id);
            }

            return CarriedAmount(candidate.Method.Id);
        }

        var requested = candidates
            .Select(candidate => new OpenSessionMethodBalanceRequest
            {
                PaymentMethodId = candidate.Method.Id,
                OpeningAmount = ResolveOpeningAmount(candidate)
            })
            .ToList();

        bool hasLocalCandidate = candidates.Any(candidate => candidate.CurrencyCode == localIso);
        bool hasUsdCandidate = !localIsUsd
            && candidates.Any(candidate => candidate.CurrencyCode == PaymentMethodCurrencyResolver.Usd);
        decimal totalLocal = hasLocalCandidate
            ? requested
                .Where((_, index) => candidates[index].CurrencyCode == localIso)
                .Sum(request => request.OpeningAmount)
            : nextOpeningFundLocal ?? CarriedTotal(localIso);
        decimal totalUsd = hasUsdCandidate
            ? requested
                .Where((_, index) => candidates[index].CurrencyCode == PaymentMethodCurrencyResolver.Usd)
                .Sum(request => request.OpeningAmount)
            : nextOpeningFundUsd ?? (localIsUsd ? 0m : CarriedTotal(PaymentMethodCurrencyResolver.Usd));

        return (requested, totalLocal, totalUsd);
    }

    private sealed record DeclaredSessionAmount(decimal Amount, string CurrencyCode);

    private async Task<DailyClosure?> LoadLatestClosureForSessionAsync(int sessionId, CancellationToken cancellationToken)
    {
        return await _context.DailyClosures
            .AsNoTracking()
            .Include(closure => closure.Details)
            .Where(closure => closure.SessionId == sessionId)
            .OrderByDescending(closure => closure.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Lote 20: traduce el arqueo declarado del cierre al monto nativo de cada método físico.
    /// Cuando el llamador entrega el mapa nativo (moneda propia del método) se usa tal cual; el
    /// fallback divide por la tasa anclada del cierre solo para llamadores legacy sin mapa.
    /// </summary>
    private async Task<Dictionary<int, DeclaredSessionAmount>> ResolveDeclaredSessionAmountsAsync(
        DailyClosure closure,
        HashSet<string> allowedCurrencies,
        IReadOnlyDictionary<int, decimal>? declaredNativeAmountsByMethodId,
        CancellationToken cancellationToken)
    {
        var declared = new Dictionary<int, DeclaredSessionAmount>();
        if (closure.Details.Count == 0 || closure.ExchangeRate <= 0m)
        {
            return declared;
        }

        var methodIds = closure.Details
            .Select(detail => detail.PaymentMethodId)
            .Distinct()
            .ToList();

        var cashMethods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(method => method.IsCash && method.IsActive && !method.IsDeleted && methodIds.Contains(method.Id))
            .ToListAsync(cancellationToken);

        var detailByMethodId = closure.Details
            .GroupBy(detail => detail.PaymentMethodId)
            .ToDictionary(group => group.Key, group => group.First());

        foreach (var method in cashMethods)
        {
            string? currency = CurrencyCodeNormalizer.NormalizeToIso(
                PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name));
            if (currency is null || !allowedCurrencies.Contains(currency))
            {
                continue;
            }

            decimal amount = declaredNativeAmountsByMethodId is null
                ? ResolveLegacyDeclaredAmount(closure, detailByMethodId[method.Id], currency)
                : declaredNativeAmountsByMethodId.GetValueOrDefault(method.Id);

            declared[method.Id] = new DeclaredSessionAmount(Math.Max(0m, amount), currency);
        }

        return declared;
    }

    private static decimal ResolveLegacyDeclaredAmount(
        DailyClosure closure,
        ClosureDetail detail,
        string currency)
        => string.Equals(currency, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal)
            ? PricingCalculator.ToUSD(detail.ActualAmountBsS, closure.ExchangeRate, 4)
            : detail.ActualAmountBsS;

    private async Task PostRolloverSettlementAsync(
        int sessionId,
        int paymentMethodId,
        DeclaredSessionAmount declared,
        decimal theoretical,
        decimal difference,
        decimal currentExchangeRate,
        int closureId,
        CancellationToken cancellationToken)
    {
        bool isUsdBucket = string.Equals(declared.CurrencyCode, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);
        decimal amount = Math.Abs(difference);
        decimal amountLocal = isUsdBucket
            ? PricingCalculator.RoundToDigital(amount * currentExchangeRate)
            : amount;
        // Un descuadre que no alcanza un centavo local no se puede asentar como movimiento.
        if (amountLocal <= 0m)
        {
            return;
        }

        decimal amountUsd = isUsdBucket
            ? amount
            : PricingCalculator.ToUSD(amount, currentExchangeRate, 4);

        string kind = difference > 0m ? "sobrante" : "faltante";
        await AddTransactionAsync(
            sessionId,
            difference > 0m ? CashTransactionType.Income : CashTransactionType.Expense,
            CashTransactionSource.ManualAdjustment,
            amountLocal,
            amountUsd,
            currentExchangeRate,
            $"Ajuste por arqueo (cierre #{closureId}, {kind}): sistema {MoneyFormat.N2(theoretical)} -> contado {MoneyFormat.N2(declared.Amount)} {declared.CurrencyCode}",
            paymentMethodId: paymentMethodId,
            cancellationToken: cancellationToken,
            resolvedCurrencyCode: declared.CurrencyCode);
    }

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

                    if (isUsdDrawerBucket)
                    {
                        decimal currentBalanceUsd = await GetPhysicalBalanceAsync(sessionId, PettyCashCurrency.Usd, cancellationToken);
                        if (currentBalanceUsd < amountUsd)
                        {
                            throw new InvalidOperationException("Saldo de efectivo en caja insuficiente para realizar el egreso.");
                        }
                    }
                    else
                    {
                        decimal currentBalanceLocal = await GetPhysicalBalanceAsync(sessionId, PettyCashCurrency.BsS, cancellationToken);
                        if (currentBalanceLocal < amountLocal)
                        {
                            throw new InvalidOperationException("Saldo de efectivo en caja insuficiente para realizar el egreso.");
                        }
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
                    CurrencyCode = currencyCode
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

    public Task<decimal> GetCurrentBalanceLocalAsync(int sessionId, CancellationToken cancellationToken = default)
        => _balances.GetCurrentBalanceLocalAsync(sessionId, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<PhysicalMethodBalanceDto>> GetPhysicalMethodBalancesAsync(
        int sessionId,
        CancellationToken cancellationToken = default)
        => _balances.GetPhysicalMethodBalancesAsync(sessionId, cancellationToken);

    /// <inheritdoc />
    public Task<decimal> GetPhysicalBalanceAsync(int sessionId, PettyCashCurrency currency, CancellationToken cancellationToken = default)
        => _balances.GetPhysicalBalanceAsync(sessionId, currency, cancellationToken);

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
                CurrencyCode = t.CurrencyCode
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<Core.DTOs.PagedResultDto<CashTransactionResponseDto>> GetHistoryPagedAsync(int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _context.CashTransactions
            .AsNoTracking()
            .Where(t => t.IsPhysicalCash);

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
                CurrencyCode = t.CurrencyCode
            })
            .ToListAsync(cancellationToken);

        return new Core.DTOs.PagedResultDto<CashTransactionResponseDto>(items, totalCount, hasMore);
    }

    /// <summary>
    /// 8.211-T3c3b1/T3c3c1 (S4/S6): local drawer rows use the primary currency in Single and the
    /// normalized secondary in Dual (VES displays as Bs.S, other ISO as-is). A missing profile or
    /// a read failure keeps the historical Bs.S local currency. Read per transaction on purpose:
    /// the profile may change between requests and is not cached here.
    /// </summary>
    private async Task<Core.DTOs.MonetaryProfileDto?> ResolveMonetaryProfileOrNullAsync(CancellationToken cancellationToken)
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
            // 8.211-T6-U1: cash routing must not silently fall back to the legacy Bs.S drawer
            // when a configured profile cannot be read. Fail closed before writing a movement.
            throw new InvalidOperationException(
                "No se pudo leer el perfil monetario para enrutar la caja. Verifique la configuración monetaria.",
                ex);
        }
    }

    /// <summary>
    /// 8.211-T3c3b1/T3c3c1 (S4/S6): local drawer rows use the primary currency in Single and the
    /// normalized secondary in Dual (VES displays as Bs.S, other ISO as-is). A missing profile
    /// keeps the historical Bs.S local currency.
    /// </summary>
    private async Task<string> ResolveLocalDrawerCurrencyAsync(CancellationToken cancellationToken)
    {
        var profile = await ResolveMonetaryProfileOrNullAsync(cancellationToken);
        return profile is null
            ? PaymentMethodCurrencyResolver.LocalCurrency
            : CashDrawerBalanceService.ResolveLocalCurrency(profile);
    }

    private async Task<IReadOnlyList<CashDrawerSessionMethodBalance>> BuildSessionMethodBalancesAsync(
        Core.DTOs.MonetaryProfileDto? profile,
        string localDrawerCurrency,
        decimal openingBalanceLocal,
        decimal openingBalanceUsd,
        IReadOnlyList<OpenSessionMethodBalanceRequest>? requested,
        CancellationToken cancellationToken)
    {
        var methods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(method => method.IsCash && method.IsActive && !method.IsDeleted)
            .OrderBy(method => method.DisplayOrder)
            .ThenBy(method => method.Id)
            .ToListAsync(cancellationToken);

        var allowedCurrencies = ResolveAllowedPhysicalCurrencies(profile, localDrawerCurrency);
        var snapshots = new List<(PaymentMethod Method, string CurrencyCode)>();
        foreach (var method in methods)
        {
            var currency = CurrencyCodeNormalizer.NormalizeToIso(
                PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name));
            if (currency is null || !allowedCurrencies.Contains(currency))
            {
                continue;
            }

            snapshots.Add((method, currency));
        }

        if (snapshots.Count == 0)
        {
            return Array.Empty<CashDrawerSessionMethodBalance>();
        }

        var requestedById = new Dictionary<int, decimal>();
        if (requested is not null)
        {
            foreach (var item in requested)
            {
                if (item.OpeningAmount < 0m)
                {
                    throw new ArgumentException("El fondo por método físico no puede ser negativo.", nameof(requested));
                }

                if (!requestedById.TryAdd(item.PaymentMethodId, item.OpeningAmount))
                {
                    throw new ArgumentException("El desglose de apertura contiene un método físico duplicado.", nameof(requested));
                }
            }

            foreach (var methodId in requestedById.Keys)
            {
                if (!snapshots.Any(snapshot => snapshot.Method.Id == methodId))
                {
                    throw new ArgumentException($"El método físico {methodId} no está activo o no pertenece al régimen monetario actual.", nameof(requested));
                }
            }
        }

        string localIso = CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;
        int localMethodCount = snapshots.Count(snapshot => snapshot.CurrencyCode == localIso);
        int usdMethodCount = snapshots.Count(snapshot => snapshot.CurrencyCode == "USD");
        var rows = new List<CashDrawerSessionMethodBalance>(snapshots.Count);

        foreach (var (method, currencyCode) in snapshots)
        {
            decimal openingAmount;
            if (requestedById.TryGetValue(method.Id, out var explicitAmount))
            {
                openingAmount = explicitAmount;
            }
            else if (currencyCode == localIso && localMethodCount == 1)
            {
                openingAmount = openingBalanceLocal;
            }
            else if (currencyCode == "USD"
                && !string.Equals(localIso, "USD", StringComparison.Ordinal)
                && usdMethodCount == 1)
            {
                openingAmount = openingBalanceUsd;
            }
            else if (requested is null)
            {
                // Lote 14A (S5): auto-open without an explicit breakdown cannot attribute a
                // per-currency total across 2+ cash methods; every ambiguous bucket starts at 0
                // instead of rejecting the session with a missing/duplicate key error.
                openingAmount = 0m;
            }
            else if (currencyCode == localIso)
            {
                throw new ArgumentException(
                    "Hay más de un método físico para la moneda local. Envíe el desglose de apertura por método (MethodBalances).",
                    nameof(requested));
            }
            else if (currencyCode == "USD")
            {
                throw new ArgumentException(
                    "Hay más de un método físico USD. Envíe el desglose de apertura por método (MethodBalances).",
                    nameof(requested));
            }
            else
            {
                openingAmount = 0m;
            }

            rows.Add(new CashDrawerSessionMethodBalance
            {
                PaymentMethodId = method.Id,
                PaymentMethodName = method.Name,
                CurrencyCode = currencyCode,
                OpeningAmount = openingAmount
            });
        }

        if (requestedById.Count > 0)
        {
            decimal localSum = rows.Where(row => row.CurrencyCode == localIso).Sum(row => row.OpeningAmount);
            if (localMethodCount > 0 && localSum != openingBalanceLocal)
            {
                throw new ArgumentException("El desglose por método no coincide con OpeningBalanceLocal.", nameof(requested));
            }

            if (!string.Equals(localIso, "USD", StringComparison.Ordinal) && usdMethodCount > 0)
            {
                decimal usdSum = rows.Where(row => row.CurrencyCode == "USD").Sum(row => row.OpeningAmount);
                if (usdSum != openingBalanceUsd)
                {
                    throw new ArgumentException("El desglose por método no coincide con OpeningBalanceUsd.", nameof(requested));
                }
            }
        }

        return rows;
    }

    private static HashSet<string> ResolveAllowedPhysicalCurrencies(
        Core.DTOs.MonetaryProfileDto? profile,
        string localDrawerCurrency)
        => CashDrawerBalanceService.ResolveAllowedCurrencies(profile, localDrawerCurrency);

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

    private static CashDrawerSessionResponseDto MapSession(CashDrawerSession session) => new()
    {
        Id = session.Id,
        OpenedAt = session.OpenedAt,
        OpenedAtLocal = session.OpenedAtLocal,
        ClosedAt = session.ClosedAt,
        ClosedAtLocal = session.ClosedAtLocal,
        Status = session.Status,
        OpeningBalanceLocal = session.OpeningBalanceLocal,
        OpeningBalanceUsd = session.OpeningBalanceUsd,
        OpeningExchangeRate = session.OpeningExchangeRate,
        ClosingBalanceLocal = session.ClosingBalanceLocal,
        ClosingBalanceUsd = session.ClosingBalanceUsd,
        ClosingExchangeRate = session.ClosingExchangeRate,
        Transactions = session.Transactions.Select(MapTransaction).ToList()
    };

    private static CashTransactionResponseDto MapTransaction(CashTransaction transaction) => new()
    {
        Id = transaction.Id,
        SessionId = transaction.SessionId,
        TransactionTime = transaction.TransactionTime,
        TransactionTimeLocal = transaction.TransactionTimeLocal,
        Type = transaction.Type,
        Source = transaction.Source,
        AmountUsd = transaction.AmountUsd,
        ExchangeRate = transaction.ExchangeRate,
        AmountLocal = transaction.AmountLocal,
        Description = transaction.Description,
        ReferenceId = transaction.ReferenceId,
        SaleId = transaction.SaleId,
        InvoiceNumber = transaction.Sale?.InvoiceNumber,
        IsPhysicalCash = transaction.IsPhysicalCash,
        PaymentMethodId = transaction.PaymentMethodId,
        CurrencyCode = transaction.CurrencyCode
    };

}
