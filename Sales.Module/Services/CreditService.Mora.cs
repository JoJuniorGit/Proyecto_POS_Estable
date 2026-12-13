using Core.DTOs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sales.Module.Entities;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

/// <summary>
/// H1 (T6, S3/S4): barrido diario de cartera. Materializa el estado Vencida de las obligaciones
/// abiertas que superaron vencimiento + gracia y aplica la suspensión/reactivación automática por
/// morosidad (rehabilitación al regularizar), sin tocar los bloqueos manuales.
/// Lote 12 (S6): el barrido usa una clase de advisory lock libre (9) y evalúa cada cliente bajo
/// <c>pg_advisory_xact_lock(3, customerId)</c>, el mismo lock de los abonos, en su propia
/// transacción. Un conflicto de un cliente ya no aborta el barrido completo ni deja una
/// suspensión fantasma frente a un pago concurrente.
/// </summary>
public partial class CreditService
{
    // Esquema de advisory locks del POS: 2 = venta, 3 = cartera por cliente. El barrido global
    // usa la clase 9 (libre; no colisiona con (4,0) de SalesReturnService ni (5,0) de
    // DailyClosureService) para serializarse contra otra instancia del backend.
    private const int PortfolioSweepLockClass = 9;
    private const int PortfolioSweepLockKey = 0;
    private const int CustomerCreditLockClass = 3;

    /// <inheritdoc />
    public async Task<CreditMoraEvaluationResultDto> EvaluateOverdueAndMoraAsync(CancellationToken cancellationToken = default)
    {
        var result = new CreditMoraEvaluationResultDto();
        bool isNpgsql = _context.Database.IsNpgsql();
        bool sweepLockAcquired = false;

        if (isNpgsql)
        {
            await _context.Database.OpenConnectionAsync(cancellationToken);
            sweepLockAcquired = await _context.Database
                .SqlQueryRaw<bool>("SELECT pg_try_advisory_lock({0}, {1}) AS \"Value\"", PortfolioSweepLockClass, PortfolioSweepLockKey)
                .FirstOrDefaultAsync(cancellationToken);

            if (!sweepLockAcquired)
            {
                _logger?.LogInformation("[CREDIT_MORA] Otro barrido de cartera está en curso (advisory lock clase 9). Se omite este ciclo.");
                await _context.Database.CloseConnectionAsync();
                return result;
            }
        }

        try
        {
            var timeZone = await ResolveTimeZoneAsync(cancellationToken);
            var candidateIds = await LoadCandidateCustomerIdsAsync(timeZone, cancellationToken);

            foreach (int customerId in candidateIds)
            {
                try
                {
                    var outcome = await EvaluateCustomerAsync(customerId, timeZone, cancellationToken);
                    result.OverdueMaterializedCount += outcome.MaterializedCount;
                    result.SuspendedCount += outcome.Suspended;
                    result.ReactivatedCount += outcome.Reactivated;
                    if (outcome.Evaluated)
                    {
                        result.EvaluatedCustomersCount++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (DbUpdateConcurrencyException ex)
                {
                    // Un cliente en conflicto no aborta el barrido: los demás siguen evaluándose.
                    _context.ChangeTracker.Clear();
                    _logger?.LogWarning(ex, "[CREDIT_MORA] Conflicto de concurrencia en cliente {CustomerId}; se omite en este ciclo.", customerId);
                }
                catch (Exception ex)
                {
                    _context.ChangeTracker.Clear();
                    _logger?.LogWarning(ex, "[CREDIT_MORA] Error evaluando mora del cliente {CustomerId}; los demás clientes continúan.", customerId);
                }
            }
        }
        finally
        {
            if (isNpgsql)
            {
                if (sweepLockAcquired)
                {
                    try
                    {
                        await _context.Database.ExecuteSqlRawAsync(
                            "SELECT pg_advisory_unlock({0}, {1})",
                            new object[] { PortfolioSweepLockClass, PortfolioSweepLockKey });
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "[CREDIT_MORA] Advertencia al liberar el advisory lock del barrido.");
                    }
                }

                try
                {
                    await _context.Database.CloseConnectionAsync();
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "[CREDIT_MORA] Advertencia al cerrar la conexión del barrido.");
                }
            }
        }

        return result;
    }

    private async Task<List<int>> LoadCandidateCustomerIdsAsync(TimeZoneInfo timeZone, CancellationToken cancellationToken)
    {
        // S4 (#5): solo candidatos con transición posible — SuspendedByMora (reactivación) u obligación
        // abierta con DueDateUtc anterior a boundUtc (inicio UTC del día local siguiente). boundUtc es un
        // superconjunto conservador: la mora exige dueLocal + gracia < hoy con gracia >= 0, así que toda
        // obligación realmente vencida cumple DueDateUtc < boundUtc y ningún cliente transicionable se omite.
        var localToday = ToLocalDate(DateTime.UtcNow, timeZone);
        var boundUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(localToday.AddDays(1).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified),
            timeZone);
        return await _context.Customers
            .AsNoTracking()
            .Where(customer => customer.CreditStatus == CreditStatus.SuspendedByMora
                || _context.Receivables.Any(receivable => receivable.CustomerId == customer.Id
                    && (receivable.Status == ReceivableStatus.Vigente
                        || receivable.Status == ReceivableStatus.Parcial
                        || receivable.Status == ReceivableStatus.Vencida)
                    && receivable.BalanceUSD > BalanceToleranceUsd
                    && receivable.DueDateUtc < boundUtc))
            .OrderBy(customer => customer.Id)
            .Select(customer => customer.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task<CustomerMoraOutcome> EvaluateCustomerAsync(
        int customerId,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken)
    {
        var outcome = new CustomerMoraOutcome();
        var strategy = _context.Database.CreateExecutionStrategy();

        await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            _context.ChangeTracker.Clear();

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                if (_context.Database.IsNpgsql())
                {
                    // Mismo lock que RegisterCreditPaymentAsync: un pago concurrente y la mora se
                    // serializan por cliente y la lectura posterior siempre ve el estado confirmado.
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { CustomerCreditLockClass, customerId },
                        cancellationToken);
                }

                var today = ToLocalDate(DateTime.UtcNow, timeZone);
                var customer = await _context.Customers
                    .FirstOrDefaultAsync(candidate => candidate.Id == customerId, cancellationToken);

                if (customer == null)
                {
                    if (transaction != null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                    }
                    return;
                }

                var openReceivables = await _context.Receivables
                    .Where(receivable => receivable.CustomerId == customerId
                        && (receivable.Status == ReceivableStatus.Vigente
                            || receivable.Status == ReceivableStatus.Parcial
                            || receivable.Status == ReceivableStatus.Vencida)
                        && receivable.BalanceUSD > BalanceToleranceUsd)
                    .ToListAsync(cancellationToken);

                bool hasOverdue = false;
                int materialized = 0;
                foreach (var receivable in openReceivables)
                {
                    if (!IsOverdueBeyondGrace(receivable.DueDateUtc, customer.CreditGraceDays, today, timeZone))
                    {
                        continue;
                    }

                    hasOverdue = true;
                    if (receivable.Status != ReceivableStatus.Vencida)
                    {
                        receivable.Status = ReceivableStatus.Vencida;
                        materialized++;
                    }
                }

                int suspended = 0;
                int reactivated = 0;
                if (customer.IsCreditEnabled)
                {
                    outcome.Evaluated = true;

                    if (hasOverdue && customer.CreditStatus == CreditStatus.Active)
                    {
                        customer.CreditStatus = CreditStatus.SuspendedByMora;
                        customer.UpdatedAt = DateTime.UtcNow;
                        suspended = 1;
                    }
                    else if (!hasOverdue && customer.CreditStatus == CreditStatus.SuspendedByMora)
                    {
                        customer.CreditStatus = CreditStatus.Active;
                        customer.UpdatedAt = DateTime.UtcNow;
                        reactivated = 1;
                    }
                }

                if (materialized > 0 || suspended > 0 || reactivated > 0)
                {
                    await _context.SaveChangesAsync(cancellationToken);
                }

                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                // Los contadores se publican recién después del commit exitoso.
                outcome.MaterializedCount = materialized;
                outcome.Suspended = suspended;
                outcome.Reactivated = reactivated;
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

        return outcome;
    }

    private sealed class CustomerMoraOutcome
    {
        public bool Evaluated { get; set; }
        public int MaterializedCount { get; set; }
        public int Suspended { get; set; }
        public int Reactivated { get; set; }
    }
}
