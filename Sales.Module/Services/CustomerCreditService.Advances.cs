using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class CustomerCreditService
{
    public async Task<RegisterCustomerAdvanceResultDto> RegisterAdvanceAsync(
        RegisterCustomerAdvanceRequest request,
        int actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CustomerId <= 0)
        {
            throw new ArgumentException("Debe seleccionar un cliente válido.", nameof(request));
        }

        if (request.PaymentMethodId <= 0)
        {
            throw new ArgumentException("Debe seleccionar un método de pago válido.", nameof(request));
        }

        decimal amount = Math.Round(request.Amount, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0m)
        {
            throw new ArgumentException("El monto del anticipo debe ser mayor a cero.", nameof(request));
        }

        string? idempotencyKey = NormalizeOptional(request.IdempotencyKey, 100, "La clave de idempotencia excede la longitud máxima (100 caracteres).");
        string? paymentReference = NormalizeOptional(request.PaymentReference, 100, "La referencia de pago excede los 100 caracteres.");
        string? notes = NormalizeOptional(request.Notes, 500, "Las observaciones exceden los 500 caracteres.");

        int attempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    var existingLot = await _context.CustomerCreditLots
                        .AsNoTracking()
                        .Include(l => l.PaymentMethod)
                        .Include(l => l.CreatedByUser)
                        .FirstOrDefaultAsync(l => l.IdempotencyKey == idempotencyKey, cancellationToken);
                    if (existingLot != null)
                    {
                        if (existingLot.CustomerId != request.CustomerId)
                        {
                            throw new InvalidOperationException("La clave de idempotencia ya fue utilizada en otro cliente.");
                        }

                        var replayCtx = await ResolveProfileContextAsync(cancellationToken);
                        var depositMove = await _context.CustomerCreditMovements
                            .AsNoTracking()
                            .Where(m => m.LotId == existingLot.Id && m.MovementType == CustomerCreditMovementType.AdvanceDeposit)
                            .FirstOrDefaultAsync(cancellationToken);
                        var nowUtcReplay = DateTime.UtcNow;
                        return new RegisterCustomerAdvanceResultDto
                        {
                            Lot = MapLotDto(existingLot, replayCtx, nowUtcReplay, nowUtcReplay.AddDays(ExpiringSoonThresholdDays)),
                            BalanceBeforePocket = depositMove?.BalanceBefore ?? 0m,
                            BalanceAfterPocket = depositMove?.BalanceAfter ?? existingLot.OriginalAmount,
                            CashTransactionId = existingLot.CashTransactionId,
                            IsReplay = true
                        };
                    }
                }

                var customer = await _context.Customers
                    .FirstOrDefaultAsync(c => c.Id == request.CustomerId, cancellationToken)
                    ?? throw new KeyNotFoundException($"Cliente con ID {request.CustomerId} no encontrado.");
                EnsureCustomerEligibleOrThrow(customer);

                var method = await _context.PaymentMethods
                    .AsNoTracking()
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(m => m.Id == request.PaymentMethodId, cancellationToken);
                if (method == null || !method.IsActive || method.IsDeleted)
                {
                    throw new ArgumentException($"Método de pago inválido o inactivo (ID {request.PaymentMethodId}).");
                }

                if (method.IsCash)
                {
                    await _shiftOperationalLockGuard.EnsureCashOperationsAllowedAsync(cancellationToken);
                }

                paymentReference = PaymentValidationHelper.NormalizeAndValidateReference(method, paymentReference);

                var ctx = await ResolveProfileContextAsync(cancellationToken);
                string methodRawCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name);
                string pocketCurrency = NormalizeRequestedPocketCurrency(methodRawCurrency, ctx);

                var openSession = await _context.CashDrawerSessions
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Status == CashDrawerStatus.Open, cancellationToken)
                    ?? throw new InvalidOperationException("Debe haber una sesión de caja abierta para registrar un anticipo.");

                if (_context.Database.IsNpgsql())
                {
                    // Orden estricto: cliente (3,customerId) -> sesión (el correlativo usa secuencia PostgreSQL).
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { CreditLockClass, request.CustomerId },
                        cancellationToken);
                }

                await _cashDrawerService.LockOpenSessionForWriteAsync(openSession.Id, cancellationToken);

                // Re-chequeo de idempotencia tras adquirir los locks (carrera concurrente).
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    var lockedLot = await _context.CustomerCreditLots
                        .AsNoTracking()
                        .Include(l => l.PaymentMethod)
                        .Include(l => l.CreatedByUser)
                        .FirstOrDefaultAsync(l => l.IdempotencyKey == idempotencyKey, cancellationToken);
                    if (lockedLot != null)
                    {
                        if (lockedLot.CustomerId != request.CustomerId)
                        {
                            throw new InvalidOperationException("La clave de idempotencia ya fue utilizada en otro cliente.");
                        }

                        var replayDepositMove = await _context.CustomerCreditMovements
                            .AsNoTracking()
                            .Where(m => m.LotId == lockedLot.Id && m.MovementType == CustomerCreditMovementType.AdvanceDeposit)
                            .FirstOrDefaultAsync(cancellationToken);
                        if (transaction != null)
                        {
                            await transaction.CommitAsync(cancellationToken);
                        }

                        var nowUtcReplay = DateTime.UtcNow;
                        return new RegisterCustomerAdvanceResultDto
                        {
                            Lot = MapLotDto(lockedLot, ctx, nowUtcReplay, nowUtcReplay.AddDays(ExpiringSoonThresholdDays)),
                            BalanceBeforePocket = replayDepositMove?.BalanceBefore ?? 0m,
                            BalanceAfterPocket = replayDepositMove?.BalanceAfter ?? lockedLot.OriginalAmount,
                            CashTransactionId = lockedLot.CashTransactionId,
                            IsReplay = true
                        };
                    }
                }

                decimal rate = await ResolveEffectiveRateForAdvanceAsync(ctx, cancellationToken);
                var nowUtc = DateTime.UtcNow;
                var activeLots = await LockActivePocketLotsAsync(request.CustomerId, pocketCurrency, nowUtc, cancellationToken);
                decimal balanceBefore = Math.Round(activeLots.Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero);
                decimal balanceAfter = Math.Round(balanceBefore + amount, 2, MidpointRounding.AwayFromZero);

                int expirationDays = await GetAdvanceExpirationDaysAsync(cancellationToken);
                DateTime? expiresAtUtc = await ComputeExpirationUtcAsync(nowUtc, expirationDays, cancellationToken);

                string receiptNumber = await GenerateNextReceiptNumberAsync(cancellationToken);

                bool isUsdPocket = string.Equals(pocketCurrency, UsdPocketCode, StringComparison.OrdinalIgnoreCase);
                decimal txAmountUsd = isUsdPocket
                    ? amount
                    : (rate > 0m ? Math.Round(amount / rate, 4, MidpointRounding.AwayFromZero) : amount);
                decimal txAmountLocal = isUsdPocket
                    ? PricingCalculator.ToBsS(amount, rate)
                    : amount;

                string drawerCurrencyCode = isUsdPocket
                    ? PaymentMethodCurrencyResolver.Usd
                    : (string.Equals(pocketCurrency, LocalPocketCode, StringComparison.OrdinalIgnoreCase)
                        ? PaymentMethodCurrencyResolver.LocalCurrency
                        : pocketCurrency);

                var cashTx = new CashTransaction
                {
                    SessionId = openSession.Id,
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.CustomerAdvance,
                    AmountUsd = txAmountUsd,
                    ExchangeRate = rate,
                    AmountLocal = txAmountLocal,
                    IsPhysicalCash = method.IsCash,
                    Description = $"Anticipo {receiptNumber} - {customer.Name}",
                    TransactionTime = nowUtc,
                    PaymentMethodId = method.Id,
                    CurrencyCode = drawerCurrencyCode,
                    ReferenceNumber = paymentReference
                };
                _context.CashTransactions.Add(cashTx);

                var lot = new CustomerCreditLot
                {
                    ReceiptNumber = receiptNumber,
                    CustomerId = customer.Id,
                    Currency = pocketCurrency,
                    OriginType = CustomerCreditOriginType.CashAdvance,
                    PaymentMethodId = method.Id,
                    PaymentReference = paymentReference,
                    ExchangeRateAtCreation = rate,
                    OriginalAmount = amount,
                    RemainingAmount = amount,
                    Status = CustomerCreditLotStatus.Active,
                    CreatedAtUtc = nowUtc,
                    ExpiresAtUtc = expiresAtUtc,
                    CreatedByUserId = actorUserId,
                    CashShiftId = openSession.Id,
                    CashTransaction = cashTx,
                    Notes = notes,
                    IdempotencyKey = idempotencyKey
                };
                _context.CustomerCreditLots.Add(lot);

                var movement = new CustomerCreditMovement
                {
                    CustomerId = customer.Id,
                    Lot = lot,
                    Currency = pocketCurrency,
                    MovementType = CustomerCreditMovementType.AdvanceDeposit,
                    AmountSigned = amount,
                    BalanceBefore = balanceBefore,
                    BalanceAfter = balanceAfter,
                    ExchangeRateApplied = rate,
                    CashShiftId = openSession.Id,
                    CashTransaction = cashTx,
                    UserId = actorUserId,
                    Reason = notes,
                    CreatedAtUtc = nowUtc
                };
                _context.CustomerCreditMovements.Add(movement);

                await _context.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                string createdByName = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Id == actorUserId)
                    .Select(u => u.Name)
                    .FirstOrDefaultAsync(cancellationToken) ?? $"Usuario #{actorUserId}";

                var lotDto = MapLotDto(lot, ctx, nowUtc, nowUtc.AddDays(ExpiringSoonThresholdDays));
                lotDto.PaymentMethodName = method.Name;
                lotDto.CreatedByUserName = createdByName;

                if (_context.Database.IsRelational())
                {
                    _context.ChangeTracker.Clear();
                }

                _logger?.LogInformation(
                    "[CustomerCreditService] Anticipo {Receipt} registrado para cliente #{CustomerId}: {Amount} {Currency} (tasa {Rate}, caja #{ShiftId}).",
                    receiptNumber, customer.Id, amount, pocketCurrency, rate, openSession.Id);

                return new RegisterCustomerAdvanceResultDto
                {
                    Lot = lotDto,
                    BalanceBeforePocket = balanceBefore,
                    BalanceAfterPocket = balanceAfter,
                    CashTransactionId = cashTx.Id,
                    IsReplay = false
                };
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                throw;
            }
        });
    }

    public async Task<VoidCustomerAdvanceResultDto> VoidAdvanceAsync(
        int lotId,
        VoidCustomerAdvanceRequest request,
        int actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string reason = NormalizeRequired(request.Reason, 500, "El motivo de anulación es obligatorio (mínimo 5 caracteres).", minLength: 5);
        string? idempotencyKey = NormalizeOptional(request.IdempotencyKey, 100, "La clave de idempotencia excede los 100 caracteres.");

        int attempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                var lotMetadata = await _context.CustomerCreditLots
                    .AsNoTracking()
                    .Where(l => l.Id == lotId)
                    .Select(l => new { l.Id, l.CustomerId, l.Currency })
                    .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new KeyNotFoundException($"Anticipo con ID {lotId} no encontrado.");

                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    var replayMovement = await _context.CustomerCreditMovements
                        .AsNoTracking()
                        .FirstOrDefaultAsync(m => m.IdempotencyKey == idempotencyKey, cancellationToken);
                    if (replayMovement != null && replayMovement.LotId == lotId)
                    {
                        var replayCtx = await ResolveProfileContextAsync(cancellationToken);
                        var replayLot = await _context.CustomerCreditLots
                            .AsNoTracking()
                            .Include(l => l.PaymentMethod)
                            .Include(l => l.CreatedByUser)
                            .Include(l => l.VoidedByUser)
                            .FirstAsync(l => l.Id == lotId, cancellationToken);
                        var nowReplay = DateTime.UtcNow;
                        return new VoidCustomerAdvanceResultDto
                        {
                            Lot = MapLotDto(replayLot, replayCtx, nowReplay, nowReplay.AddDays(ExpiringSoonThresholdDays)),
                            BalanceAfterPocket = replayMovement.BalanceAfter,
                            RevertedInOriginalShift = replayLot.CashShiftId == replayLot.VoidCashShiftId,
                            CashTransactionId = replayLot.VoidCashTransactionId,
                            IsReplay = true
                        };
                    }
                }

                var openSession = await _context.CashDrawerSessions
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Status == CashDrawerStatus.Open, cancellationToken)
                    ?? throw new InvalidOperationException("Debe haber una sesión de caja abierta para anular el anticipo.");

                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { CreditLockClass, lotMetadata.CustomerId },
                        cancellationToken);
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT 1 FROM \"CustomerCreditLots\" WHERE \"Id\" = {0} FOR UPDATE",
                        new object[] { lotId },
                        cancellationToken);
                }

                await _cashDrawerService.LockOpenSessionForWriteAsync(openSession.Id, cancellationToken);

                // Re-chequeo de idempotencia tras adquirir los locks (carrera concurrente).
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    var lockedVoidMovement = await _context.CustomerCreditMovements
                        .AsNoTracking()
                        .FirstOrDefaultAsync(m => m.IdempotencyKey == idempotencyKey, cancellationToken);
                    if (lockedVoidMovement != null && lockedVoidMovement.LotId == lotId)
                    {
                        var replayCtx = await ResolveProfileContextAsync(cancellationToken);
                        var replayLot = await _context.CustomerCreditLots
                            .AsNoTracking()
                            .Include(l => l.PaymentMethod)
                            .Include(l => l.CreatedByUser)
                            .Include(l => l.VoidedByUser)
                            .FirstAsync(l => l.Id == lotId, cancellationToken);
                        if (transaction != null)
                        {
                            await transaction.CommitAsync(cancellationToken);
                        }

                        var nowReplay = DateTime.UtcNow;
                        return new VoidCustomerAdvanceResultDto
                        {
                            Lot = MapLotDto(replayLot, replayCtx, nowReplay, nowReplay.AddDays(ExpiringSoonThresholdDays)),
                            BalanceAfterPocket = lockedVoidMovement.BalanceAfter,
                            RevertedInOriginalShift = replayLot.CashShiftId == replayLot.VoidCashShiftId,
                            CashTransactionId = replayLot.VoidCashTransactionId,
                            IsReplay = true
                        };
                    }
                }

                var nowUtc = DateTime.UtcNow;
                var lot = await _context.CustomerCreditLots
                    .Include(l => l.PaymentMethod)
                    .Include(l => l.CreatedByUser)
                    .FirstAsync(l => l.Id == lotId, cancellationToken);

                if (lot.Status == CustomerCreditLotStatus.Voided)
                {
                    throw new InvalidOperationException($"El anticipo {lot.ReceiptNumber} ya fue anulado previamente.");
                }

                if (lot.Status != CustomerCreditLotStatus.Active || lot.RemainingAmount != lot.OriginalAmount)
                {
                    throw new InvalidOperationException($"No se puede anular el anticipo {lot.ReceiptNumber} porque ya presenta consumos o retiros (disponible: {lot.RemainingAmount:N2} de {lot.OriginalAmount:N2}).");
                }

                if (lot.ExpiresAtUtc.HasValue && lot.ExpiresAtUtc.Value < nowUtc)
                {
                    throw new InvalidOperationException($"El anticipo {lot.ReceiptNumber} ya se encuentra vencido.");
                }

                if (lot.PaymentMethod?.IsCash == true)
                {
                    await _shiftOperationalLockGuard.EnsureCashOperationsAllowedAsync(cancellationToken);
                }

                // Non-retroactive: a void reverses an existing lot; it must not fail because the
                // method was later toggled to RequiresReference=true. Preserve the stored optional
                // reference normalized (trim; null when blank) without requiring a new one.
                string? normalizedVoidReference = PaymentReferenceRules.Normalize(lot.PaymentReference);

                var ctx = await ResolveProfileContextAsync(cancellationToken);
                var activeLots = await LockActivePocketLotsAsync(lot.CustomerId, lot.Currency, nowUtc, cancellationToken);
                decimal balanceBefore = Math.Round(activeLots.Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero);
                decimal voidAmount = lot.OriginalAmount;
                decimal balanceAfter = Math.Max(0m, Math.Round(balanceBefore - voidAmount, 2, MidpointRounding.AwayFromZero));

                bool revertedInOriginalShift = lot.CashShiftId == openSession.Id;
                bool isUsd = string.Equals(lot.Currency, UsdPocketCode, StringComparison.OrdinalIgnoreCase);
                decimal rate = lot.ExchangeRateAtCreation > 0m ? lot.ExchangeRateAtCreation : 1m;
                decimal txUsd = isUsd ? voidAmount : Math.Round(voidAmount / rate, 4, MidpointRounding.AwayFromZero);
                decimal txLocal = isUsd ? PricingCalculator.ToBsS(voidAmount, rate) : voidAmount;

                bool isCash = lot.PaymentMethod?.IsCash ?? false;
                if (isCash)
                {
                    var pettyCurrency = isUsd && ctx.IsDual
                        ? PettyCashCurrency.Usd
                        : PettyCashCurrency.BsS;
                    // S2 (#9): validate the chosen physical method's own balance. The currency
                    // aggregate is only the legacy fallback for sessions without per-method rows.
                    int? cashMethodId = lot.PaymentMethodId;
                    var methodBalances = cashMethodId.HasValue
                        ? await _cashDrawerService.GetPhysicalMethodBalancesAsync(openSession.Id, cancellationToken)
                        : Array.Empty<PhysicalMethodBalanceDto>();
                    decimal physicalBalance;
                    if (cashMethodId.HasValue && methodBalances is { Count: > 0 })
                    {
                        physicalBalance = methodBalances
                            .FirstOrDefault(balance => balance.PaymentMethodId == cashMethodId.Value)?.CurrentBalance ?? 0m;
                    }
                    else
                    {
                        physicalBalance = await _cashDrawerService.GetPhysicalBalanceAsync(openSession.Id, pettyCurrency, cancellationToken);
                    }

                    if (physicalBalance < voidAmount)
                    {
                        throw new InvalidOperationException(
                            $"Efectivo físico insuficiente en caja ({ResolveDisplayCurrencySymbol(lot.Currency, ctx)}) para anular el anticipo {lot.ReceiptNumber}.");
                    }
                }
                string drawerCurrencyCode = isUsd
                    ? PaymentMethodCurrencyResolver.Usd
                    : (string.Equals(lot.Currency, LocalPocketCode, StringComparison.OrdinalIgnoreCase)
                        ? PaymentMethodCurrencyResolver.LocalCurrency
                        : lot.Currency);

                string txDescription = revertedInOriginalShift
                    ? $"Reverso por anulación de anticipo {lot.ReceiptNumber}"
                    : $"Egreso por Corrección de Anticipo Anulado ({lot.ReceiptNumber})";

                var voidCashTx = new CashTransaction
                {
                    SessionId = openSession.Id,
                    Type = CashTransactionType.Expense,
                    Source = CashTransactionSource.CustomerAdvanceVoid,
                    AmountUsd = txUsd,
                    ExchangeRate = rate,
                    AmountLocal = txLocal,
                    IsPhysicalCash = isCash,
                    Description = txDescription,
                    TransactionTime = nowUtc,
                    PaymentMethodId = lot.PaymentMethodId,
                    CurrencyCode = drawerCurrencyCode,
                    ReferenceNumber = normalizedVoidReference
                };
                _context.CashTransactions.Add(voidCashTx);

                lot.Status = CustomerCreditLotStatus.Voided;
                lot.RemainingAmount = 0m;
                lot.VoidedAtUtc = nowUtc;
                lot.VoidedByUserId = actorUserId;
                lot.VoidReason = reason;
                lot.VoidCashShiftId = openSession.Id;
                lot.VoidCashTransaction = voidCashTx;

                _context.CustomerCreditMovements.Add(new CustomerCreditMovement
                {
                    CustomerId = lot.CustomerId,
                    LotId = lot.Id,
                    Currency = lot.Currency,
                    MovementType = CustomerCreditMovementType.AdvanceVoid,
                    AmountSigned = -voidAmount,
                    BalanceBefore = balanceBefore,
                    BalanceAfter = balanceAfter,
                    ExchangeRateApplied = rate,
                    CashShiftId = openSession.Id,
                    CashTransaction = voidCashTx,
                    UserId = actorUserId,
                    Reason = reason,
                    IdempotencyKey = idempotencyKey,
                    CreatedAtUtc = nowUtc
                });

                await _context.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                string voidedByName = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Id == actorUserId)
                    .Select(u => u.Name)
                    .FirstOrDefaultAsync(cancellationToken) ?? $"Usuario #{actorUserId}";

                var voidedLotDto = MapLotDto(lot, ctx, nowUtc, nowUtc.AddDays(ExpiringSoonThresholdDays));
                voidedLotDto.VoidedByUserName = voidedByName;

                if (_context.Database.IsRelational())
                {
                    _context.ChangeTracker.Clear();
                }

                return new VoidCustomerAdvanceResultDto
                {
                    Lot = voidedLotDto,
                    BalanceAfterPocket = balanceAfter,
                    RevertedInOriginalShift = revertedInOriginalShift,
                    CashTransactionId = voidCashTx.Id,
                    IsReplay = false
                };
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                throw;
            }
        });
    }

    public async Task<RefundCustomerAdvanceResultDto> RefundAdvanceCashAsync(
        int customerId,
        RefundCustomerAdvanceRequest request,
        int actorUserId,
        int authorizedByAdminId,
        CancellationToken cancellationToken = default,
        byte[]? idempotencyPayloadHash = null,
        string? requestPath = null,
        Func<CancellationToken, Task<ConsumeAuthorizationResult>>? consumeAuthorization = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Cash refund of advance balances is always a physical cash payout.
        await _shiftOperationalLockGuard.EnsureCashOperationsAllowedAsync(cancellationToken);

        decimal amount = Math.Round(request.Amount, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0m)
        {
            throw new ArgumentException("El monto a retirar debe ser mayor a cero.", nameof(request));
        }

        string reason = NormalizeRequired(request.Reason, 500, "El motivo del retiro es obligatorio (mínimo 5 caracteres).", minLength: 5);
        string? idempotencyKey = NormalizeOptional(request.IdempotencyKey, 100, "La clave de idempotencia excede los 100 caracteres.");
        string? requestReference = NormalizeOptional(request.ReferenceNumber, 100, "La referencia del retiro excede los 100 caracteres.");

        int attempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                var ctx = await ResolveProfileContextAsync(cancellationToken);
                string pocketCurrency = NormalizeRequestedPocketCurrency(request.Currency, ctx);

                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    var replayMovement = await _context.CustomerCreditMovements
                        .AsNoTracking()
                        .Include(m => m.AuthorizedByAdmin)
                        .FirstOrDefaultAsync(m => m.IdempotencyKey == idempotencyKey, cancellationToken);
                    if (replayMovement != null && replayMovement.MovementType == CustomerCreditMovementType.AdminCashRefund)
                    {
                        var siblings = await _context.CustomerCreditMovements
                            .AsNoTracking()
                            .Where(m => m.CashTransactionId == replayMovement.CashTransactionId
                                        && m.MovementType == CustomerCreditMovementType.AdminCashRefund)
                            .OrderBy(m => m.Id)
                            .ToListAsync(cancellationToken);

                        decimal totalRefunded = Math.Abs(siblings.Sum(s => s.AmountSigned));
                        return new RefundCustomerAdvanceResultDto
                        {
                            CustomerId = replayMovement.CustomerId,
                            Currency = replayMovement.Currency,
                            CurrencyDisplay = ResolveDisplayCurrencySymbol(replayMovement.Currency, ctx),
                            RefundedAmount = totalRefunded,
                            BalanceBeforePocket = siblings.First().BalanceBefore,
                            BalanceAfterPocket = siblings.Last().BalanceAfter,
                            CashTransactionId = replayMovement.CashTransactionId ?? 0,
                            CashShiftId = replayMovement.CashShiftId ?? 0,
                            AuthorizedByAdminId = replayMovement.AuthorizedByAdminId ?? authorizedByAdminId,
                            AuthorizedByAdminName = replayMovement.AuthorizedByAdmin?.Name ?? $"Admin #{authorizedByAdminId}",
                            AffectedLotIds = siblings.Select(s => s.LotId).ToList(),
                            IsReplay = true
                        };
                    }
                }

                var customer = await _context.Customers
                    .FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken)
                    ?? throw new KeyNotFoundException($"Cliente con ID {customerId} no encontrado.");
                EnsureCustomerEligibleOrThrow(customer);

                var openSession = await _context.CashDrawerSessions
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Status == CashDrawerStatus.Open, cancellationToken)
                    ?? throw new InvalidOperationException("Debe haber una sesión de caja abierta para realizar el retiro de efectivo.");

                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { CreditLockClass, customerId },
                        cancellationToken);
                }

                await _cashDrawerService.LockOpenSessionForWriteAsync(openSession.Id, cancellationToken);

                // Re-chequeo de idempotencia tras adquirir los locks (carrera concurrente).
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    var lockedRefundMovement = await _context.CustomerCreditMovements
                        .AsNoTracking()
                        .Include(m => m.AuthorizedByAdmin)
                        .FirstOrDefaultAsync(m => m.IdempotencyKey == idempotencyKey, cancellationToken);
                    if (lockedRefundMovement != null && lockedRefundMovement.MovementType == CustomerCreditMovementType.AdminCashRefund)
                    {
                        var siblings = await _context.CustomerCreditMovements
                            .AsNoTracking()
                            .Where(m => m.CashTransactionId == lockedRefundMovement.CashTransactionId
                                        && m.MovementType == CustomerCreditMovementType.AdminCashRefund)
                            .OrderBy(m => m.Id)
                            .ToListAsync(cancellationToken);

                        if (transaction != null)
                        {
                            await transaction.CommitAsync(cancellationToken);
                        }

                        decimal totalRefunded = Math.Abs(siblings.Sum(s => s.AmountSigned));
                        return new RefundCustomerAdvanceResultDto
                        {
                            CustomerId = lockedRefundMovement.CustomerId,
                            Currency = lockedRefundMovement.Currency,
                            CurrencyDisplay = ResolveDisplayCurrencySymbol(lockedRefundMovement.Currency, ctx),
                            RefundedAmount = totalRefunded,
                            BalanceBeforePocket = siblings.First().BalanceBefore,
                            BalanceAfterPocket = siblings.Last().BalanceAfter,
                            CashTransactionId = lockedRefundMovement.CashTransactionId ?? 0,
                            CashShiftId = lockedRefundMovement.CashShiftId ?? 0,
                            AuthorizedByAdminId = lockedRefundMovement.AuthorizedByAdminId ?? authorizedByAdminId,
                            AuthorizedByAdminName = lockedRefundMovement.AuthorizedByAdmin?.Name ?? $"Admin #{authorizedByAdminId}",
                            AffectedLotIds = siblings.Select(s => s.LotId).ToList(),
                            IsReplay = true
                        };
                    }
                }

                // Lote 11 (S1): el replay ya se descarto bajo los locks; el token se reclama ahora
                // dentro de la misma transaccion que debita el bolsillo y escribe la gaveta.
                if (consumeAuthorization is not null)
                {
                    var consumed = await consumeAuthorization(cancellationToken);
                    if (consumed.Outcome != ConsumeAuthorizationOutcome.Consumed)
                    {
                        throw new AuthorizationConsumeFailedException(consumed.Outcome, consumed.Message);
                    }

                    if (consumed.AuthorizedByUserId.HasValue)
                    {
                        authorizedByAdminId = consumed.AuthorizedByUserId.Value;
                    }
                }

                var nowUtc = DateTime.UtcNow;
                var activeLots = await LockActivePocketLotsAsync(customerId, pocketCurrency, nowUtc, cancellationToken);
                decimal balanceBefore = Math.Round(activeLots.Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero);
                if (amount > balanceBefore)
                {
                    throw new InvalidOperationException(
                        $"Saldo a favor insuficiente en bolsillo {ResolveDisplayCurrencySymbol(pocketCurrency, ctx)}. Disponible: {balanceBefore:N2}, solicitado: {amount:N2}.");
                }

                bool isUsd = string.Equals(pocketCurrency, UsdPocketCode, StringComparison.OrdinalIgnoreCase);
                var pettyCurrency = isUsd ? PettyCashCurrency.Usd : PettyCashCurrency.BsS;
                int cashMethodId = await ResolvePhysicalCashMethodIdAsync(
                    request.DispensedCashPaymentMethodId,
                    pocketCurrency,
                    cancellationToken);

                // El método físico que egresa efectivo también puede exigir referencia; se
                // normaliza y valida contra RequiresReference y se persiste recortada en la gaveta.
                var dispensedMethod = await _context.PaymentMethods
                    .AsNoTracking()
                    .FirstOrDefaultAsync(m => m.Id == cashMethodId, cancellationToken);

                if (dispensedMethod is not null && !dispensedMethod.AllowForRefund)
                {
                    throw new ArgumentException(
                        $"El método de pago '{dispensedMethod.Name}' no está habilitado para devoluciones o reembolsos.");
                }

                string? normalizedRefundReference = PaymentValidationHelper.NormalizeAndValidateReference(
                    dispensedMethod,
                    requestReference);

                // S2 (#9): validate the chosen physical method's own balance. The currency
                // aggregate is only the legacy fallback for sessions without per-method rows.
                var methodBalances = await _cashDrawerService.GetPhysicalMethodBalancesAsync(openSession.Id, cancellationToken);
                if (methodBalances is { Count: > 0 })
                {
                    decimal methodBalance = methodBalances
                        .FirstOrDefault(balance => balance.PaymentMethodId == cashMethodId)?.CurrentBalance ?? 0m;
                    if (methodBalance < amount)
                    {
                        throw new InvalidOperationException(
                            $"Efectivo físico insuficiente en caja ({ResolveDisplayCurrencySymbol(pocketCurrency, ctx)}) para realizar la devolución del anticipo.");
                    }
                }
                else
                {
                    decimal physicalBalance = await _cashDrawerService.GetPhysicalBalanceAsync(openSession.Id, pettyCurrency, cancellationToken);
                    if (physicalBalance < amount)
                    {
                        throw new InvalidOperationException(
                            $"Efectivo físico insuficiente en caja ({ResolveDisplayCurrencySymbol(pocketCurrency, ctx)}) para realizar la devolución del anticipo.");
                    }
                }

                decimal rate = await ResolveEffectiveRateForAdvanceAsync(ctx, cancellationToken);
                decimal txUsd = isUsd ? amount : Math.Round(amount / rate, 4, MidpointRounding.AwayFromZero);
                decimal txLocal = isUsd ? PricingCalculator.ToBsS(amount, rate) : amount;
                string drawerCurrencyCode = isUsd
                    ? PaymentMethodCurrencyResolver.Usd
                    : (string.Equals(pocketCurrency, LocalPocketCode, StringComparison.OrdinalIgnoreCase)
                        ? PaymentMethodCurrencyResolver.LocalCurrency
                        : pocketCurrency);

                var cashTx = new CashTransaction
                {
                    SessionId = openSession.Id,
                    Type = CashTransactionType.Expense,
                    Source = CashTransactionSource.CustomerAdvanceRefund,
                    AmountUsd = txUsd,
                    ExchangeRate = rate,
                    AmountLocal = txLocal,
                    IsPhysicalCash = true,
                    Description = $"Devolución de Anticipo ({ResolveDisplayCurrencySymbol(pocketCurrency, ctx)}) - {customer.Name}",
                    TransactionTime = nowUtc,
                    PaymentMethodId = cashMethodId,
                    CurrencyCode = drawerCurrencyCode,
                    ReferenceNumber = normalizedRefundReference
                };
                _context.CashTransactions.Add(cashTx);

                var debitResult = ApplyFefoDebitOnLockedLots(
                    customerId,
                    pocketCurrency,
                    activeLots,
                    amount,
                    CustomerCreditMovementType.AdminCashRefund,
                    rate,
                    actorUserId,
                    nowUtc,
                    cashShiftId: openSession.Id,
                    cashTransaction: cashTx,
                    authorizedByAdminId: authorizedByAdminId,
                    reason: reason,
                    primaryMovementIdempotencyKey: idempotencyKey);

                foreach (var affectedLot in activeLots.Where(l => debitResult.AffectedLotIds.Contains(l.Id) && l.RemainingAmount == 0m))
                {
                    affectedLot.Status = CustomerCreditLotStatus.Refunded;
                }

                await _context.SaveChangesAsync(cancellationToken);

                var adminName = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Id == authorizedByAdminId)
                    .Select(u => u.Name)
                    .FirstOrDefaultAsync(cancellationToken) ?? $"Admin #{authorizedByAdminId}";

                var result = new RefundCustomerAdvanceResultDto
                {
                    CustomerId = customerId,
                    Currency = pocketCurrency,
                    CurrencyDisplay = ResolveDisplayCurrencySymbol(pocketCurrency, ctx),
                    RefundedAmount = amount,
                    BalanceBeforePocket = debitResult.BalanceBefore,
                    BalanceAfterPocket = debitResult.BalanceAfter,
                    CashTransactionId = cashTx.Id,
                    CashShiftId = openSession.Id,
                    AuthorizedByAdminId = authorizedByAdminId,
                    AuthorizedByAdminName = adminName,
                    AffectedLotIds = debitResult.AffectedLotIds.ToList(),
                    IsReplay = false
                };

                // Lote 11 (S1): la idempotencia de la devolución se guarda en la misma transacción
                // que el débito del bolsillo y el egreso de caja.
                _context.AddIdempotentRequestRecord(
                    idempotencyKey,
                    idempotencyPayloadHash,
                    requestPath ?? $"/api/customer-credit/customers/{customerId}/refund",
                    System.Text.Json.JsonSerializer.Serialize(result),
                    actorUserId);
                await _context.SaveChangesAsync(cancellationToken);

                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                if (_context.Database.IsRelational())
                {
                    _context.ChangeTracker.Clear();
                }

                return result;
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                throw;
            }
        });
    }

    private async Task<decimal> ResolveEffectiveRateForAdvanceAsync(PocketProfileContext ctx, CancellationToken cancellationToken)
    {
        if (!ctx.IsDual)
        {
            return 1m;
        }

        if (!string.Equals(ctx.LocalCurrencyCode, LocalPocketCode, StringComparison.OrdinalIgnoreCase)
            && _currencyRateService != null)
        {
            var quote = await _currencyRateService.GetRateAsync(ctx.PrimaryCurrencyCode, ctx.LocalCurrencyCode, null, cancellationToken);
            if (quote.Rate <= 0m)
            {
                throw new InvalidOperationException($"No existe una tasa válida para {ctx.PrimaryCurrencyCode}/{ctx.LocalCurrencyCode}.");
            }
            return PricingCalculator.RoundExchangeRate(quote.Rate, PricingCalculator.RateSnapshotDecimals);
        }

        decimal bcvRate = await _inventoryService.GetTodayExchangeRateAsync(cancellationToken);
        if (bcvRate <= 0m)
        {
            throw new InvalidOperationException("No existe una tasa de cambio BCV registrada para hoy.");
        }

        return PricingCalculator.RoundExchangeRateCeiling(bcvRate);
    }

    private async Task<int> ResolvePhysicalCashMethodIdAsync(
        int? requestedMethodId,
        string pocketCurrency,
        CancellationToken cancellationToken)
    {
        var activeCashMethods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(m => m.IsActive && !m.IsDeleted && m.IsCash)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);

        string expected = string.Equals(pocketCurrency, UsdPocketCode, StringComparison.OrdinalIgnoreCase)
            ? PaymentMethodCurrencyResolver.Usd
            : (string.Equals(pocketCurrency, LocalPocketCode, StringComparison.OrdinalIgnoreCase)
                ? PaymentMethodCurrencyResolver.LocalCurrency
                : pocketCurrency);

        if (requestedMethodId.HasValue)
        {
            var explicitMethod = activeCashMethods.FirstOrDefault(m => m.Id == requestedMethodId.Value);
            if (explicitMethod == null)
            {
                throw new ArgumentException($"El método de efectivo seleccionado (ID {requestedMethodId.Value}) no es válido o no es efectivo físico.");
            }
            string explicitCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(explicitMethod.Currency, explicitMethod.Name);
            if (!MonetaryRateResolver.IsSameCurrency(explicitCurrency, expected))
            {
                throw new ArgumentException($"El método de efectivo '{explicitMethod.Name}' no coincide con la moneda del bolsillo ({pocketCurrency}).");
            }
            return explicitMethod.Id;
        }

        var match = activeCashMethods.FirstOrDefault(m =>
            MonetaryRateResolver.IsSameCurrency(
                PaymentMethodCurrencyResolver.ResolveStoredOrName(m.Currency, m.Name),
                expected));

        if (match == null)
        {
            throw new InvalidOperationException($"No existe un método de pago de efectivo físico configurado para la moneda {pocketCurrency}.");
        }

        return match.Id;
    }

    private async Task<DateTime?> ComputeExpirationUtcAsync(DateTime nowUtc, int expirationDays, CancellationToken cancellationToken)
    {
        if (expirationDays <= 0)
        {
            return null;
        }

        TimeZoneInfo tz = TimeZoneHelper.GetVenezuelaTimeZone();
        if (_timeZoneProvider != null)
        {
            var tzId = await _timeZoneProvider.GetTimeZoneIdAsync(cancellationToken);
            tz = TimeZoneHelper.GetTimeZone(tzId);
        }

        var localNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz);
        var targetLocalEnd = new DateTime(localNow.Year, localNow.Month, localNow.Day, 23, 59, 59, 999, DateTimeKind.Unspecified)
            .AddDays(expirationDays);
        return TimeZoneInfo.ConvertTimeToUtc(targetLocalEnd, tz);
    }

    private async Task<string> GenerateNextReceiptNumberAsync(CancellationToken cancellationToken)
    {
        if (_context.Database.IsNpgsql())
        {
            var connection = _context.Database.GetDbConnection();
            bool shouldClose = connection.State != ConnectionState.Open;
            if (shouldClose)
            {
                await _context.Database.OpenConnectionAsync(cancellationToken);
            }

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT nextval('customer_credit_advance_receipt_seq')";
                if (_context.Database.CurrentTransaction is { } currentTransaction)
                {
                    command.Transaction = currentTransaction.GetDbTransaction();
                }

                object? scalar = await command.ExecuteScalarAsync(cancellationToken);
                if (scalar is null || scalar == DBNull.Value)
                {
                    throw new InvalidOperationException("No se pudo obtener el siguiente correlativo de anticipo desde PostgreSQL.");
                }

                long next = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
                return $"ANT-{next:D5}";
            }
            finally
            {
                if (shouldClose)
                {
                    await _context.Database.CloseConnectionAsync();
                }
            }
        }

        var existingCodes = await _context.CustomerCreditLots
            .AsNoTracking()
            .Where(l => l.ReceiptNumber.StartsWith("ANT-"))
            .Select(l => l.ReceiptNumber)
            .ToListAsync(cancellationToken);

        long maxNum = 0;
        foreach (var code in existingCodes)
        {
            if (code.Length > 4
                && long.TryParse(code.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out long n)
                && n > maxNum)
            {
                maxNum = n;
            }
        }

        return $"ANT-{(maxNum + 1):D5}";
    }

    private static string NormalizeRequired(string? value, int maxLength, string message, int minLength = 1)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(message);
        }

        var trimmed = value.Trim();
        if (trimmed.Length < minLength || trimmed.Length > maxLength)
        {
            throw new ArgumentException(message);
        }

        return trimmed;
    }

    private static string? NormalizeOptional(string? value, int maxLength, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException(message);
        }

        return trimmed;
    }
}
