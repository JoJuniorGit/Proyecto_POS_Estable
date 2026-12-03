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

    public async Task<SaleDto> HoldSaleAsync(int saleId, HoldSaleRequestDto request, string? idempotencyKey = null, byte[]? idempotencyPayloadHash = null, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default)
    {
        var sale = await GetSaleEntityAsync(saleId);
        EnsureHoldClaimAccess(sale, actingUserId);
        if (sale.Status != SaleStatus.Pending && sale.Status != SaleStatus.OnHold)
            throw new InvalidOperationException("Solo se pueden poner en espera ventas pendientes o abiertas.");

        // 8.211-T3c3b2 (S7): Single hold support is deferred; reject before any hold mutation.
        var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
        EnsureSupportedCheckoutMonetaryProfile(monetaryProfile, allowSingle: false);

        var customer = await _context.Customers.FindAsync(new object[] { request.CustomerId }, cancellationToken);
        if (customer == null) throw new KeyNotFoundException($"Cliente con ID {request.CustomerId} no encontrado.");
        if (!customer.IsActive)
            throw new InvalidOperationException("No se puede asignar un cliente inactivo a la venta.");
        
        if (customer.IsDefault || customer.CedulaOrRif == "V-00000000")
            throw new ArgumentException("Las ventas en espera requieren un cliente real identificable. Asigne un cliente distinto al Consumidor Final.");

        // 8.6-B3: La tasa del HOLD se ancla a la tasa BCV del día (misma política que CompleteSale).
        decimal anchoredHoldRate = await ResolveAnchoredRateAsync(request.ExchangeRate, contextLabel: "HoldSale", referenceId: sale.Id);
        sale.AppliedRate = RoundSnapshotRate(anchoredHoldRate, monetaryProfile);
        await RecalculateTotalAsync(
            sale,
            cancellationToken: cancellationToken,
            calculationRate: ResolveCalculationRate(anchoredHoldRate, monetaryProfile));

        var paymentsToProcess = new List<AddPaymentRequestDto>();
        if (request.InitialPayment != null) paymentsToProcess.Add(request.InitialPayment);
        if (request.InitialPayments != null && request.InitialPayments.Any()) paymentsToProcess.AddRange(request.InitialPayments);

        var preparedInitialEntries = new List<(SalePayment Payment, CashTransaction? CashTx)>();
        var preparedCustomerCreditPayments = new List<(AddPaymentRequestDto Request, decimal Rate, decimal AmountUsd, decimal AmountBsS)>();
        if (paymentsToProcess.Any())
        {
            string localCurrencyCode = ResolveLocalCurrencyCode(monetaryProfile);
            var pMethodIds = paymentsToProcess
                .Where(p => string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
                .Select(p => p.PaymentMethodId)
                .Distinct()
                .ToList();
            var pMethodsDict = pMethodIds.Count > 0
                ? await _context.PaymentMethods
                    .AsNoTracking()
                    .IgnoreQueryFilters()
                    .Where(pm => pMethodIds.Contains(pm.Id))
                    .ToDictionaryAsync(pm => pm.Id, cancellationToken)
                : new Dictionary<int, PaymentMethod>();
            bool hasConfiguredPaymentMethods = pMethodsDict.Count > 0 || await _context.PaymentMethods.AsNoTracking().IgnoreQueryFilters().AnyAsync(cancellationToken);

            var feeRuleContexts = pMethodIds.Count > 0
                ? await PaymentMethodFeeResolver.LoadRuleContextsAsync(
                    _context,
                    pMethodIds,
                    DateTime.UtcNow,
                    cancellationToken)
                : new Dictionary<int, PaymentMethodFeeRuleContext>();

            foreach (var payment in paymentsToProcess)
            {
                if (payment.AmountUSD < 0m || payment.AmountBsS < 0m)
                {
                    throw new ArgumentException($"La validación del abono (PaymentMethodId={payment.PaymentMethodId}) rechaza montos negativos.");
                }

                decimal rate = payment.ExchangeRate > 0
                    ? await ResolveAnchoredRateAsync(payment.ExchangeRate, contextLabel: "HoldSaleInitialPayment", referenceId: sale.Id)
                    : anchoredHoldRate;
                decimal amountUsd = payment.AmountUSD > 0 
                    ? Math.Round(payment.AmountUSD, 2, MidpointRounding.AwayFromZero) 
                    : (rate > 0 ? Math.Round(payment.AmountBsS / rate, 2, MidpointRounding.AwayFromZero) : 0m);

                var (resolvedAmountUsd, resolvedAmountBsS) = ResolveConsistentPaymentAmounts(amountUsd, payment.AmountBsS, rate);

                if (!string.IsNullOrWhiteSpace(payment.CustomerCreditCurrency))
                {
                    if (_customerCreditService == null)
                    {
                        throw new InvalidOperationException("El servicio de saldo a favor no está configurado en esta instancia.");
                    }

                    if (resolvedAmountUsd <= 0m && resolvedAmountBsS <= 0m)
                    {
                        continue;
                    }

                    preparedCustomerCreditPayments.Add((payment, rate, resolvedAmountUsd, resolvedAmountBsS));
                    continue;
                }

                pMethodsDict.TryGetValue(payment.PaymentMethodId, out var pMethodForValidation);
                if (hasConfiguredPaymentMethods && (pMethodForValidation == null || !pMethodForValidation.IsActive || pMethodForValidation.IsDeleted))
                {
                    throw new ArgumentException($"Método de pago inválido o inactivo: PaymentMethodId={payment.PaymentMethodId}. Verifique la configuración de métodos de pago.");
                }

                if (pMethodForValidation != null)
                {
                    EnsurePaymentMethodCurrencyMatchesProfile(monetaryProfile, pMethodForValidation);
                }

                if (pMethodForValidation != null
                    && pMethodForValidation.IsCash
                    && !AllowsFractionalLocalCash(monetaryProfile)
                    && resolvedAmountBsS % 1 != 0)
                {
                    throw new ArgumentException("El método de pago en efectivo solo acepta montos enteros.");
                }

                var currencyCode = ResolvePaymentMethodCurrency(pMethodForValidation);
                var initialPaymentEntity = new SalePayment
                {
                    SaleId = sale.Id,
                    PaymentMethodId = payment.PaymentMethodId,
                    Amount = Math.Round(resolvedAmountUsd, 2, MidpointRounding.AwayFromZero),
                    AmountBsS = Math.Round(resolvedAmountBsS, 2, MidpointRounding.AwayFromZero),
                    ExchangeRate = rate,
                    ReferenceNumber = payment.ReferenceNumber,
                    CreatedAt = DateTime.UtcNow,
                    CurrencyCode = currencyCode,
                    OriginalAmount = ResolveOriginalAmount(resolvedAmountUsd, resolvedAmountBsS, currencyCode)
                };

                var feeSnapshot = feeRuleContexts.TryGetValue(payment.PaymentMethodId, out var feeRuleContext)
                    ? PaymentMethodFeeResolver.ComputeSnapshot(
                        feeRuleContext,
                        resolvedAmountUsd,
                        resolvedAmountBsS,
                        rate,
                        localCurrencyCode)
                    : PaymentMethodFeeSnapshot.None;
                initialPaymentEntity.ApplyFeeSnapshot(feeSnapshot);

                sale.Payments.Add(initialPaymentEntity);

                CashTransaction? initialCashTx = null;
                if (resolvedAmountUsd > 0 && pMethodForValidation != null && pMethodForValidation.IsCash && _cashDrawerService != null)
                {
                    var activeSession = await _cashDrawerService.GetOrCreateActiveSessionAsync(rate);
                    if (activeSession != null)
                    {
                        initialCashTx = new CashTransaction
                        {
                            SessionId = activeSession.Id,
                            Type = CashTransactionType.Income,
                            Source = CashTransactionSource.SalePayment,
                            AmountUsd = resolvedAmountUsd,
                            ExchangeRate = rate,
                            AmountLocal = Math.Round(resolvedAmountBsS, 2, MidpointRounding.AwayFromZero),
                            IsPhysicalCash = true,
                            Description = $"Abono Inicial Venta #{sale.Id}",
                            TransactionTime = DateTime.UtcNow,
                            SaleId = sale.Id,
                            PaymentMethodId = payment.PaymentMethodId,
                            CurrencyCode = currencyCode
                        };
                        _context.CashTransactions.Add(initialCashTx);
                    }
                }

                preparedInitialEntries.Add((initialPaymentEntity, initialCashTx));
            }
        }

        decimal totalPaidUsd = Math.Round(sale.Payments.Sum(p => p.Amount) + preparedCustomerCreditPayments.Sum(p => p.AmountUsd), 2, MidpointRounding.AwayFromZero);
        decimal remainingBalanceUsd = Math.Round(sale.TotalUSD - totalPaidUsd, 2, MidpointRounding.AwayFromZero);
        decimal commercialPaidUsd = Math.Round(sale.Payments.Where(p => p.CustomerCreditMovementId == null).Sum(p => p.Amount), 2, MidpointRounding.AwayFromZero);
        decimal commercialPaidBsS = PricingCalculator.RoundToDigital(sale.Payments.Where(p => p.CustomerCreditMovementId == null).Sum(p => p.AmountBsS));
        decimal totalPaidBsS = PricingCalculator.RoundToDigital(sale.Payments.Sum(p => p.AmountBsS) + preparedCustomerCreditPayments.Sum(p => p.AmountBsS));
        decimal remainingBalanceBsS = PricingCalculator.RoundToDigital(sale.TotalBsS - totalPaidBsS);

        if (preparedCustomerCreditPayments.Count > 0
            && ((remainingBalanceBsS < -0.05m * anchoredHoldRate && Math.Abs(remainingBalanceBsS) > commercialPaidBsS + 0.05m * anchoredHoldRate)
                || (remainingBalanceUsd < -0.05m && Math.Abs(remainingBalanceUsd) > commercialPaidUsd + 0.05m)))
        {
            throw new ArgumentException("El monto aplicado desde Saldo a Favor no puede exceder el total por pagar de la venta.");
        }

        sale.CustomerId = customer.Id;
        sale.CustomerName = customer.Name;
        sale.CustomerCedula = customer.CedulaOrRif;

        if (totalPaidUsd > 0 && sale.TotalUSD > 0 && remainingBalanceUsd <= 0.05m && totalPaidUsd >= (sale.TotalUSD - 0.05m))
        {
            // Se cubrió el 100% mediante los pagos iniciales -> Completar y generar factura
            // 8.211-T3a (S6): este camino completa la venta sin pasar por CompleteSaleCoreAsync,
            // por lo que captura el snapshot monetario una sola vez antes de la transacción.
            // 8.9-B4: caminar TODA la operación bajo execution strategy para que un fallo
            // transitorio reintente el bloque completo (sales + inventory enrollado) y no
            // quede una escritura a medias entre las dos bases.
            int holdRetryAttempt = 0;
            await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
            {
            if (holdRetryAttempt++ > 0)
            {
                _context.ChangeTracker.Clear();
                sale = await GetSaleEntityAsync(saleId);
                sale.AppliedRate = RoundSnapshotRate(anchoredHoldRate, monetaryProfile);
                sale.CustomerId = customer.Id;
                sale.CustomerName = customer.Name;
                sale.CustomerCedula = customer.CedulaOrRif;
                await RecalculateTotalAsync(
                    sale,
                    cancellationToken: cancellationToken,
                    calculationRate: ResolveCalculationRate(anchoredHoldRate, monetaryProfile));
                ReattachPreparedInitialEntries(sale, preparedInitialEntries);
            }
            IDbContextTransaction? txn = null;
            if (_context.Database.ProviderName != null && !_context.Database.ProviderName.Contains("InMemory"))
            {
                txn = await _context.Database.BeginTransactionAsync(cancellationToken);
                if (txn != null && _inventoryService != null)
                {
                    var rawDbTx = txn.GetDbTransaction();
                    await _inventoryService.EnrollInTransactionAsync(rawDbTx, cancellationToken);
                }
            }
            try
            {
                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 2, sale.Id }, cancellationToken);
                    var currentDbStatus = await _context.Sales
                        .AsNoTracking()
                        .Where(s => s.Id == sale.Id)
                        .Select(s => (SaleStatus?)s.Status)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (currentDbStatus != SaleStatus.Pending && currentDbStatus != SaleStatus.OnHold)
                    {
                        throw new InvalidOperationException("La venta ya fue completada o modificada por otra operación.");
                    }
                }

                sale.InvoiceNumber = await InvoiceNumberGenerator.GenerateNextAsync(_context, cancellationToken);
                sale.Status = SaleStatus.Completed;
                sale.Date = DateTime.UtcNow;
                sale.FinalPaidAmountBsS = sale.Payments.Sum(p => p.AmountBsS);
                // 8.211-T3c2 (S6): snapshots aditivos de importes con los totales ya definitivos.
                // El bloque corre en el intento inicial y en el retry, por lo que ambos terminan
                // con los tres campos fijados antes de SaveChanges.
                sale.PrimaryAmount = sale.TotalUSD;
                sale.SecondaryAmount = sale.TotalBsS;
                // 8.211-T3c3c2 (S4): la fuente de tasa sigue el régimen (Bcv en USD/VES, Manual en
                // el resto de Dual, Identity en Single — hoy inalcanzable por el guard de hold).
                sale.AppliedRateSource = ResolveAppliedRateSource(monetaryProfile);
                sale.PrimaryCurrencyCode = monetaryProfile.PrimaryCurrencyCode;
                sale.SecondaryCurrencyCode = monetaryProfile.SecondaryCurrencyCode;
                sale.MonetaryMode = monetaryProfile.MonetaryMode;
                // Paso 14 (S4/S9): este camino completa la venta sin pasar por CompleteSaleCoreAsync,
                // por lo que materializa el costo local con la misma tasa snapshot de la venta.
                ApplyLocalCostSnapshots(sale);
                ClearHoldClaim(sale);

                // Synchronous stock deduction
                if (_inventoryService != null && sale.Items != null)
                {
                    var productIds = sale.Items.Select(i => i.ProductId).Distinct().ToList();
                    var productsDict = new Dictionary<int, SaleProductInfoDto>();
                    var fetched = await _inventoryService.GetSaleProductsByIdsAsync(productIds, cancellationToken);
                    if (fetched != null && fetched.Count > 0)
                    {
                        productsDict = fetched.ToDictionary(p => p.Id);
                    }

                    var stockDeductions = new List<StockDeductionRequest>();
                    foreach (var item in sale.Items)
                    {
                        if (productsDict.TryGetValue(item.ProductId, out var product) && product.IsCashAdvance)
                        {
                            continue;
                        }

                        stockDeductions.Add(new StockDeductionRequest(
                            item.ProductId,
                            -item.Quantity,
                            $"Sale #{sale.InvoiceNumber.Value}",
                            sale.Id));
                    }

                    if (stockDeductions.Count > 0)
                    {
                        var allowNegativeStock = await IsAllowNegativeStockEnabledAsync();
                        await _inventoryService.UpdateStockBatchAsync(
                            stockDeductions,
                            allowNegativeStock: allowNegativeStock,
                            cancellationToken: cancellationToken);
                    }
                }

                // Outbox message
                _context.OutboxMessages.Add(new OutboxMessage
                {
                    Id = Guid.NewGuid(),
                    EventType = "SaleCompleted",
                    Payload = JsonSerializer.Serialize(new
                    {
                        SaleId = sale.Id,
                        InvoiceNumber = sale.InvoiceNumber.Value,
                        Date = sale.Date,
                        TotalUSD = sale.TotalUSD,
                        TotalBsS = sale.TotalBsS,
                        CashierId = sale.CashierId
                    }),
                    CreatedAtUtc = DateTime.UtcNow,
                    NextRetryUtc = DateTime.UtcNow,
                    Status = "Pending"
                });

                if (preparedCustomerCreditPayments.Count > 0)
                {
                    if (_context.Database.IsNpgsql())
                    {
                        await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 3, customer.Id }, cancellationToken);
                    }

                    foreach (var (creditReq, creditRate, creditUsd, creditBsS) in preparedCustomerCreditPayments)
                    {
                        var normalizedIso = Core.Common.CurrencyCodeNormalizer.NormalizeToIso(creditReq.CustomerCreditCurrency)
                            ?? creditReq.CustomerCreditCurrency!.Trim().ToUpperInvariant();
                        bool isUsdPocket = string.Equals(normalizedIso, "USD", StringComparison.OrdinalIgnoreCase);
                        decimal pocketDebit = isUsdPocket
                            ? Math.Round(creditUsd, 2, MidpointRounding.AwayFromZero)
                            : Math.Round(creditBsS, 2, MidpointRounding.AwayFromZero);

                        var debit = await _customerCreditService!.DebitPocketInTransactionAsync(
                            customer.Id,
                            creditReq.CustomerCreditCurrency!,
                            pocketDebit,
                            CustomerCreditMovementType.PosConsumption,
                            creditRate,
                            actingUserId ?? sale.CashierId ?? 1,
                            relatedSaleId: sale.Id,
                            reason: $"Abono Inicial Pedido #{sale.Id}",
                            cancellationToken: cancellationToken);

                        string creditCurrencyCode = string.Equals(debit.CanonicalCurrency, "VES", StringComparison.OrdinalIgnoreCase)
                            ? "Bs.S"
                            : debit.CanonicalCurrency;

                        var creditPaymentEntity = new SalePayment
                        {
                            SaleId = sale.Id,
                            PaymentMethodId = null,
                            CustomerCreditMovementId = debit.PrimaryMovementId,
                            Amount = Math.Round(creditUsd, 2, MidpointRounding.AwayFromZero),
                            AmountBsS = Math.Round(creditBsS, 2, MidpointRounding.AwayFromZero),
                            ExchangeRate = creditRate,
                            ReferenceNumber = creditReq.ReferenceNumber,
                            CreatedAt = DateTime.UtcNow,
                            CurrencyCode = creditCurrencyCode,
                            OriginalAmount = pocketDebit
                        };
                        creditPaymentEntity.ApplyFeeSnapshot(PaymentMethodFeeSnapshot.None);
                        sale.Payments.Add(creditPaymentEntity);
                    }

                    sale.FinalPaidAmountBsS = sale.Payments.Sum(p => p.AmountBsS);
                }

                // 8.202-H1 (S2): el abono inicial en efectivo se preparó como entidad tracked antes
                // de abrir la transacción. Se revalida su sesión bajo el lock antes de persistirlo.
                int? lockedSessionId = null;
                if (_cashDrawerService != null)
                {
                    int? initialCashSessionId = preparedInitialEntries
                        .Where(entry => entry.CashTx != null)
                        .Select(entry => (int?)entry.CashTx!.SessionId)
                        .FirstOrDefault();
                    if (initialCashSessionId.HasValue)
                    {
                        await _cashDrawerService.LockOpenSessionForWriteAsync(initialCashSessionId.Value, cancellationToken);
                        lockedSessionId = initialCashSessionId.Value;
                    }
                }

                if (_cashDrawerService != null && remainingBalanceUsd < -0.05m)
                {
                    decimal changeUsd = Math.Abs(remainingBalanceUsd);
                    if (changeUsd > 100m && changeUsd > sale.TotalUSD)
                    {
                        throw new ArgumentException($"El sobrepago o vuelto requerido (${changeUsd:F2} USD) excede los límites operacionales de seguridad.");
                    }

                    decimal changeBsS = Math.Round(changeUsd * anchoredHoldRate, 2, MidpointRounding.AwayFromZero);
                    string localDrawerCurrency = ResolveLocalDrawerCurrency(monetaryProfile);

                    var paidMethodIds = sale.Payments
                        .Where(p => p.PaymentMethodId.HasValue)
                        .Select(p => p.PaymentMethodId!.Value)
                        .Distinct()
                        .ToList();
                    var paidMethods = paidMethodIds.Count > 0
                        ? await _context.PaymentMethods
                            .AsNoTracking()
                            .Where(pm => paidMethodIds.Contains(pm.Id))
                            .ToDictionaryAsync(pm => pm.Id, cancellationToken)
                        : new Dictionary<int, PaymentMethod>();
                    int? cashMethodId = null;
                    foreach (var paymentMethodId in paidMethodIds)
                    {
                        if (paidMethods.TryGetValue(paymentMethodId, out var pm)
                            && pm.IsCash
                            && string.Equals(
                                PaymentMethodCurrencyResolver.ResolveStoredOrName(pm.Currency, pm.Name),
                                localDrawerCurrency,
                                StringComparison.Ordinal))
                        {
                            cashMethodId = paymentMethodId;
                            break;
                        }
                    }

                    var changeSession = await _cashDrawerService.GetOrCreateActiveSessionAsync(anchoredHoldRate, cancellationToken);
                    if (lockedSessionId != changeSession.Id)
                    {
                        await _cashDrawerService.LockOpenSessionForWriteAsync(changeSession.Id, cancellationToken);
                    }

                    decimal pendingCashIncomeBsS = _context.CashTransactions.Local
                        .Where(t => t.SessionId == changeSession.Id
                                 && t.Type == CashTransactionType.Income
                                 && t.Source == CashTransactionSource.SalePayment
                                 && t.IsPhysicalCash
                                 && t.PaymentMethodId.HasValue
                                 && paidMethods.TryGetValue(t.PaymentMethodId.Value, out var localCashMethod)
                                 && localCashMethod.IsCash
                                 && string.Equals(
                                     PaymentMethodCurrencyResolver.ResolveStoredOrName(localCashMethod.Currency, localCashMethod.Name),
                                     localDrawerCurrency,
                                     StringComparison.Ordinal))
                        .Sum(t => t.AmountLocal);

                    await _cashDrawerService.RecordSaleChangeAsync(
                        changeSession.Id,
                        changeUsd,
                        changeBsS,
                        anchoredHoldRate,
                        $"Vuelto Pedido #{sale.Id}",
                        sale.Id,
                        cashMethodId,
                        pendingCashIncomeBsS,
                        cancellationToken);
                }

                await _context.SaveChangesAsync(cancellationToken);

                if (!string.IsNullOrWhiteSpace(idempotencyKey) && idempotencyPayloadHash != null)
                {
                    RegisterIdempotencyRecord(idempotencyKey, idempotencyPayloadHash, $"/api/sales/{saleId}/hold", System.Text.Json.JsonSerializer.Serialize(MapToDto(sale)), actingUserId);
                    await _context.SaveChangesAsync(cancellationToken);
                }

                if (txn != null)
                {
                    await txn.CommitAsync(cancellationToken);
                    // 8.7-B7: devolver al InventoryDbContext su conexión propia tras el commit.
                    if (_inventoryService != null)
                    {
                        await _inventoryService.DetachFromTransactionAsync(cancellationToken);
                    }
                }
            }
            catch (Exception ex)
            {
                if (txn != null)
                {
                    await txn.RollbackAsync(cancellationToken);
                    if (_inventoryService != null)
                    {
                        await _inventoryService.DetachFromTransactionAsync(cancellationToken);
                    }
                }
                _logger?.LogError(ex, "[SalesService] Error al completar venta en espera #{SaleId} al 100%. Transacción revertida.", saleId);
                throw;
            }
            finally
            {
                txn?.Dispose();
            }

            try
            {
                var itemsSnapshot = sale.Items.Select(i => new SaleItemSnapshot(i.ProductId, i.Quantity)).ToList();
                var saleMadeEvent = new SaleMadeEvent(sale.Id, sale.Date, itemsSnapshot, sale.InvoiceNumber.Value);
                await _mediator.Publish(saleMadeEvent, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[SalesService] Publicación secundaria de SaleMadeEvent falló para Venta #{SaleId}, pero está respaldada en Outbox.", sale.Id);
            }
            }, cancellationToken);
        }
        else
        {
            int holdPartialRetryAttempt = 0;
            int? initialCashSessionId = preparedInitialEntries
                .Where(entry => entry.CashTx != null)
                .Select(entry => (int?)entry.CashTx!.SessionId)
                .FirstOrDefault();

            await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
            {
                if (holdPartialRetryAttempt++ > 0)
                {
                    _context.ChangeTracker.Clear();
                    sale = await GetSaleEntityAsync(saleId);
                    sale.AppliedRate = RoundSnapshotRate(anchoredHoldRate, monetaryProfile);
                    sale.CustomerId = customer.Id;
                    sale.CustomerName = customer.Name;
                    sale.CustomerCedula = customer.CedulaOrRif;
                    await RecalculateTotalAsync(
                        sale,
                        cancellationToken: cancellationToken,
                        calculationRate: ResolveCalculationRate(anchoredHoldRate, monetaryProfile));
                    ReattachPreparedInitialEntries(sale, preparedInitialEntries);
                }

                ClearHoldClaim(sale);
                sale.Status = SaleStatus.OnHold;
                sale.DeliveryStatus = SaleDeliveryStatus.PendingPickup;

                await using var holdTxn = _context.Database.IsRelational()
                    ? await _context.Database.BeginTransactionAsync(cancellationToken)
                    : null;

                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 2, sale.Id }, cancellationToken);
                    var currentDbStatus = await _context.Sales
                        .AsNoTracking()
                        .Where(s => s.Id == sale.Id)
                        .Select(s => (SaleStatus?)s.Status)
                        .FirstOrDefaultAsync(cancellationToken);
                    if (currentDbStatus != SaleStatus.Pending && currentDbStatus != SaleStatus.OnHold)
                    {
                        throw new InvalidOperationException("La venta ya fue completada o modificada por otra operación.");
                    }

                    if (preparedCustomerCreditPayments.Count > 0)
                    {
                        await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 3, customer.Id }, cancellationToken);
                    }
                }

                if (_cashDrawerService != null && initialCashSessionId.HasValue)
                {
                    await _cashDrawerService.LockOpenSessionForWriteAsync(initialCashSessionId.Value, cancellationToken);
                }

                foreach (var (creditReq, creditRate, creditUsd, creditBsS) in preparedCustomerCreditPayments)
                {
                    var normalizedIso = Core.Common.CurrencyCodeNormalizer.NormalizeToIso(creditReq.CustomerCreditCurrency)
                        ?? creditReq.CustomerCreditCurrency!.Trim().ToUpperInvariant();
                    bool isUsdPocket = string.Equals(normalizedIso, "USD", StringComparison.OrdinalIgnoreCase);
                    decimal pocketDebit = isUsdPocket
                        ? Math.Round(creditUsd, 2, MidpointRounding.AwayFromZero)
                        : Math.Round(creditBsS, 2, MidpointRounding.AwayFromZero);

                    var debit = await _customerCreditService!.DebitPocketInTransactionAsync(
                        customer.Id,
                        creditReq.CustomerCreditCurrency!,
                        pocketDebit,
                        CustomerCreditMovementType.PosConsumption,
                        creditRate,
                        actingUserId ?? sale.CashierId ?? 1,
                        relatedSaleId: sale.Id,
                        reason: $"Abono Inicial Pedido #{sale.Id}",
                        cancellationToken: cancellationToken);

                    string creditCurrencyCode = string.Equals(debit.CanonicalCurrency, "VES", StringComparison.OrdinalIgnoreCase)
                        ? "Bs.S"
                        : debit.CanonicalCurrency;

                    var creditPaymentEntity = new SalePayment
                    {
                        SaleId = sale.Id,
                        PaymentMethodId = null,
                        CustomerCreditMovementId = debit.PrimaryMovementId,
                        Amount = Math.Round(creditUsd, 2, MidpointRounding.AwayFromZero),
                        AmountBsS = Math.Round(creditBsS, 2, MidpointRounding.AwayFromZero),
                        ExchangeRate = creditRate,
                        ReferenceNumber = creditReq.ReferenceNumber,
                        CreatedAt = DateTime.UtcNow,
                        CurrencyCode = creditCurrencyCode,
                        OriginalAmount = pocketDebit
                    };
                    creditPaymentEntity.ApplyFeeSnapshot(PaymentMethodFeeSnapshot.None);
                    sale.Payments.Add(creditPaymentEntity);
                }

                await _context.SaveChangesAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(idempotencyKey) && idempotencyPayloadHash != null)
                {
                    RegisterIdempotencyRecord(idempotencyKey, idempotencyPayloadHash, $"/api/sales/{saleId}/hold", System.Text.Json.JsonSerializer.Serialize(MapToDto(sale)), actingUserId);
                    await _context.SaveChangesAsync(cancellationToken);
                }

                if (holdTxn != null)
                {
                    await holdTxn.CommitAsync(cancellationToken);
                }
            }, cancellationToken);
        }

        await NotifyHoldOrdersChangedAsync();
        await PopulateItemsMetadataAsync(sale);
        return MapToDto(sale);
    }

    private void ReattachPreparedInitialEntries(
        Sale sale,
        IReadOnlyList<(SalePayment Payment, CashTransaction? CashTx)> preparedInitialEntries)
    {
        foreach (var (prepPayment, prepCashTx) in preparedInitialEntries)
        {
            var clonedPayment = new SalePayment
            {
                SaleId = sale.Id,
                PaymentMethodId = prepPayment.PaymentMethodId,
                Amount = prepPayment.Amount,
                AmountBsS = prepPayment.AmountBsS,
                ExchangeRate = prepPayment.ExchangeRate,
                ReferenceNumber = prepPayment.ReferenceNumber,
                CreatedAt = prepPayment.CreatedAt,
                CurrencyCode = prepPayment.CurrencyCode,
                OriginalAmount = prepPayment.OriginalAmount,
                // Paso 14 (S7): el reintento copia el snapshot congelado; nunca re-resuelve
                // la regla (una reconfiguracion concurrente no debe reescribir el cobro).
                PaymentMethodFeeRuleId = prepPayment.PaymentMethodFeeRuleId,
                FeeType = prepPayment.FeeType,
                FeePercentage = prepPayment.FeePercentage,
                FeeFixedAmount = prepPayment.FeeFixedAmount,
                FeeCurrencyCode = prepPayment.FeeCurrencyCode,
                FeeAmountUsd = prepPayment.FeeAmountUsd,
                FeeAmountLocal = prepPayment.FeeAmountLocal,
                FeeRate = prepPayment.FeeRate,
                FeeConfigured = prepPayment.FeeConfigured,
                FeeRuleEffectiveFromUtc = prepPayment.FeeRuleEffectiveFromUtc
            };
            sale.Payments.Add(clonedPayment);
            if (prepCashTx != null)
            {
                _context.CashTransactions.Add(new CashTransaction
                {
                    SessionId = prepCashTx.SessionId,
                    Type = prepCashTx.Type,
                    Source = prepCashTx.Source,
                    AmountUsd = prepCashTx.AmountUsd,
                    ExchangeRate = prepCashTx.ExchangeRate,
                    AmountLocal = prepCashTx.AmountLocal,
                    IsPhysicalCash = prepCashTx.IsPhysicalCash,
                    Description = prepCashTx.Description,
                    TransactionTime = prepCashTx.TransactionTime,
                    SaleId = sale.Id,
                    PaymentMethodId = prepCashTx.PaymentMethodId,
                    // 8.211-T3b3 (S6): el clon del retry conserva la moneda congelada.
                    CurrencyCode = prepCashTx.CurrencyCode
                });
            }
        }
    }

    public async Task<SaleDto> UpdateSaleItemsAsync(int saleId, UpdateSaleItemsRequestDto request, bool isPriceOverrideAuthorized = false, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default)
    {
        int updateRetryAttempt = 0;
        var updatedSale = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            if (updateRetryAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var txn = _context.Database.IsNpgsql()
                ? await _context.Database.BeginTransactionAsync(cancellationToken)
                : null;

            if (_context.Database.IsNpgsql())
            {
                await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 2, saleId }, cancellationToken);
            }

            var sale = await GetSaleEntityAsync(saleId);
            EnsureHoldClaimAccess(sale, actingUserId);
            if (sale.Status != SaleStatus.OnHold)
                throw new InvalidOperationException("Solo se pueden modificar productos en ventas que estén en estado en espera (OnHold).");

            // 8.211-T6-U4: the edit request carries the client's current quote. Resolve it with
            // the same anchor/snapshot/calculation split as HoldSaleAsync, so the manual pair's
            // 8dp calculation rate survives the 4dp AppliedRate snapshot.
            var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
            decimal? calculationRate = null;
            if (request?.ExchangeRate > 0m)
            {
                decimal anchoredRate = await ResolveAnchoredRateAsync(
                    request.ExchangeRate,
                    contextLabel: "UpdateSaleItems",
                    referenceId: sale.Id);
                sale.AppliedRate = RoundSnapshotRate(anchoredRate, monetaryProfile);
                calculationRate = ResolveCalculationRate(anchoredRate, monetaryProfile);
            }
            else if (UsesManualPairRate(monetaryProfile))
            {
                // 8.211-T6-U4: callers such as Web omit ExchangeRate; keep the 8dp calculation
                // quote while preserving the 4dp AppliedRate snapshot.
                calculationRate = await ResolveManualPairCalculationRateAsync(monetaryProfile, cancellationToken);
            }

            decimal totalPaidUsd = sale.Payments != null ? sale.Payments.Sum(p => p.Amount) : 0;
            // Calcular nuevo total USD a partir de la lista de ítems enviada
            decimal newTotalUsd = 0;
            var newItemsList = new List<SaleItem>();

            if (request?.Items != null && request.Items.Any())
            {
                var productIds = request.Items.Where(i => i.Quantity > 0m).Select(i => i.ProductId).Distinct().ToList();
                var productsDict = new Dictionary<int, SaleProductInfoDto>();
                if (_inventoryService != null && productIds.Any())
                {
                    var fetched = await _inventoryService.GetSaleProductsByIdsAsync(productIds, cancellationToken);
                    if (fetched != null && fetched.Count > 0)
                    {
                        productsDict = fetched.ToDictionary(p => p.Id);
                    }
                }

                foreach (var reqItem in request.Items)
                {
                    if (reqItem.Quantity <= 0m) continue;

                    productsDict.TryGetValue(reqItem.ProductId, out var product);
                    if (product == null || !product.IsActive)
                    {
                        throw new KeyNotFoundException($"El producto especificado (ID: {reqItem.ProductId}) no existe o está inactivo.");
                    }

                    if (product.IsGroupHeader)
                    {
                        throw new ArgumentException($"El producto '{product.Name}' es un grupo de variantes. Debe seleccionar una variante específica para la venta.");
                    }

                    decimal adjustedQty = ValidateAndAdjustQuantity(product, reqItem.Quantity);

                    string productName = product.Name;
                    decimal wholesalePrice = product.PriceWholesaleUSD > 0
                        ? product.PriceWholesaleUSD
                        : (product.PriceRetailUSD > 0 ? product.PriceRetailUSD : product.PriceUSD);
                    decimal retailPrice = product.PriceRetailUSD > 0 ? product.PriceRetailUSD : product.PriceUSD;
                    decimal minWholesaleQty = product.MinWholesaleQuantity > 0 ? product.MinWholesaleQuantity : 6m;
                    bool isWholesale = string.Equals(sale.PriceListType, "Wholesale", StringComparison.OrdinalIgnoreCase)
                        && product.HasWholesale
                        && adjustedQty >= minWholesaleQty;
                    decimal effectivePrice = isWholesale ? wholesalePrice : retailPrice;

                    // 8.149 (SEC-02): rechazo antes de la lógica de precio, con cualquier precio enviado.
                    if (product.IsCashAdvance)
                    {
                        throw new InvalidOperationException(CashAdvanceSaleItemRejectionMessage);
                    }

                    if (reqItem.UnitPrice > 0 && reqItem.UnitPrice != effectivePrice && !isPriceOverrideAuthorized)
                    {
                        throw new UnauthorizedAccessException($"Modificación de precio no autorizada para el producto '{productName}'. Se requiere autorización de Administrador o Supervisor.");
                    }

                    decimal unitPriceUsd = reqItem.UnitPrice > 0 ? reqItem.UnitPrice : effectivePrice;
                    decimal subtotalUsd = Math.Round(unitPriceUsd * adjustedQty, 2, MidpointRounding.AwayFromZero);
                    bool isCustomPrice = reqItem.UnitPrice > 0 && reqItem.UnitPrice != effectivePrice;

                    // 8.186-T7c (S4/S1): misma resolución y snapshot de regla que AddItemAsync — el
                    // override del artículo manda; sin él, el default global resuelto por el lector
                    // 8.184 (ExactMath ante ausencia/valor ilegible). Sin este snapshot la
                    // recalculación posterior degradaba la línea a la semántica canónica.
                    var effectiveCashRule = await ResolveEffectiveCashRuleAsync(product);

                    newTotalUsd += subtotalUsd;

                    newItemsList.Add(new SaleItem
                    {
                        SaleId = sale.Id,
                        ProductId = reqItem.ProductId,
                        ProductName = productName,
                        Quantity = adjustedQty,
                        UnitCostUSD = product.CostPriceUSD,
                        UnitPrice = unitPriceUsd,
                        Subtotal = subtotalUsd,
                        IsCustomPrice = isCustomPrice,
                        RoundingRuleCashBs = effectiveCashRule
                    });
                }
            }

            // 8.186-T7c (S4/S1): Bs.S efectivo de cada línea recreada con la MISMA política que
            // RecalculateTotalAsync/AddItemAsync (kernel único vía ApplyCashRoundingPolicy). El
            // toggle del piso se lee UNA vez por request y solo si hay alguna línea no-custom con
            // regla cash (default-safe, espejo de la recalculación); ExactMath y precios custom
            // conservan el techo canónico 8.104 byte-idéntico.
            bool neverRoundDown = true;
            if (newItemsList.Any(i => !i.IsCustomPrice && IsCashFriendlyRule(i.RoundingRuleCashBs)))
            {
                neverRoundDown = await ResolveNeverRoundDownAsync();
            }

            foreach (var newItem in newItemsList)
            {
                newItem.UnitPriceBsS = ApplyCashRoundingPolicy(newItem.UnitPrice, newItem.IsCustomPrice, newItem.RoundingRuleCashBs, calculationRate ?? sale.AppliedRate, neverRoundDown);
                newItem.SubtotalBsS = PricingCalculator.RoundToDigital(newItem.Quantity * newItem.UnitPriceBsS);
            }

            if (sale.Items != null)
            {
                foreach (var existingDelivered in sale.Items.Where(i => i.DeliveredQuantity > 0))
                {
                    var replacementItem = newItemsList.FirstOrDefault(n => n.ProductId == existingDelivered.ProductId);
                    if (replacementItem == null || replacementItem.Quantity < existingDelivered.DeliveredQuantity)
                    {
                        throw new InvalidOperationException($"No se puede eliminar ni reducir el producto '{existingDelivered.ProductName}' por debajo de la cantidad ya entregada ({existingDelivered.DeliveredQuantity}).");
                    }
                    replacementItem.DeliveredQuantity = existingDelivered.DeliveredQuantity;
                }
            }

            newTotalUsd = Math.Round(newTotalUsd, 2, MidpointRounding.AwayFromZero);

            // 1. Validar que el nuevo total no sea menor a lo ya abonado por el cliente
            if (newTotalUsd < totalPaidUsd)
            {
                throw new ArgumentException($"El nuevo total del pedido (${newTotalUsd:F2} USD) no puede ser menor al monto total ya abonado por el cliente (${totalPaidUsd:F2} USD).");
            }

            // Reemplazar los ítems existentes
            if (sale.Items != null && sale.Items.Any())
            {
                _context.SaleItems.RemoveRange(sale.Items);
                sale.Items.Clear();
            }

            sale.Items ??= new List<SaleItem>();
            foreach (var newItem in newItemsList)
            {
                sale.Items.Add(newItem);
            }

            await RecalculateTotalAsync(sale, cancellationToken: cancellationToken, calculationRate: calculationRate);
            ValidateHoldSaleTotal(sale);
            await _context.SaveChangesAsync(cancellationToken);

            if (txn != null)
            {
                await txn.CommitAsync(cancellationToken);
            }

            return sale;
        }, cancellationToken);

        await NotifyHoldOrdersChangedAsync();
        return MapToDto(updatedSale);
    }

    public async Task<IEnumerable<SaleDto>> GetPendingSalesAsync(int? cashierId = null, int limit = 200, int offset = 0, string? search = null, System.Threading.CancellationToken cancellationToken = default)
    {
        // 8.7-B6: los GET no escriben. El recálculo masivo de OnHold ocurre en el POST de tasa
        // (ExchangeRateController → RecalculateOnHoldSalesAsync) e invalida/redifunde por SignalR.
        // 8.9-B2: el filtro por cajero es opcional; el listado compartido multiterminal consulta con cashierId null.
        // 8.2-M9: tope de la cola (default 200, max 1000 en el controlador) — acota memoria/CPU.
        // 8.14-N1: paginación real por offset (los clientes pueden pedir más páginas).
        // S1: search runs server-side over the whole dataset (id, name and cedula/RIF).
        if (limit <= 0) limit = 200;
        if (offset < 0) offset = 0;

        var sales = await BuildPendingSalesQuery(cashierId, search)
            .AsSplitQuery()
            .Include(s => s.Customer)
            .Include(s => s.Items)
            .Include(s => s.Payments)
                .ThenInclude(p => p.PaymentMethod)
            .Include(s => s.Cashier)
            .OrderByDescending(s => s.Date)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);

        await PopulateItemsMetadataAsync(sales);

        return sales.Select(s => MapToDto(s));
    }

    public async Task<int> CountPendingSalesAsync(int? cashierId = null, string? search = null, System.Threading.CancellationToken cancellationToken = default)
    {
        return await BuildPendingSalesQuery(cashierId, search)
            .CountAsync(cancellationToken);
    }

    /// <summary>
    /// S1: single Pedidos Guardados filter shared by list and count, so X-Total-Count always
    /// describes exactly what the paged query returns.
    /// </summary>
    private IQueryable<Sale> BuildPendingSalesQuery(int? cashierId, string? search)
    {
        var query = _context.Sales
            .AsNoTracking()
            .Where(s => s.Status == SaleStatus.OnHold);

        if (cashierId.HasValue)
        {
            query = query.Where(s => s.CashierId == cashierId.Value);
        }

        if (string.IsNullOrWhiteSpace(search))
        {
            return query;
        }

        var term = search.Trim();
        bool isNumericTerm = int.TryParse(term, out var saleIdMatch);
        var loweredTerm = term.ToLower();

        // Npgsql keeps ILIKE (pg_trgm); InMemory/SQLite cannot translate it, so the test
        // harness uses the lowercased Contains equivalent (same pattern as SalesCustomerService).
        if (_context.Database.IsNpgsql())
        {
            var pattern = ToPendingSalesLikePattern(term);
            return query.Where(s =>
                (isNumericTerm && s.Id == saleIdMatch)
                || (s.CustomerName != null && EF.Functions.ILike(s.CustomerName, pattern))
                || (s.CustomerCedula != null && EF.Functions.ILike(s.CustomerCedula, pattern))
                || (s.Customer != null && EF.Functions.ILike(s.Customer.Name, pattern))
                || (s.Customer != null && EF.Functions.ILike(s.Customer.CedulaOrRif, pattern)));
        }

        return query.Where(s =>
            (isNumericTerm && s.Id == saleIdMatch)
            || (s.CustomerName != null && s.CustomerName.ToLower().Contains(loweredTerm))
            || (s.CustomerCedula != null && s.CustomerCedula.ToLower().Contains(loweredTerm))
            || (s.Customer != null && s.Customer.Name.ToLower().Contains(loweredTerm))
            || (s.Customer != null && s.Customer.CedulaOrRif.ToLower().Contains(loweredTerm)));
    }

    // "%term%" pattern with LIKE wildcards escaped (same criterion as SalesHistoryService).
    private static string ToPendingSalesLikePattern(string term)
    {
        var escaped = term
            .Replace("\\", "\\\\")
            .Replace("%", "\\%")
            .Replace("_", "\\_");
        return $"%{escaped}%";
    }


    private void RegisterIdempotencyRecord(string? key, byte[]? payloadHash, string requestPath, string responseBody, int? actingUserId)
    {
        if (string.IsNullOrWhiteSpace(key) || payloadHash == null) return;

        _context.IdempotentRequests.Add(new IdempotentRequest
        {
            Key = key,
            RequestPath = requestPath,
            PayloadHash = payloadHash,
            StatusCode = 200,
            ResponseBody = responseBody,
            UserId = actingUserId,
            CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(24)
        });
    }
}

