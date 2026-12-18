using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;

namespace Sales.Module.Services;

public partial class CashDrawerService : ICashDrawerService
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
    private readonly IShiftOperationalLockGuard _shiftOperationalLockGuard;

    public CashDrawerService(
        SalesDbContext context,
        IMonetaryProfileService? monetaryProfileService = null,
        IdempotencyTtl? idempotencyTtl = null,
        IShiftOperationalLockGuard? shiftOperationalLockGuard = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _balances = new CashDrawerBalanceService(_context, monetaryProfileService);
        _idempotency = new CashDrawerIdempotencyStore(_context, idempotencyTtl);
        _monetaryProfileService = monetaryProfileService;
        _shiftOperationalLockGuard = shiftOperationalLockGuard ?? new ShiftOperationalLockGuard(_context);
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
        IsCashOperationsLocked = session.IsCashOperationsLocked,
        CashLockedAtUtc = session.CashLockedAtUtc,
        CashLockedByUserId = session.CashLockedByUserId,
        IsSalesLocked = session.IsSalesLocked,
        SalesLockedAtUtc = session.SalesLockedAtUtc,
        SalesLockedByUserId = session.SalesLockedByUserId,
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
        CurrencyCode = transaction.CurrencyCode,
        ReferenceNumber = transaction.ReferenceNumber
    };
}
