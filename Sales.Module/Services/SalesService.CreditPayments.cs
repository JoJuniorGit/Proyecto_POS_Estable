using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public partial class SalesService
{
    private sealed record ResolvedCreditTenderInput(
        int? PaymentMethodId,
        PaymentMethod? PaymentMethod,
        string? CustomerCreditCurrency,
        decimal AmountUsd,
        decimal? ExplicitLocalAmount,
        decimal? PocketDebitAmount,
        string? ReferenceNumber);

    /// <summary>
    /// T3a (F2b, Paso 11/12, S3/S6/S7) + Fase 1 (Anticipos / Pagos Mixtos CxC): registro de abonos
    /// CxC con soporte para pagos simples y mixtos (incluyendo bolsillos Saldo a Favor Bs.S y USD).
    /// </summary>
    public Task<CreditPaymentResultDto> RegisterCreditPaymentAsync(
        CreditPaymentRequest request,
        int? actingUserId = null,
        CancellationToken cancellationToken = default)
        => RegisterCreditPaymentAsync(request, actingUserId, claimContext: null, cancellationToken);

    public async Task<CreditPaymentResultDto> RegisterCreditPaymentAsync(
        CreditPaymentRequest request,
        int? actingUserId,
        ClaimExecutionContext? claimContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var tenderLines = ExtractRequestedTenderLines(request);

        // Unified closure control center: a CxC collection with any physical-cash tender leg is
        // blocked by the cash lock; electronic-only and credit-pocket collections stay allowed.
        var cashTenderMethodIds = tenderLines
            .Where(line => line.PaymentMethodId.HasValue
                && line.PaymentMethodId.Value > 0
                && (line.AmountUSD > 0m || line.AmountLocal > 0m)
                && string.IsNullOrWhiteSpace(line.CustomerCreditCurrency))
            .Select(line => line.PaymentMethodId)
            .ToList();
        await _shiftOperationalLockGuard.EnsureCashOperationsAllowedForPaymentMethodsAsync(
            cashTenderMethodIds,
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey) && request.IdempotencyKey.Trim().Length > 100)
        {
            throw new ArgumentException("La clave de idempotencia del abono excede la longitud máxima permitida (100 caracteres).");
        }

        if (!string.IsNullOrWhiteSpace(request.ReferenceNumber) && request.ReferenceNumber.Trim().Length > 100)
        {
            throw new ArgumentException("El número de referencia del abono excede la longitud máxima permitida (100 caracteres).");
        }

        var effectiveClaimContext = claimContext ?? new ClaimExecutionContext { ActingUserId = actingUserId };
        int retryAttempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (retryAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { 3, request.CustomerId },
                        cancellationToken);
                }

                var replay = await FindExistingCreditPaymentAsync(request, cancellationToken);
                if (replay != null)
                {
                    return replay;
                }

                var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
                EnsureSupportedCheckoutMonetaryProfile(monetaryProfile, allowSingle: true);
                string localCurrencyCode = ResolveLocalCurrencyCode(monetaryProfile);

                var customer = await _context.Customers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(candidate => candidate.Id == request.CustomerId, cancellationToken)
                    ?? throw new KeyNotFoundException($"Cliente {request.CustomerId} no encontrado.");

                await ManagementClaimService.ValidateAndConsumeInContextAsync(
                    _context,
                    ClaimResourceTypes.CreditCustomer,
                    request.CustomerId,
                    effectiveClaimContext,
                    consumeOnCommit: true,
                    cancellationToken: cancellationToken);

                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT 1 FROM \"Receivables\" WHERE \"CustomerId\" = {0} FOR UPDATE",
                        new object[] { request.CustomerId },
                        cancellationToken);
                }

                var receivables = await LoadCreditPaymentReceivablesAsync(request, cancellationToken);
                if (receivables.Count == 0)
                {
                    throw new ArgumentException("El cliente no posee cuentas por cobrar abiertas con saldo pendiente para imputar el abono.");
                }

                decimal paymentRate = await ResolveCreditPaymentRateAsync(monetaryProfile, cancellationToken);
                decimal snapshotPaymentRate = PricingCalculator.RoundExchangeRate(paymentRate, PricingCalculator.RateSnapshotDecimals);

                var resolvedTenders = await ResolveTendersAsync(
                    tenderLines,
                    customer,
                    monetaryProfile,
                    paymentRate,
                    cancellationToken);

                decimal totalOpenUsd = Math.Round(receivables.Sum(receivable => receivable.BalanceUSD), 4, MidpointRounding.AwayFromZero);
                decimal totalRequestedUsd = Math.Round(resolvedTenders.Sum(t => t.AmountUsd), 4, MidpointRounding.AwayFromZero);

                if (totalRequestedUsd <= 0m)
                {
                    throw new ArgumentException("El monto total del abono debe ser mayor a cero (USD).");
                }

                if (totalRequestedUsd > totalOpenUsd + CreditService.BalanceToleranceUsd)
                {
                    throw new ArgumentException($"El abono de ${totalRequestedUsd:F2} excede el saldo pendiente del cliente (${totalOpenUsd:F2}). No se admiten saldos a favor.");
                }

                // Ajustar polvo decimal <= 0.005 USD sobre el último tender si cubre el saldo exacto.
                if (totalRequestedUsd > totalOpenUsd)
                {
                    decimal dust = Math.Round(totalRequestedUsd - totalOpenUsd, 4, MidpointRounding.AwayFromZero);
                    var last = resolvedTenders[^1];
                    decimal trimmedUsd = Math.Max(0m, Math.Round(last.AmountUsd - dust, 4, MidpointRounding.AwayFromZero));
                    decimal? trimmedExplicitLocal = last.ExplicitLocalAmount;
                    decimal? trimmedPocketDebit = last.PocketDebitAmount;

                    if (!string.IsNullOrWhiteSpace(last.CustomerCreditCurrency))
                    {
                        string? normalizedCreditIso = CurrencyCodeNormalizer.NormalizeToIso(last.CustomerCreditCurrency);
                        if (string.Equals(normalizedCreditIso, "USD", StringComparison.Ordinal))
                        {
                            trimmedPocketDebit = Math.Round(trimmedUsd, 2, MidpointRounding.AwayFromZero);
                            trimmedExplicitLocal = Math.Round(trimmedPocketDebit.Value * paymentRate, 2, MidpointRounding.AwayFromZero);
                        }
                        else
                        {
                            decimal recomputedLocal = Math.Round(trimmedUsd * paymentRate, 2, MidpointRounding.AwayFromZero);
                            trimmedPocketDebit = recomputedLocal;
                            trimmedExplicitLocal = recomputedLocal;
                        }
                    }
                    else if (last.ExplicitLocalAmount.HasValue)
                    {
                        trimmedExplicitLocal = Math.Round(trimmedUsd * paymentRate, 2, MidpointRounding.AwayFromZero);
                    }

                    resolvedTenders[^1] = last with
                    {
                        AmountUsd = trimmedUsd,
                        ExplicitLocalAmount = trimmedExplicitLocal,
                        PocketDebitAmount = trimmedPocketDebit
                    };
                }

                // 22A-S2: todo abono (efectivo, electrónico o Saldo a Favor) se serializa con el
                // cierre antes de asignar ReceivedAtUtc; la gaveta solo recibe los tenders cash.
                bool hasPaymentWrite = resolvedTenders.Any(t => t.AmountUsd > 0m);
                CashDrawerSessionResponseDto? activeSession = null;
                if (hasPaymentWrite)
                {
                    activeSession = await _cashDrawerService.GetOrCreateActiveSessionAsync(paymentRate, cancellationToken);
                    await _cashDrawerService.LockOpenSessionForWriteAsync(activeSession.Id, cancellationToken);
                }

                var venezuelaToday = TimeZoneHelper.GetVenezuelaDate();
                var nowUtc = DateTime.UtcNow;
                string? trimmedKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim();
                Guid? batchId = resolvedTenders.Count > 1 ? Guid.NewGuid() : null;
                int effectiveReceiverId = actingUserId ?? request.ReceivedByUserId ?? 1;
                bool isExplicitReceivableSelection = request.ReceivableIds is { Count: > 0 };
                var activePaymentCountsBySale = await OrderPaymentLimitHelper.CountActivePaymentsBySaleIdsAsync(
                    _context,
                    receivables.Select(r => r.SaleId).Distinct().ToList(),
                    cancellationToken);

                var createdPayments = new List<(ReceivablePayment Entity, IReadOnlyList<int> MovementIds, string MethodName, string CurrencyCode)>();

                for (int idx = 0; idx < resolvedTenders.Count; idx++)
                {
                    var tender = resolvedTenders[idx];
                    if (tender.AmountUsd <= 0m)
                    {
                        continue;
                    }

                    var allocations = new List<CreditPaymentAllocation>();
                    decimal allocatedUsd = 0m;
                    decimal allocatedBsS = 0m;
                    decimal realizedFxBsS = 0m;
                    decimal remainingUsd = tender.AmountUsd;

                    foreach (var receivable in receivables)
                    {
                        if (remainingUsd <= 0m)
                        {
                            break;
                        }

                        if (receivable.BalanceUSD <= CreditService.BalanceToleranceUsd)
                        {
                            continue;
                        }

                        int currentSalePaymentCount = activePaymentCountsBySale.GetValueOrDefault(receivable.SaleId);
                        if (currentSalePaymentCount >= Core.Constants.PaymentLimits.MaxPaymentsPerOrder)
                        {
                            if (isExplicitReceivableSelection)
                            {
                                throw new ArgumentException(Core.Constants.PaymentLimits.MaxPaymentsReachedMessage);
                            }

                            continue;
                        }

                        decimal appliedUsd = Math.Round(Math.Min(remainingUsd, receivable.BalanceUSD), 4, MidpointRounding.AwayFromZero);
                        if (appliedUsd <= 0m)
                        {
                            continue;
                        }

                        decimal amountBsS = Math.Round(appliedUsd * paymentRate, 2, MidpointRounding.AwayFromZero);
                        decimal historicalBsS = Math.Round(appliedUsd * receivable.HistoricalRate, 2, MidpointRounding.AwayFromZero);
                        decimal fxDifferenceBsS = amountBsS - historicalBsS;

                        decimal newBalanceUsd = Math.Round(receivable.BalanceUSD - appliedUsd, 4, MidpointRounding.AwayFromZero);
                        if (newBalanceUsd <= CreditService.BalanceToleranceUsd)
                        {
                            newBalanceUsd = 0m;
                        }

                        if (currentSalePaymentCount + 1 == Core.Constants.PaymentLimits.MaxPaymentsPerOrder && newBalanceUsd > 0m)
                        {
                            throw new ArgumentException(Core.Constants.PaymentLimits.LastPaymentMustSettleReceivableMessage);
                        }

                        activePaymentCountsBySale[receivable.SaleId] = currentSalePaymentCount + 1;

                        receivable.BalanceUSD = newBalanceUsd;
                        receivable.Status = newBalanceUsd == 0m
                            ? ReceivableStatus.Pagada
                            : (CreditService.IsOverdueBeyondGrace(receivable.DueDateUtc, customer.CreditGraceDays, venezuelaToday)
                                ? ReceivableStatus.Vencida
                                : ReceivableStatus.Parcial);

                        allocations.Add(new CreditPaymentAllocation
                        {
                            ReceivableId = receivable.Id,
                            Receivable = receivable,
                            AmountUSD = appliedUsd,
                            AmountBsS = amountBsS,
                            FxDifferenceBsS = fxDifferenceBsS
                        });

                        allocatedUsd = Math.Round(allocatedUsd + appliedUsd, 4, MidpointRounding.AwayFromZero);
                        allocatedBsS += amountBsS;
                        realizedFxBsS += fxDifferenceBsS;
                        remainingUsd = Math.Round(remainingUsd - appliedUsd, 4, MidpointRounding.AwayFromZero);
                    }

                    if (allocatedUsd <= 0m)
                    {
                        if (receivables.All(r => r.BalanceUSD <= CreditService.BalanceToleranceUsd
                            || activePaymentCountsBySale.GetValueOrDefault(r.SaleId) >= Core.Constants.PaymentLimits.MaxPaymentsPerOrder))
                        {
                            throw new ArgumentException(Core.Constants.PaymentLimits.MaxPaymentsReachedMessage);
                        }

                        continue;
                    }

                    // La pierna local explícita es la fuente de verdad: nunca se reemplaza por usd*tasa.
                    decimal effectiveBsS = tender.ExplicitLocalAmount ?? allocatedBsS;

                    CashTransaction? cashTransaction = null;
                    IReadOnlyList<int> movementIds = Array.Empty<int>();
                    int? primaryMovementId = null;
                    string methodLabel;
                    string currencyCode;

                    if (!string.IsNullOrWhiteSpace(tender.CustomerCreditCurrency))
                    {
                        decimal pocketDebit = tender.PocketDebitAmount
                            ?? (string.Equals(CurrencyCodeNormalizer.NormalizeToIso(tender.CustomerCreditCurrency), "USD", StringComparison.OrdinalIgnoreCase)
                                ? Math.Round(allocatedUsd, 2, MidpointRounding.AwayFromZero)
                                : Math.Round(effectiveBsS, 2, MidpointRounding.AwayFromZero));

                        var debit = await _customerCreditService!.DebitPocketInTransactionAsync(
                            customer.Id,
                            tender.CustomerCreditCurrency!,
                            pocketDebit,
                            CustomerCreditMovementType.CxcConsumption,
                            snapshotPaymentRate,
                            effectiveReceiverId,
                            relatedSaleId: null,
                            relatedReceivablePaymentId: null,
                            reason: $"Abono CxC {customer.Name}",
                            cancellationToken: cancellationToken);

                        primaryMovementId = debit.PrimaryMovementId;
                        movementIds = debit.MovementIds;
                        currencyCode = string.Equals(debit.CanonicalCurrency, "VES", StringComparison.OrdinalIgnoreCase)
                            ? "Bs.S"
                            : debit.CanonicalCurrency;
                        methodLabel = $"Saldo a Favor ({currencyCode})";
                    }
                    else
                    {
                        var paymentMethod = tender.PaymentMethod!;
                        currencyCode = ResolvePaymentMethodCurrency(paymentMethod);
                        methodLabel = paymentMethod.Name;

                        if (paymentMethod.IsCash && activeSession != null)
                        {
                            cashTransaction = new CashTransaction
                            {
                                SessionId = activeSession.Id,
                                Type = CashTransactionType.Income,
                                Source = CashTransactionSource.CreditPayment,
                                AmountUsd = allocatedUsd,
                                ExchangeRate = paymentRate,
                                AmountLocal = effectiveBsS,
                                IsPhysicalCash = true,
                                Description = $"Abono CxC {customer.Name} (Cliente #{customer.Id})",
                                TransactionTime = nowUtc,
                                PaymentMethodId = paymentMethod.Id,
                                CurrencyCode = currencyCode,
                                ReferenceNumber = tender.ReferenceNumber
                            };
                            _context.CashTransactions.Add(cashTransaction);
                        }
                    }

                    var payment = new ReceivablePayment
                    {
                        CustomerId = customer.Id,
                        AmountUSD = allocatedUsd,
                        AmountBsS = effectiveBsS,
                        PaymentRate = snapshotPaymentRate,
                        FxDifferenceBsS = realizedFxBsS,
                        PaymentMethodId = tender.PaymentMethodId,
                        CustomerCreditMovementId = primaryMovementId,
                        BatchId = batchId,
                        ReferenceNumber = tender.ReferenceNumber,
                        ReceivedAtUtc = nowUtc,
                        IdempotencyKey = idx == 0 ? trimmedKey : null,
                        ReceivedByUserId = actingUserId ?? request.ReceivedByUserId,
                        CashTransaction = cashTransaction
                    };

                    if (tender.PaymentMethod != null)
                    {
                        var feeSnapshot = await ResolvePaymentMethodFeeAsync(
                            tender.PaymentMethod,
                            tender.PaymentMethod.Id,
                            payment.ReceivedAtUtc,
                            allocatedUsd,
                            effectiveBsS,
                            snapshotPaymentRate,
                            localCurrencyCode,
                            cancellationToken);
                        payment.ApplyFeeSnapshot(feeSnapshot);
                    }
                    else
                    {
                        payment.ApplyFeeSnapshot(PaymentMethodFeeSnapshot.None);
                    }

                    foreach (var allocation in allocations)
                    {
                        payment.Allocations.Add(allocation);
                    }

                    _context.ReceivablePayments.Add(payment);
                    createdPayments.Add((payment, movementIds, methodLabel, currencyCode));
                }

                await _context.SaveChangesAsync(cancellationToken);

                // Vincular RelatedReceivablePaymentId sin ciclo de dependencias.
                var movementUpdates = new List<(int MovementId, int PaymentId)>();
                foreach (var item in createdPayments)
                {
                    foreach (var mvId in item.MovementIds)
                    {
                        movementUpdates.Add((mvId, item.Entity.Id));
                    }
                }

                if (movementUpdates.Count > 0)
                {
                    var allMvIds = movementUpdates.Select(x => x.MovementId).ToList();
                    var trackedMovements = await _context.CustomerCreditMovements
                        .Where(m => allMvIds.Contains(m.Id))
                        .ToDictionaryAsync(m => m.Id, cancellationToken);
                    foreach (var (mvId, payId) in movementUpdates)
                    {
                        if (trackedMovements.TryGetValue(mvId, out var mv))
                        {
                            mv.RelatedReceivablePaymentId = payId;
                        }
                    }
                    await _context.SaveChangesAsync(cancellationToken);
                }

                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                _logger?.LogInformation(
                    "[SalesService] Abono CxC cliente #{CustomerId}: {TenderCount} línea(s) de pago a tasa {Rate}.",
                    customer.Id, createdPayments.Count, paymentRate);

                return BuildAggregatedCreditPaymentResult(createdPayments, isReplay: false);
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

        await NotifyCreditReceivablesChangedAsync(cancellationToken);
        return result;
    }

    public async Task<CreditPaymentResultDto> VoidCreditPaymentAsync(
        int paymentId,
        string reason,
        int? actingUserId = null,
        ClaimExecutionContext? claimContext = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 5)
        {
            throw new ArgumentException("El motivo de anulación del abono es obligatorio (mínimo 5 caracteres).", nameof(reason));
        }

        string trimmedReason = reason.Trim();
        var effectiveClaimContext = claimContext ?? new ClaimExecutionContext { ActingUserId = actingUserId };

        int retryAttempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (retryAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                var seed = await _context.ReceivablePayments
                    .AsNoTracking()
                    .Where(p => p.Id == paymentId)
                    .Select(p => new { p.Id, p.CustomerId, p.BatchId })
                    .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new KeyNotFoundException($"Abono CxC #{paymentId} no encontrado.");

                // Unified closure control center: voiding a payment that reversed physical cash is
                // a cash operation; electronic-only reversals remain usable while cash is locked.
                bool targetHasPhysicalCashReversal = await (seed.BatchId.HasValue
                        ? _context.ReceivablePayments.Where(p => p.BatchId == seed.BatchId.Value)
                        : _context.ReceivablePayments.Where(p => p.Id == paymentId))
                    .AnyAsync(
                        p => p.CashTransactionId.HasValue
                            && p.CashTransaction != null
                            && p.CashTransaction.IsPhysicalCash,
                        cancellationToken);
                if (targetHasPhysicalCashReversal)
                {
                    await _shiftOperationalLockGuard.EnsureCashOperationsAllowedAsync(cancellationToken);
                }

                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { 3, seed.CustomerId },
                        cancellationToken);
                }

                await ManagementClaimService.ValidateAndConsumeInContextAsync(
                    _context,
                    ClaimResourceTypes.CreditCustomer,
                    seed.CustomerId,
                    effectiveClaimContext,
                    consumeOnCommit: true,
                    cancellationToken: cancellationToken);

                var query = _context.ReceivablePayments
                    .Include(p => p.Customer)
                    .Include(p => p.PaymentMethod)
                    .Include(p => p.CashTransaction)
                    .Include(p => p.CustomerCreditMovement)
                    .Include(p => p.Allocations)
                        .ThenInclude(a => a.Receivable)
                            .ThenInclude(r => r!.Sale);

                List<ReceivablePayment> targetPayments = seed.BatchId.HasValue
                    ? await query.Where(p => p.BatchId == seed.BatchId.Value).OrderBy(p => p.Id).ToListAsync(cancellationToken)
                    : await query.Where(p => p.Id == paymentId).ToListAsync(cancellationToken);

                if (targetPayments.Any(p => p.IsVoided))
                {
                    throw new InvalidOperationException($"El abono CxC #{paymentId} ya se encuentra anulado.");
                }

                var allocatedReceivables = targetPayments
                    .SelectMany(p => p.Allocations)
                    .Where(a => a.Receivable != null)
                    .Select(a => a.Receivable!)
                    .GroupBy(r => r.Id)
                    .Select(g => g.First())
                    .ToList();

                if (allocatedReceivables.Any(r => r.Status == ReceivableStatus.Anulada))
                {
                    throw new InvalidOperationException($"No se puede anular el abono CxC #{paymentId} porque alguna cuenta por cobrar imputada ya fue anulada.");
                }

                var allocatedReceivableIds = allocatedReceivables.Select(r => r.Id).ToList();
                var allocatedSaleIds = allocatedReceivables.Select(r => r.SaleId).Distinct().ToList();
                var earliestPaymentUtc = targetPayments.Min(p => p.ReceivedAtUtc);

                if (allocatedReceivableIds.Count > 0)
                {
                    bool hasSubsequentCreditReturn = await _context.CreditReturns
                        .AsNoTracking()
                        .AnyAsync(cr => allocatedReceivableIds.Contains(cr.ReceivableId)
                            && (cr.CreatedAtUtc >= earliestPaymentUtc || cr.RefundedUSD > 0m), cancellationToken);
                    if (hasSubsequentCreditReturn)
                    {
                        throw new InvalidOperationException($"No se puede anular el abono CxC #{paymentId} porque existe una devolución de crédito posterior vinculada a la obligación.");
                    }
                }

                if (allocatedReceivableIds.Count > 0 || allocatedSaleIds.Count > 0)
                {
                    bool hasSubsequentSalesReturn = await _context.SalesReturns
                        .AsNoTracking()
                        .AnyAsync(sr =>
                            ((sr.ReceivableId.HasValue && allocatedReceivableIds.Contains(sr.ReceivableId.Value))
                                || allocatedSaleIds.Contains(sr.OriginalOrderId))
                            && sr.CreatedAtUtc >= earliestPaymentUtc, cancellationToken);
                    if (hasSubsequentSalesReturn)
                    {
                        throw new InvalidOperationException($"No se puede anular el abono CxC #{paymentId} porque existe una devolución posterior sobre la factura imputada.");
                    }
                }

                var cashPaymentsToReverse = targetPayments
                    .Where(p => p.CashTransactionId.HasValue && p.CashTransaction != null && p.CashTransaction.IsPhysicalCash)
                    .ToList();

                // 22A-S2: si hay una sesión abierta se serializa con el cierre antes de fijar
                // VoidedAtUtc. Sin sesión abierta el baseline permite la anulación sin crear ni
                // bloquear una sesión; solo se omite el asiento/reversión física.
                var openSession = await _cashDrawerService.GetActiveSessionHeaderAsync(cancellationToken);
                if (openSession != null)
                {
                    await _cashDrawerService.LockOpenSessionForWriteAsync(openSession.Id, cancellationToken);
                }

                // 22A-S2 baseline: una anulación en efectivo necesita la gaveta abierta para
                // asentar el reembolso físico. Sin sesión se rechaza ANTES de mutar el abono.
                if (cashPaymentsToReverse.Count > 0 && openSession == null)
                {
                    throw new InvalidOperationException("Debe haber una sesión de caja abierta para anular un abono en efectivo.");
                }

                var nowUtc = DateTime.UtcNow;
                var venezuelaToday = TimeZoneHelper.GetVenezuelaDate(nowUtc);
                var customer = targetPayments[0].Customer!;

                if (cashPaymentsToReverse.Count > 0 && openSession != null)
                {
                    var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
                    string localDrawerCurrency = ResolveLocalDrawerCurrency(monetaryProfile);

                    // S2 (#9): validate each chosen physical method's own balance. The currency
                    // aggregate is only the legacy fallback for sessions without per-method
                    // rows or for payments that carry no method id.
                    var methodBalances = await _cashDrawerService.GetPhysicalMethodBalancesAsync(openSession.Id, cancellationToken);
                    var methodRequirements = new Dictionary<(int MethodId, bool IsUsdBucket), decimal>();

                    decimal requiredUsd = 0m;
                    decimal requiredLocal = 0m;
                    decimal methodlessRequiredUsd = 0m;
                    decimal methodlessRequiredLocal = 0m;
                    foreach (var cashPay in cashPaymentsToReverse)
                    {
                        var originalTx = cashPay.CashTransaction!;
                        string txCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(
                            originalTx.CurrencyCode,
                            cashPay.PaymentMethod?.Name);
                        bool isSeparateUsdBucket = MonetaryRateResolver.IsSameCurrency(txCurrency, PaymentMethodCurrencyResolver.Usd)
                            && !MonetaryRateResolver.IsSameCurrency(localDrawerCurrency, PaymentMethodCurrencyResolver.Usd);
                        decimal requiredAmount = isSeparateUsdBucket ? originalTx.AmountUsd : originalTx.AmountLocal;
                        if (isSeparateUsdBucket)
                        {
                            requiredUsd += originalTx.AmountUsd;
                        }
                        else
                        {
                            requiredLocal += originalTx.AmountLocal;
                        }

                        if (cashPay.PaymentMethodId is int methodId)
                        {
                            var key = (methodId, isSeparateUsdBucket);
                            methodRequirements[key] = methodRequirements.GetValueOrDefault(key) + requiredAmount;
                        }
                        else if (isSeparateUsdBucket)
                        {
                            methodlessRequiredUsd += originalTx.AmountUsd;
                        }
                        else
                        {
                            methodlessRequiredLocal += originalTx.AmountLocal;
                        }
                    }

                    if (methodBalances is { Count: > 0 })
                    {
                        foreach (var requirement in methodRequirements)
                        {
                            decimal methodBalance = methodBalances
                                .FirstOrDefault(balance => balance.PaymentMethodId == requirement.Key.MethodId)?.CurrentBalance ?? 0m;
                            if (methodBalance < requirement.Value)
                            {
                                throw new InvalidOperationException(requirement.Key.IsUsdBucket
                                    ? $"Saldo físico insuficiente en caja (USD) para anular el abono CxC #{paymentId}."
                                    : $"Saldo físico insuficiente en caja ({localDrawerCurrency}) para anular el abono CxC #{paymentId}.");
                            }
                        }

                        requiredUsd = methodlessRequiredUsd;
                        requiredLocal = methodlessRequiredLocal;
                    }

                    if (requiredUsd > 0m)
                    {
                        decimal availableUsd = await _cashDrawerService.GetPhysicalBalanceAsync(openSession.Id, PettyCashCurrency.Usd, cancellationToken);
                        if (availableUsd < requiredUsd)
                        {
                            throw new InvalidOperationException($"Saldo físico insuficiente en caja (USD) para anular el abono CxC #{paymentId}.");
                        }
                    }

                    if (requiredLocal > 0m)
                    {
                        decimal availableLocal = await _cashDrawerService.GetPhysicalBalanceAsync(openSession.Id, PettyCashCurrency.BsS, cancellationToken);
                        if (availableLocal < requiredLocal)
                        {
                            throw new InvalidOperationException($"Saldo físico insuficiente en caja ({localDrawerCurrency}) para anular el abono CxC #{paymentId}.");
                        }
                    }
                }

                var creditMovementIdsToReverse = new List<int>();

                foreach (var payment in targetPayments)
                {
                    payment.IsVoided = true;
                    payment.VoidedAtUtc = nowUtc;
                    payment.VoidReason = trimmedReason;

                    foreach (var allocation in payment.Allocations)
                    {
                        var rec = allocation.Receivable;
                        if (rec == null) continue;

                        rec.BalanceUSD = Math.Min(
                            rec.OriginalUSD,
                            Math.Round(rec.BalanceUSD + allocation.AmountUSD, 4, MidpointRounding.AwayFromZero));

                        if (rec.BalanceUSD >= rec.OriginalUSD - CreditService.BalanceToleranceUsd)
                        {
                            rec.BalanceUSD = rec.OriginalUSD;
                            rec.Status = CreditService.IsOverdueBeyondGrace(rec.DueDateUtc, customer.CreditGraceDays, venezuelaToday)
                                ? ReceivableStatus.Vencida
                                : ReceivableStatus.Vigente;
                        }
                        else
                        {
                            rec.Status = CreditService.IsOverdueBeyondGrace(rec.DueDateUtc, customer.CreditGraceDays, venezuelaToday)
                                ? ReceivableStatus.Vencida
                                : ReceivableStatus.Parcial;
                        }
                    }

                    if (payment.CustomerCreditMovementId.HasValue)
                    {
                        creditMovementIdsToReverse.Add(payment.CustomerCreditMovementId.Value);
                    }

                    if (payment.CashTransaction != null && openSession != null)
                    {
                        _context.CashTransactions.Add(new CashTransaction
                        {
                            SessionId = openSession.Id,
                            Type = CashTransactionType.Expense,
                            Source = CashTransactionSource.CreditRefund,
                            AmountUsd = payment.CashTransaction.AmountUsd,
                            ExchangeRate = payment.CashTransaction.ExchangeRate,
                            AmountLocal = payment.CashTransaction.AmountLocal,
                            IsPhysicalCash = true,
                            Description = $"Anulación abono CxC #{payment.Id} - {customer.Name}",
                            TransactionTime = nowUtc,
                            PaymentMethodId = payment.PaymentMethodId,
                            CurrencyCode = payment.CashTransaction.CurrencyCode
                        });
                    }
                }

                if (creditMovementIdsToReverse.Count > 0)
                {
                    if (_customerCreditService == null)
                    {
                        throw new InvalidOperationException("El servicio de saldo a favor no está configurado para revertir el abono.");
                    }

                    await _customerCreditService.ReverseConsumptionInTransactionAsync(
                        creditMovementIdsToReverse,
                        actingUserId ?? 1,
                        $"Anulación abono CxC #{paymentId}: {trimmedReason}",
                        cancellationToken);
                }

                await _context.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                return MapVoidedPaymentsResult(targetPayments);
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

        await NotifyCreditReceivablesChangedAsync(cancellationToken);
        return result;
    }

    private static List<CreditPaymentMethodLineRequest> ExtractRequestedTenderLines(CreditPaymentRequest request)
    {
        if (request.Payments is { Count: > 0 })
        {
            if (request.Payments.Count > 20)
            {
                throw new ArgumentException("Un abono mixto no puede exceder 20 líneas de pago.");
            }

            foreach (var line in request.Payments)
            {
                if (line == null)
                {
                    throw new ArgumentException("Las líneas de pago del abono no pueden ser nulas.");
                }

                bool hasMethod = line.PaymentMethodId.HasValue && line.PaymentMethodId.Value > 0;
                bool hasCredit = !string.IsNullOrWhiteSpace(line.CustomerCreditCurrency);
                if (hasMethod == hasCredit)
                {
                    throw new ArgumentException("Cada línea de abono debe indicar un método de pago comercial o un bolsillo de Saldo a Favor.");
                }

                if (line.AmountUSD < 0m || line.AmountLocal < 0m || (line.AmountUSD <= 0m && line.AmountLocal <= 0m))
                {
                    throw new ArgumentException("Cada línea de pago del abono debe tener un monto mayor a cero.");
                }

                if (!string.IsNullOrWhiteSpace(line.ReferenceNumber) && line.ReferenceNumber.Trim().Length > 100)
                {
                    throw new ArgumentException("El número de referencia de una línea del abono excede los 100 caracteres.");
                }
            }

            return request.Payments;
        }

        if (request.AmountUSD <= 0m && request.AmountLocal <= 0m && string.IsNullOrWhiteSpace(request.CustomerCreditCurrency))
        {
            throw new ArgumentException("El monto del abono debe ser mayor a cero.");
        }

        return new List<CreditPaymentMethodLineRequest>
        {
            new()
            {
                PaymentMethodId = string.IsNullOrWhiteSpace(request.CustomerCreditCurrency) ? request.PaymentMethodId : null,
                CustomerCreditCurrency = request.CustomerCreditCurrency,
                AmountUSD = request.AmountUSD,
                AmountLocal = request.AmountLocal,
                ReferenceNumber = request.ReferenceNumber
            }
        };
    }

    private async Task<List<ResolvedCreditTenderInput>> ResolveTendersAsync(
        IReadOnlyList<CreditPaymentMethodLineRequest> lines,
        Customer customer,
        MonetaryProfileSnapshot monetaryProfile,
        decimal paymentRate,
        CancellationToken cancellationToken)
    {
        var methodIds = lines
            .Where(l => l.PaymentMethodId.HasValue && l.PaymentMethodId.Value > 0 && string.IsNullOrWhiteSpace(l.CustomerCreditCurrency))
            .Select(l => l.PaymentMethodId!.Value)
            .Distinct()
            .ToList();

        var methodsById = methodIds.Count > 0
            ? await _context.PaymentMethods
                .AsNoTracking()
                .Where(m => methodIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, cancellationToken)
            : new Dictionary<int, PaymentMethod>();

        var resolved = new List<ResolvedCreditTenderInput>(lines.Count);
        foreach (var line in lines)
        {
            if (!string.IsNullOrWhiteSpace(line.CustomerCreditCurrency))
            {
                if (_customerCreditService == null)
                {
                    throw new InvalidOperationException("El servicio de saldo a favor no está configurado en esta instancia.");
                }

                CustomerCreditService.EnsureCustomerEligibleOrThrow(customer);
                string iso = CurrencyCodeNormalizer.NormalizeToIso(line.CustomerCreditCurrency)
                    ?? throw new ArgumentException($"La moneda de Saldo a Favor '{line.CustomerCreditCurrency}' no es válida.");

                bool isDual = string.Equals(monetaryProfile.MonetaryMode, "Dual", StringComparison.Ordinal);
                string primaryIso = CurrencyCodeNormalizer.NormalizeToIso(monetaryProfile.PrimaryCurrencyCode) ?? "USD";
                string? secondaryIso = CurrencyCodeNormalizer.NormalizeToIso(monetaryProfile.SecondaryCurrencyCode);

                if (!isDual && !string.Equals(iso, primaryIso, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"En modo moneda única ({primaryIso}), solo puede consumir Saldo a Favor en {primaryIso}.");
                }

                if (isDual && !string.Equals(iso, primaryIso, StringComparison.Ordinal) && !string.Equals(iso, secondaryIso, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"La moneda de Saldo a Favor '{iso}' no pertenece al perfil monetario activo.");
                }

                if (line.AmountUSD < 0m || line.AmountLocal < 0m || (line.AmountUSD > 0m && line.AmountLocal > 0m))
                {
                    ResolveConsistentPaymentAmounts(line.AmountUSD, line.AmountLocal, paymentRate);
                }

                bool isUsdPocket = string.Equals(iso, "USD", StringComparison.Ordinal);
                decimal pocketDebit;
                decimal lineUsd;
                decimal? explicitLocal;

                if (isUsdPocket)
                {
                    pocketDebit = line.AmountUSD > 0m
                        ? Math.Round(line.AmountUSD, 2, MidpointRounding.AwayFromZero)
                        : Math.Round(line.AmountLocal / paymentRate, 2, MidpointRounding.AwayFromZero);
                    lineUsd = pocketDebit;
                    explicitLocal = Math.Round(pocketDebit * paymentRate, 2, MidpointRounding.AwayFromZero);
                }
                else
                {
                    pocketDebit = line.AmountLocal > 0m
                        ? Math.Round(line.AmountLocal, 2, MidpointRounding.AwayFromZero)
                        : Math.Round(line.AmountUSD * paymentRate, 2, MidpointRounding.AwayFromZero);
                    explicitLocal = pocketDebit;
                    lineUsd = line.AmountUSD > 0m
                        ? Math.Round(line.AmountUSD, 4, MidpointRounding.AwayFromZero)
                        : Math.Round(pocketDebit / paymentRate, 4, MidpointRounding.AwayFromZero);
                }

                if (pocketDebit <= 0m || lineUsd <= 0m)
                {
                    throw new ArgumentException("El monto aplicado desde Saldo a Favor debe ser mayor a cero.");
                }

                resolved.Add(new ResolvedCreditTenderInput(
                    PaymentMethodId: null,
                    PaymentMethod: null,
                    CustomerCreditCurrency: iso,
                    AmountUsd: lineUsd,
                    ExplicitLocalAmount: explicitLocal,
                    PocketDebitAmount: pocketDebit,
                    ReferenceNumber: PaymentReferenceRules.Normalize(line.ReferenceNumber)));
            }
            else
            {
                int methodId = line.PaymentMethodId ?? 0;
                if (!methodsById.TryGetValue(methodId, out var paymentMethod) || !paymentMethod.IsActive)
                {
                    throw new ArgumentException($"Método de pago inválido o inactivo: PaymentMethodId={methodId}. Verifique la configuración de métodos de pago.");
                }

                EnsurePaymentMethodCurrencyMatchesProfile(monetaryProfile, paymentMethod);
                string? normalizedReference = PaymentValidationHelper.NormalizeAndValidateReference(paymentMethod, line.ReferenceNumber);

                if (line.AmountUSD < 0m || line.AmountLocal < 0m || (line.AmountUSD > 0m && line.AmountLocal > 0m))
                {
                    ResolveConsistentPaymentAmounts(line.AmountUSD, line.AmountLocal, paymentRate);
                }

                decimal lineUsd = line.AmountUSD > 0m
                    ? Math.Round(line.AmountUSD, 4, MidpointRounding.AwayFromZero)
                    : Math.Round(line.AmountLocal / paymentRate, 4, MidpointRounding.AwayFromZero);

                decimal? explicitLocal = line.AmountLocal > 0m
                    ? Math.Round(line.AmountLocal, 2, MidpointRounding.AwayFromZero)
                    : null;

                if (lineUsd <= 0m)
                {
                    throw new ArgumentException("El monto del abono debe ser mayor a cero (USD).");
                }

                // Multi-leg Change (S1): local cash accepts 2-decimal amounts (no integer-only rule).
                resolved.Add(new ResolvedCreditTenderInput(
                    PaymentMethodId: paymentMethod.Id,
                    PaymentMethod: paymentMethod,
                    CustomerCreditCurrency: null,
                    AmountUsd: lineUsd,
                    ExplicitLocalAmount: explicitLocal,
                    PocketDebitAmount: null,
                    ReferenceNumber: normalizedReference));
            }
        }

        return resolved;
    }

    private async Task<CreditPaymentResultDto?> FindExistingCreditPaymentAsync(CreditPaymentRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return null;
        }

        string idempotencyKey = request.IdempotencyKey.Trim();

        var existing = await _context.ReceivablePayments
            .AsNoTracking()
            .AsSplitQuery()
            .Include(payment => payment.PaymentMethod)
            .Include(payment => payment.CustomerCreditMovement)
            .Include(payment => payment.Allocations)
                .ThenInclude(allocation => allocation.Receivable)
                    .ThenInclude(receivable => receivable!.Sale)
            .FirstOrDefaultAsync(payment => payment.IdempotencyKey == idempotencyKey, cancellationToken);

        if (existing == null)
        {
            return null;
        }

        if (existing.CustomerId != request.CustomerId)
        {
            throw new InvalidOperationException($"La clave de idempotencia '{idempotencyKey}' ya fue utilizada en un abono de otro cliente.");
        }

        if (!existing.BatchId.HasValue)
        {
            return MapCreditPaymentResult(existing, isReplay: true);
        }

        var siblings = await _context.ReceivablePayments
            .AsNoTracking()
            .AsSplitQuery()
            .Include(payment => payment.PaymentMethod)
            .Include(payment => payment.CustomerCreditMovement)
            .Include(payment => payment.Allocations)
                .ThenInclude(allocation => allocation.Receivable)
                    .ThenInclude(receivable => receivable!.Sale)
            .Where(payment => payment.BatchId == existing.BatchId.Value)
            .OrderBy(payment => payment.Id)
            .ToListAsync(cancellationToken);

        return MapBatchCreditPaymentResult(siblings, isReplay: true);
    }

    private async Task<List<Receivable>> LoadCreditPaymentReceivablesAsync(CreditPaymentRequest request, CancellationToken cancellationToken)
    {
        var openStatuses = new[] { ReceivableStatus.Vigente, ReceivableStatus.Parcial, ReceivableStatus.Vencida };

        var query = _context.Receivables
            .Include(receivable => receivable.Sale)
            .Where(receivable => receivable.CustomerId == request.CustomerId
                && openStatuses.Contains(receivable.Status)
                && receivable.BalanceUSD > CreditService.BalanceToleranceUsd);

        if (request.ReceivableIds is { Count: > 0 })
        {
            var receivableIds = request.ReceivableIds;
            if (receivableIds.Distinct().Count() != receivableIds.Count)
            {
                throw new ArgumentException("La imputación explícita del abono contiene cuentas por cobrar repetidas.");
            }

            var selected = await query
                .Where(receivable => receivableIds.Contains(receivable.Id))
                .ToListAsync(cancellationToken);

            if (selected.Count != receivableIds.Count)
            {
                throw new ArgumentException("La imputación explícita del abono incluye cuentas por cobrar que no existen, no pertenecen al cliente o no están abiertas con saldo pendiente.");
            }

            var byId = selected.ToDictionary(receivable => receivable.Id);
            return receivableIds.Select(id => byId[id]).ToList();
        }

        return await query
            .OrderBy(receivable => receivable.DueDateUtc)
            .ThenBy(receivable => receivable.IssuedAtUtc)
            .ThenBy(receivable => receivable.Id)
            .ToListAsync(cancellationToken);
    }

    private async Task<decimal> ResolveCreditPaymentRateAsync(
        MonetaryProfileSnapshot profile,
        CancellationToken cancellationToken)
    {
        if (string.Equals(profile.MonetaryMode, "Single", StringComparison.Ordinal))
        {
            return 1m;
        }

        var secondary = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode);
        if (secondary is not null && !string.Equals(secondary, "VES", StringComparison.Ordinal))
        {
            if (_currencyRateService is null)
            {
                throw new InvalidOperationException(
                    $"No hay servicio de tasas manuales configurado para el par USD/{secondary} para registrar el abono.");
            }

            var quote = await _currencyRateService.GetRateAsync("USD", secondary, null, cancellationToken);
            decimal manualRate = PricingCalculator.RoundExchangeRate(quote.Rate, PricingCalculator.ManualRateDecimals);
            if (manualRate <= 0m)
            {
                throw new InvalidOperationException(
                    $"La tasa manual del par USD/{secondary} no es válida para registrar el abono.");
            }

            return manualRate;
        }

        decimal officialRate;
        try
        {
            officialRate = await _inventoryService.GetTodayExchangeRateAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[SalesService] Error obteniendo la tasa BCV del día para el abono CxC.");
            throw new InvalidOperationException("No se pudo obtener la tasa BCV del día para registrar el abono. Verifique la tasa del día e intente nuevamente.");
        }

        if (officialRate <= 0m)
        {
            throw new InvalidOperationException("No se puede registrar el abono: no existe una tasa BCV registrada para hoy. Registre la tasa del día antes de cobrar.");
        }

        return PricingCalculator.RoundExchangeRateCeiling(officialRate);
    }

    private static CreditPaymentResultDto MapCreditPaymentResult(ReceivablePayment payment, bool isReplay)
    {
        return new CreditPaymentResultDto
        {
            PaymentId = payment.Id,
            CustomerId = payment.CustomerId,
            AmountUSD = payment.AmountUSD,
            AmountBsS = payment.AmountBsS,
            PaymentRate = payment.PaymentRate,
            FxDifferenceBsS = payment.FxDifferenceBsS,
            ReceivedAtUtc = payment.ReceivedAtUtc,
            ReceivedByUserId = payment.ReceivedByUserId,
            CashTransactionId = payment.CashTransactionId,
            PaymentMethodId = payment.PaymentMethodId,
            ReferenceNumber = payment.ReferenceNumber,
            CustomerCreditMovementId = payment.CustomerCreditMovementId,
            CustomerCreditCurrency = payment.CustomerCreditMovement?.Currency,
            IsReplay = isReplay,
            Allocations = payment.Allocations.Select(allocation => new CreditPaymentAllocationResultDto
            {
                ReceivableId = allocation.ReceivableId,
                SaleId = allocation.Receivable?.SaleId ?? 0,
                InvoiceNumber = allocation.Receivable?.Sale?.InvoiceNumber,
                AmountUSD = allocation.AmountUSD,
                AmountBsS = allocation.AmountBsS,
                FxDifferenceBsS = allocation.FxDifferenceBsS,
                BalanceAfterUSD = allocation.Receivable?.BalanceUSD ?? 0m,
                Status = allocation.Receivable?.Status ?? ReceivableStatus.Pagada
            }).ToList()
        };
    }

    private static CreditPaymentResultDto MapBatchCreditPaymentResult(
        IReadOnlyList<ReceivablePayment> payments,
        bool isReplay)
    {
        var primary = payments[0];
        var tenders = payments.Select(p =>
        {
            string cur = p.CustomerCreditMovement?.Currency
                ?? (p.PaymentMethod != null ? ResolvePaymentMethodCurrency(p.PaymentMethod) : "USD");
            string methodName = p.PaymentMethod?.Name
                ?? (p.CustomerCreditMovementId.HasValue
                    ? $"Saldo a Favor ({(string.Equals(cur, "VES", StringComparison.OrdinalIgnoreCase) ? "Bs.S" : cur)})"
                    : "Método");
            return new CreditPaymentTenderResultDto
            {
                PaymentId = p.Id,
                PaymentMethodId = p.PaymentMethodId,
                MethodName = methodName,
                CurrencyCode = cur,
                AmountUSD = p.AmountUSD,
                AmountBsS = p.AmountBsS,
                ReferenceNumber = p.ReferenceNumber,
                CustomerCreditMovementId = p.CustomerCreditMovementId
            };
        }).ToList();

        var mergedAllocations = payments
            .SelectMany(p => p.Allocations)
            .GroupBy(a => a.ReceivableId)
            .Select(g =>
            {
                var last = g.OrderBy(a => a.Id).Last();
                return new CreditPaymentAllocationResultDto
                {
                    ReceivableId = g.Key,
                    SaleId = last.Receivable?.SaleId ?? 0,
                    InvoiceNumber = last.Receivable?.Sale?.InvoiceNumber,
                    AmountUSD = Math.Round(g.Sum(x => x.AmountUSD), 4, MidpointRounding.AwayFromZero),
                    AmountBsS = g.Sum(x => x.AmountBsS),
                    FxDifferenceBsS = g.Sum(x => x.FxDifferenceBsS),
                    BalanceAfterUSD = last.Receivable?.BalanceUSD ?? 0m,
                    Status = last.Receivable?.Status ?? ReceivableStatus.Pagada
                };
            })
            .ToList();

        return new CreditPaymentResultDto
        {
            PaymentId = primary.Id,
            CustomerId = primary.CustomerId,
            AmountUSD = Math.Round(payments.Sum(p => p.AmountUSD), 4, MidpointRounding.AwayFromZero),
            AmountBsS = payments.Sum(p => p.AmountBsS),
            PaymentRate = primary.PaymentRate,
            FxDifferenceBsS = payments.Sum(p => p.FxDifferenceBsS),
            ReceivedAtUtc = primary.ReceivedAtUtc,
            ReceivedByUserId = primary.ReceivedByUserId,
            CashTransactionId = primary.CashTransactionId,
            PaymentMethodId = primary.PaymentMethodId,
            ReferenceNumber = primary.ReferenceNumber,
            CustomerCreditMovementId = primary.CustomerCreditMovementId,
            CustomerCreditCurrency = primary.CustomerCreditMovement?.Currency,
            IsReplay = isReplay,
            Allocations = mergedAllocations,
            Tenders = tenders
        };
    }

    private static CreditPaymentResultDto BuildAggregatedCreditPaymentResult(
        IReadOnlyList<(ReceivablePayment Entity, IReadOnlyList<int> MovementIds, string MethodName, string CurrencyCode)> created,
        bool isReplay)
    {
        if (created.Count == 1)
        {
            var single = MapCreditPaymentResult(created[0].Entity, isReplay);
            single.CustomerCreditCurrency = created[0].CurrencyCode;
            return single;
        }

        var entities = created.Select(x => x.Entity).ToList();
        return MapBatchCreditPaymentResult(entities, isReplay);
    }

    private static CreditPaymentResultDto MapVoidedPaymentsResult(IReadOnlyList<ReceivablePayment> payments)
        => payments.Count == 1
            ? MapCreditPaymentResult(payments[0], isReplay: false)
            : MapBatchCreditPaymentResult(payments, isReplay: false);
}
