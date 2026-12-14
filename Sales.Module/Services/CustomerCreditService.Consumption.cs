using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Entities;
using Sales.Module.Interfaces;

namespace Sales.Module.Services;

public partial class CustomerCreditService
{
    private void EnsureNpgsqlTransactionActive()
    {
        if (_context.Database.IsNpgsql() && _context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "El bloqueo del bolsillo de saldo a favor debe ejecutarse dentro de una transacción activa para que el advisory lock sea efectivo.");
        }
    }

    public async Task<CustomerCreditDebitResult> DebitPocketInTransactionAsync(
        int customerId,
        string requestedCurrency,
        decimal amountInPocketCurrency,
        CustomerCreditMovementType movementType,
        decimal exchangeRateApplied,
        int actorUserId,
        int? relatedSaleId = null,
        int? relatedReceivablePaymentId = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNpgsqlTransactionActive();

        decimal amount = Math.Round(amountInPocketCurrency, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0m)
        {
            throw new ArgumentException("El monto a consumir de Saldo a Favor debe ser mayor a cero.");
        }

        var customer = await _context.Customers
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken)
            ?? throw new KeyNotFoundException($"Cliente con ID {customerId} no encontrado.");
        EnsureCustomerEligibleOrThrow(customer);

        var ctx = await ResolveProfileContextAsync(cancellationToken);
        string pocketCurrency = NormalizeRequestedPocketCurrency(requestedCurrency, ctx);

        if (_context.Database.IsNpgsql())
        {
            await _context.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock({0}, {1})",
                new object[] { CreditLockClass, customerId },
                cancellationToken);
        }

        var nowUtc = DateTime.UtcNow;
        var activeLots = await LockActivePocketLotsAsync(customerId, pocketCurrency, nowUtc, cancellationToken);
        decimal balanceBefore = Math.Round(activeLots.Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero);

        if (amount > balanceBefore)
        {
            throw new InvalidOperationException(
                $"Saldo a favor insuficiente en el bolsillo {ResolveDisplayCurrencySymbol(pocketCurrency, ctx)}. Disponible: {balanceBefore:N2}, solicitado: {amount:N2}.");
        }

        var applied = ApplyFefoDebitOnLockedLots(
            customerId,
            pocketCurrency,
            activeLots,
            amount,
            movementType,
            exchangeRateApplied,
            actorUserId,
            nowUtc,
            relatedSaleId: relatedSaleId,
            relatedReceivablePaymentId: relatedReceivablePaymentId,
            reason: reason);

        await _context.SaveChangesAsync(cancellationToken);

        return new CustomerCreditDebitResult(
            applied.CreatedMovements[0].Id,
            applied.CreatedMovements.Select(m => m.Id).ToList(),
            pocketCurrency,
            amount,
            applied.BalanceBefore,
            applied.BalanceAfter);
    }

    public async Task ReverseConsumptionInTransactionAsync(
        IEnumerable<int> debitMovementIds,
        int actorUserId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        EnsureNpgsqlTransactionActive();

        var ids = debitMovementIds?.Distinct().ToList() ?? new List<int>();
        if (ids.Count == 0)
        {
            return;
        }

        var debits = await _context.CustomerCreditMovements
            .Where(m => ids.Contains(m.Id)
                        && (m.MovementType == CustomerCreditMovementType.PosConsumption
                            || m.MovementType == CustomerCreditMovementType.CxcConsumption))
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);

        if (debits.Count == 0)
        {
            return;
        }

        // Expandir cualquier movimiento hermano de la misma venta o abono CxC cuando un solo pago
        // consumió varios lotes (FEFO multi-lote).
        var saleIds = debits.Where(d => d.RelatedSaleId.HasValue).Select(d => d.RelatedSaleId!.Value).Distinct().ToList();
        var recPayIds = debits.Where(d => d.RelatedReceivablePaymentId.HasValue).Select(d => d.RelatedReceivablePaymentId!.Value).Distinct().ToList();

        if (saleIds.Count > 0 || recPayIds.Count > 0)
        {
            var expanded = await _context.CustomerCreditMovements
                .Where(m => (m.MovementType == CustomerCreditMovementType.PosConsumption
                             || m.MovementType == CustomerCreditMovementType.CxcConsumption)
                            && (ids.Contains(m.Id)
                                || (m.RelatedSaleId.HasValue && saleIds.Contains(m.RelatedSaleId.Value))
                                || (m.RelatedReceivablePaymentId.HasValue && recPayIds.Contains(m.RelatedReceivablePaymentId.Value))))
                .OrderBy(m => m.Id)
                .ToListAsync(cancellationToken);
            debits = expanded;
        }

        var allDebitIds = debits.Select(d => d.Id).ToList();
        var alreadyReversedIds = await _context.CustomerCreditMovements
            .AsNoTracking()
            .Where(m => m.ReversedMovementId.HasValue && allDebitIds.Contains(m.ReversedMovementId.Value))
            .Select(m => m.ReversedMovementId!.Value)
            .ToListAsync(cancellationToken);
        var reversedSet = new HashSet<int>(alreadyReversedIds);

        var nowUtc = DateTime.UtcNow;
        foreach (var groupByPocket in debits.Where(d => !reversedSet.Contains(d.Id)).GroupBy(d => new { d.CustomerId, d.Currency }))
        {
            if (_context.Database.IsNpgsql())
            {
                await _context.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock({0}, {1})",
                    new object[] { CreditLockClass, groupByPocket.Key.CustomerId },
                    cancellationToken);
            }

            if (_context.Database.IsNpgsql())
            {
                await _context.Database.ExecuteSqlRawAsync(
                    "SELECT 1 FROM \"CustomerCreditLots\" WHERE \"CustomerId\" = {0} AND \"Currency\" = {1} FOR UPDATE",
                    new object[] { groupByPocket.Key.CustomerId, groupByPocket.Key.Currency },
                    cancellationToken);
            }

            var activeLots = await LockActivePocketLotsAsync(
                groupByPocket.Key.CustomerId,
                groupByPocket.Key.Currency,
                nowUtc,
                cancellationToken);
            decimal runningBalance = Math.Round(activeLots.Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero);

            var lotIds = groupByPocket.Select(d => d.LotId).Distinct().ToList();
            var targetLots = await _context.CustomerCreditLots
                .Where(l => lotIds.Contains(l.Id))
                .ToDictionaryAsync(l => l.Id, cancellationToken);

            foreach (var debit in groupByPocket)
            {
                decimal restoreAmount = Math.Abs(debit.AmountSigned);
                if (!targetLots.TryGetValue(debit.LotId, out var lot))
                {
                    continue;
                }

                lot.RemainingAmount = Math.Round(lot.RemainingAmount + restoreAmount, 2, MidpointRounding.AwayFromZero);
                if (lot.Status == CustomerCreditLotStatus.Consumed && (!lot.ExpiresAtUtc.HasValue || lot.ExpiresAtUtc.Value >= nowUtc))
                {
                    lot.Status = CustomerCreditLotStatus.Active;
                }

                decimal before = runningBalance;
                if (!lot.ExpiresAtUtc.HasValue || lot.ExpiresAtUtc.Value >= nowUtc)
                {
                    runningBalance = Math.Round(runningBalance + restoreAmount, 2, MidpointRounding.AwayFromZero);
                }

                _context.CustomerCreditMovements.Add(new CustomerCreditMovement
                {
                    CustomerId = debit.CustomerId,
                    LotId = lot.Id,
                    Currency = debit.Currency,
                    MovementType = CustomerCreditMovementType.ConsumptionReversal,
                    AmountSigned = restoreAmount,
                    BalanceBefore = before,
                    BalanceAfter = runningBalance,
                    ExchangeRateApplied = debit.ExchangeRateApplied,
                    RelatedSaleId = debit.RelatedSaleId,
                    RelatedReceivablePaymentId = debit.RelatedReceivablePaymentId,
                    UserId = actorUserId,
                    ReversedMovementId = debit.Id,
                    Reason = string.IsNullOrWhiteSpace(reason) ? "Reversión automática por anulación" : reason.Trim(),
                    CreatedAtUtc = nowUtc
                });
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    internal async Task<List<CustomerCreditLot>> LockActivePocketLotsAsync(
        int customerId,
        string pocketCurrency,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        EnsureNpgsqlTransactionActive();

        if (_context.Database.IsNpgsql())
        {
            // Bloqueo exclusivo de filas en Postgres antes de materializar con LINQ para que EF Core
            // proyecte normalmente la columna de sistema `xmin` (RowVersion) sin omisiones de SELECT *.
            await _context.Database.ExecuteSqlRawAsync(
                "SELECT 1 FROM \"CustomerCreditLots\" WHERE \"CustomerId\" = {0} AND \"Currency\" = {1} AND \"Status\" = 0 FOR UPDATE",
                new object[] { customerId, pocketCurrency },
                cancellationToken);
        }

        var lockedLots = (await _context.CustomerCreditLots
                .Where(l => l.CustomerId == customerId
                            && l.Currency == pocketCurrency
                            && l.Status == CustomerCreditLotStatus.Active)
                .ToListAsync(cancellationToken))
            .OrderBy(l => l.ExpiresAtUtc ?? DateTime.MaxValue)
            .ThenBy(l => l.CreatedAtUtc)
            .ThenBy(l => l.Id)
            .ToList();

        var validLots = new List<CustomerCreditLot>(lockedLots.Count);
        decimal runningBalance = Math.Round(
            lockedLots.Where(l => l.RemainingAmount > 0m).Sum(l => l.RemainingAmount),
            2,
            MidpointRounding.AwayFromZero);

        foreach (var lot in lockedLots)
        {
            if (lot.RemainingAmount <= 0m)
            {
                lot.Status = CustomerCreditLotStatus.Consumed;
                continue;
            }

            if (lot.ExpiresAtUtc.HasValue && lot.ExpiresAtUtc.Value < nowUtc)
            {
                decimal expiredAmount = lot.RemainingAmount;
                decimal before = runningBalance;
                runningBalance = Math.Max(0m, Math.Round(runningBalance - expiredAmount, 2, MidpointRounding.AwayFromZero));
                lot.Status = CustomerCreditLotStatus.Expired;
                _context.CustomerCreditMovements.Add(new CustomerCreditMovement
                {
                    CustomerId = customerId,
                    LotId = lot.Id,
                    Currency = pocketCurrency,
                    MovementType = CustomerCreditMovementType.ExpirationWriteOff,
                    AmountSigned = -expiredAmount,
                    BalanceBefore = before,
                    BalanceAfter = runningBalance,
                    ExchangeRateApplied = lot.ExchangeRateAtCreation,
                    UserId = lot.CreatedByUserId,
                    Reason = $"Lote {lot.ReceiptNumber} vencido automáticamente",
                    CreatedAtUtc = nowUtc
                });
                continue;
            }

            validLots.Add(lot);
        }

        return validLots;
    }

    private sealed record FefoDebitApplied(
        decimal BalanceBefore,
        decimal BalanceAfter,
        IReadOnlyList<int> AffectedLotIds,
        IReadOnlyList<CustomerCreditMovement> CreatedMovements);

    private FefoDebitApplied ApplyFefoDebitOnLockedLots(
        int customerId,
        string pocketCurrency,
        IReadOnlyList<CustomerCreditLot> activeLots,
        decimal amountToDebit,
        CustomerCreditMovementType movementType,
        decimal exchangeRateApplied,
        int actorUserId,
        DateTime nowUtc,
        int? relatedSaleId = null,
        int? relatedReceivablePaymentId = null,
        int? cashShiftId = null,
        CashTransaction? cashTransaction = null,
        int? authorizedByAdminId = null,
        string? reason = null,
        string? primaryMovementIdempotencyKey = null)
    {
        decimal balanceBefore = Math.Round(activeLots.Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero);
        decimal runningBalance = balanceBefore;
        decimal remaining = amountToDebit;

        var affectedLotIds = new List<int>();
        var createdMovements = new List<CustomerCreditMovement>();

        foreach (var lot in activeLots)
        {
            if (remaining <= 0m)
            {
                break;
            }

            decimal take = Math.Min(lot.RemainingAmount, remaining);
            if (take <= 0m)
            {
                continue;
            }

            decimal before = runningBalance;
            lot.RemainingAmount = Math.Round(lot.RemainingAmount - take, 2, MidpointRounding.AwayFromZero);
            if (lot.RemainingAmount <= 0m)
            {
                lot.RemainingAmount = 0m;
                lot.Status = CustomerCreditLotStatus.Consumed;
            }

            runningBalance = Math.Max(0m, Math.Round(runningBalance - take, 2, MidpointRounding.AwayFromZero));
            remaining = Math.Round(remaining - take, 2, MidpointRounding.AwayFromZero);

            var movement = new CustomerCreditMovement
            {
                CustomerId = customerId,
                LotId = lot.Id,
                Currency = pocketCurrency,
                MovementType = movementType,
                AmountSigned = -take,
                BalanceBefore = before,
                BalanceAfter = runningBalance,
                ExchangeRateApplied = exchangeRateApplied,
                RelatedSaleId = relatedSaleId,
                RelatedReceivablePaymentId = relatedReceivablePaymentId,
                CashShiftId = cashShiftId,
                CashTransaction = cashTransaction,
                UserId = actorUserId,
                AuthorizedByAdminId = authorizedByAdminId,
                Reason = reason,
                IdempotencyKey = createdMovements.Count == 0 ? primaryMovementIdempotencyKey : null,
                CreatedAtUtc = nowUtc
            };

            _context.CustomerCreditMovements.Add(movement);
            affectedLotIds.Add(lot.Id);
            createdMovements.Add(movement);
        }

        if (remaining > 0.005m)
        {
            throw new InvalidOperationException("No se pudo completar el débito de saldo a favor por saldo insuficiente.");
        }

        return new FefoDebitApplied(balanceBefore, runningBalance, affectedLotIds, createdMovements);
    }

    public async Task<CustomerCreditDepositResult> CreditPocketInTransactionAsync(
        int customerId,
        string requestedCurrency,
        decimal amountInPocketCurrency,
        CustomerCreditOriginType originType,
        int? originReferenceId,
        CustomerCreditMovementType movementType,
        decimal exchangeRateApplied,
        int actorUserId,
        int? authorizedByAdminId = null,
        string? explicitReceiptNumber = null,
        string? reason = null,
        DateTime? expiresAtUtc = null,
        int? cashShiftId = null,
        int? cashTransactionId = null,
        CancellationToken cancellationToken = default)
    {
        EnsureNpgsqlTransactionActive();

        decimal amount = Math.Round(amountInPocketCurrency, 2, MidpointRounding.AwayFromZero);
        if (amount <= 0m)
        {
            throw new ArgumentException("El monto a acreditar en Saldo a Favor debe ser mayor a cero.");
        }

        var customer = await _context.Customers
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken)
            ?? throw new KeyNotFoundException($"Cliente con ID {customerId} no encontrado.");
        EnsureCustomerEligibleOrThrow(customer);

        var ctx = await ResolveProfileContextAsync(cancellationToken);
        string pocketCurrency = NormalizeRequestedPocketCurrency(requestedCurrency, ctx);

        if (_context.Database.IsNpgsql())
        {
            await _context.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock({0}, {1})",
                new object[] { CreditLockClass, customerId },
                cancellationToken);
        }

        var nowUtc = DateTime.UtcNow;
        var activeLots = await LockActivePocketLotsAsync(customerId, pocketCurrency, nowUtc, cancellationToken);
        decimal balanceBefore = Math.Round(activeLots.Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero);
        decimal balanceAfter = Math.Round(balanceBefore + amount, 2, MidpointRounding.AwayFromZero);

        string receiptNumber = !string.IsNullOrWhiteSpace(explicitReceiptNumber)
            ? explicitReceiptNumber.Trim()
            : $"NC-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";

        var lot = new CustomerCreditLot
        {
            ReceiptNumber = receiptNumber,
            CustomerId = customer.Id,
            Currency = pocketCurrency,
            OriginType = originType,
            OriginReferenceId = originReferenceId,
            PaymentMethodId = null,
            PaymentReference = receiptNumber,
            ExchangeRateAtCreation = exchangeRateApplied,
            OriginalAmount = amount,
            RemainingAmount = amount,
            Status = CustomerCreditLotStatus.Active,
            CreatedAtUtc = nowUtc,
            ExpiresAtUtc = expiresAtUtc,
            CreatedByUserId = actorUserId,
            CashShiftId = cashShiftId,
            CashTransactionId = cashTransactionId,
            Notes = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()
        };
        _context.CustomerCreditLots.Add(lot);

        var movement = new CustomerCreditMovement
        {
            CustomerId = customer.Id,
            Lot = lot,
            Currency = pocketCurrency,
            MovementType = movementType,
            AmountSigned = amount,
            BalanceBefore = balanceBefore,
            BalanceAfter = balanceAfter,
            ExchangeRateApplied = exchangeRateApplied,
            CashShiftId = cashShiftId,
            CashTransactionId = cashTransactionId,
            UserId = actorUserId,
            AuthorizedByAdminId = authorizedByAdminId,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            CreatedAtUtc = nowUtc
        };
        _context.CustomerCreditMovements.Add(movement);

        await _context.SaveChangesAsync(cancellationToken);

        return new CustomerCreditDepositResult(
            lot.Id,
            lot.ReceiptNumber,
            movement.Id,
            pocketCurrency,
            amount,
            balanceBefore,
            balanceAfter);
    }
}
