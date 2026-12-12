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
        // 8.211-T3c3b2 (S7): Single hold support is deferred; reject before any hold mutation.
        var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
        EnsureSupportedCheckoutMonetaryProfile(monetaryProfile, allowSingle: false);

        var paymentsToProcess = new List<AddPaymentRequestDto>();
        if (request.InitialPayment != null) paymentsToProcess.Add(request.InitialPayment);
        if (request.InitialPayments != null && request.InitialPayments.Any()) paymentsToProcess.AddRange(request.InitialPayments);

        foreach (var precheckPayment in paymentsToProcess)
        {
            if (precheckPayment.AmountUSD < 0m || precheckPayment.AmountBsS < 0m)
            {
                throw new ArgumentException($"La validación del abono (PaymentMethodId={precheckPayment.PaymentMethodId}) rechaza montos negativos.");
            }
        }

        string localCurrencyCode = ResolveLocalCurrencyCode(monetaryProfile);
        bool allowsFractionalLocalCash = AllowsFractionalLocalCash(monetaryProfile);
        int holdAttempt = 0;
        Sale sale = null!;
        List<(int ProductId, decimal Quantity)>? completedItemsSnapshot = null;

        await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            if (holdAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            IDbContextTransaction? txn = null;
            if (_context.Database.ProviderName != null && !_context.Database.ProviderName.Contains("InMemory"))
            {
                txn = await _context.Database.BeginTransactionAsync(cancellationToken);
                if (txn != null && _inventoryService != null)
                {
                    await _inventoryService.EnrollInTransactionAsync(txn.GetDbTransaction(), cancellationToken);
                }
            }

            try
            {
                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 2, saleId }, cancellationToken);
                }

                sale = await GetSaleEntityAsync(saleId);
                EnsureHoldClaimAccess(sale, actingUserId);
                if (sale.Status != SaleStatus.Pending && sale.Status != SaleStatus.OnHold)
                {
                    throw new InvalidOperationException("Solo se pueden poner en espera ventas pendientes o abiertas.");
                }

                var customer = await _context.Customers.FindAsync(new object[] { request.CustomerId }, cancellationToken);
                if (customer == null) throw new KeyNotFoundException($"Cliente con ID {request.CustomerId} no encontrado.");
                if (!customer.IsActive)
                {
                    throw new InvalidOperationException("No se puede asignar un cliente inactivo a la venta.");
                }

                if (customer.IsDefault || customer.CedulaOrRif == "V-00000000")
                {
                    throw new ArgumentException("Las ventas en espera requieren un cliente real identificable. Asigne un cliente distinto al Consumidor Final.");
                }

                // 8.6-B3: La tasa del HOLD se ancla a la tasa BCV del día (misma política que CompleteSale).
                decimal anchoredHoldRate = await ResolveAnchoredRateAsync(request.ExchangeRate, contextLabel: "HoldSale", referenceId: sale.Id);
                decimal? calculationRate = ResolveCalculationRate(anchoredHoldRate, monetaryProfile);
                sale.AppliedRate = RoundSnapshotRate(anchoredHoldRate, monetaryProfile);
                await RecalculateTotalAsync(
                    sale,
                    cancellationToken: cancellationToken,
                    calculationRate: calculationRate);

                sale.Payments ??= new List<SalePayment>();

                var incomingMethodIds = paymentsToProcess
                    .Where(p => string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
                    .Select(p => p.PaymentMethodId);
                var existingMethodIds = sale.Payments
                    .Where(p => p.PaymentMethodId.HasValue)
                    .Select(p => p.PaymentMethodId!.Value);
                var allMethodIds = incomingMethodIds.Concat(existingMethodIds).Distinct().ToList();

                var pMethodsDict = allMethodIds.Count > 0
                    ? await _context.PaymentMethods
                        .AsNoTracking()
                        .IgnoreQueryFilters()
                        .Where(pm => allMethodIds.Contains(pm.Id))
                        .ToDictionaryAsync(pm => pm.Id, cancellationToken)
                    : new Dictionary<int, PaymentMethod>();
                bool hasConfiguredPaymentMethods = pMethodsDict.Count > 0
                    || await _context.PaymentMethods.AsNoTracking().IgnoreQueryFilters().AnyAsync(cancellationToken);

                var feeRuleContexts = paymentsToProcess.Any(p => string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
                    ? await PaymentMethodFeeResolver.LoadRuleContextsAsync(
                        _context,
                        incomingMethodIds.Distinct().ToList(),
                        DateTime.UtcNow,
                        cancellationToken)
                    : new Dictionary<int, PaymentMethodFeeRuleContext>();

                var resolvedCommercialInputs = new List<(AddPaymentRequestDto Request, PaymentMethod? Method, decimal Rate, decimal AmountUsd, decimal AmountBsS)>();
                var resolvedWalletInputs = new List<(AddPaymentRequestDto Request, decimal Rate, decimal AmountUsd, decimal AmountBsS)>();

                decimal newCommercialCashBsS = 0m;
                decimal newCommercialNonCashBsS = 0m;
                decimal newWalletPaidBsS = 0m;
                decimal newPaidUsd = 0m;
                decimal newPaidBsS = 0m;
                decimal firstCashRate = anchoredHoldRate;
                bool hasIncomingCashIncome = false;

                foreach (var payment in paymentsToProcess)
                {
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

                        PaymentValidationHelper.EnsureCurrencyMatchesProfile(
                            monetaryProfile.PrimaryCurrencyCode,
                            monetaryProfile.SecondaryCurrencyCode,
                            monetaryProfile.MonetaryMode,
                            payment.CustomerCreditCurrency,
                            "El Saldo a Favor");

                        resolvedWalletInputs.Add((payment, rate, resolvedAmountUsd, resolvedAmountBsS));
                        // 22A-S1: los pagos NUEVOS conservan sus montos resueltos actuales.
                        newWalletPaidBsS = PricingCalculator.RoundToDigital(newWalletPaidBsS + resolvedAmountBsS);
                        newPaidUsd += PricingCalculator.RoundToDigital(resolvedAmountUsd);
                        newPaidBsS += PricingCalculator.RoundToDigital(resolvedAmountBsS);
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

                    if (IsLocalCashMethod(pMethodForValidation, monetaryProfile)
                        && !allowsFractionalLocalCash
                        && resolvedAmountBsS % 1 != 0)
                    {
                        throw new ArgumentException("El método de pago en efectivo solo acepta montos enteros.");
                    }

                    resolvedCommercialInputs.Add((payment, pMethodForValidation, rate, resolvedAmountUsd, resolvedAmountBsS));
                    newPaidUsd += PricingCalculator.RoundToDigital(resolvedAmountUsd);
                    newPaidBsS += PricingCalculator.RoundToDigital(resolvedAmountBsS);

                    if (pMethodForValidation != null && pMethodForValidation.IsCash)
                    {
                        newCommercialCashBsS = PricingCalculator.RoundToDigital(newCommercialCashBsS + resolvedAmountBsS);
                        if (resolvedAmountUsd > 0m || resolvedAmountBsS > 0m)
                        {
                            if (!hasIncomingCashIncome)
                            {
                                firstCashRate = rate;
                            }
                            hasIncomingCashIncome = true;
                        }
                    }
                    else
                    {
                        newCommercialNonCashBsS = PricingCalculator.RoundToDigital(newCommercialNonCashBsS + resolvedAmountBsS);
                    }
                }

                // Segregación estricta de fuentes (existente + entrante), espejo de Checkout.
                decimal cashPaidBsS = newCommercialCashBsS;
                decimal nonCashCommercialPaidBsS = newCommercialNonCashBsS;
                decimal walletPaidBsS = newWalletPaidBsS;

                decimal existingPaidUsd = 0m;
                decimal existingPaidBsS = 0m;
                foreach (var existing in sale.Payments)
                {
                    // 22A-S1: los pagos previos persistidos también se valoran desde su ancla USD
                    // proyectada a la tasa de cierre; la pierna local histórica no se suma encima.
                    var (existingUsd, existingBsS) = CheckoutCalculationService.ResolveProjectedPaymentValuation(
                        existing.Amount,
                        existing.AmountBsS,
                        existing.ExchangeRate,
                        anchoredHoldRate);
                    existingPaidUsd += existingUsd;
                    existingPaidBsS += existingBsS;

                    if (existing.CustomerCreditMovementId.HasValue || existing.SalesReturnId.HasValue)
                    {
                        walletPaidBsS = PricingCalculator.RoundToDigital(walletPaidBsS + existingBsS);
                    }
                    else if (existing.PaymentMethodId.HasValue
                             && pMethodsDict.TryGetValue(existing.PaymentMethodId.Value, out var existingPm)
                             && existingPm.IsCash)
                    {
                        cashPaidBsS = PricingCalculator.RoundToDigital(cashPaidBsS + existingBsS);
                    }
                    else
                    {
                        nonCashCommercialPaidBsS = PricingCalculator.RoundToDigital(nonCashCommercialPaidBsS + existingBsS);
                    }
                }

                decimal totalPaidUsd = Math.Round(existingPaidUsd + newPaidUsd, 2, MidpointRounding.AwayFromZero);
                decimal remainingBalanceUsd = Math.Round(sale.TotalUSD - totalPaidUsd, 2, MidpointRounding.AwayFromZero);
                decimal totalPaidBsS = PricingCalculator.RoundToDigital(existingPaidBsS + newPaidBsS);
                decimal remainingBalanceBsS = PricingCalculator.RoundToDigital(sale.TotalBsS - totalPaidBsS);
                decimal toleranceBsS = 0.05m * anchoredHoldRate;

                decimal nonCashAndWalletPaidBsS = PricingCalculator.RoundToDigital(walletPaidBsS + nonCashCommercialPaidBsS);
                if (nonCashAndWalletPaidBsS > sale.TotalBsS + toleranceBsS)
                {
                    if (walletPaidBsS > sale.TotalBsS + toleranceBsS)
                    {
                        throw new ArgumentException("El monto aplicado desde Saldo a Favor no puede exceder el total por pagar de la venta.");
                    }

                    throw new ArgumentException("Los pagos electrónicos y/o Saldo a Favor no pueden exceder el total por pagar de la venta ni generar vuelto en efectivo.");
                }

                bool isUnderpaidInBothDomains = remainingBalanceUsd > 0.05m && remainingBalanceBsS > toleranceBsS;
                bool isFullyPaid = sale.TotalUSD > 0m && (totalPaidUsd > 0m || totalPaidBsS > 0m) && !isUnderpaidInBothDomains;

                if (resolvedWalletInputs.Count > 0 && _context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0}, {1})", new object[] { 3, customer.Id }, cancellationToken);
                }

                bool needsCashChange = isFullyPaid && remainingBalanceBsS < -toleranceBsS;
                // 22A-S2: toda escritura de pago (efectivo, electrónico o Saldo a Favor) se
                // serializa con el cierre antes de asignar CreatedAt.
                bool hasPaymentWrite = paymentsToProcess.Any(p => p.AmountUSD > 0m || p.AmountBsS > 0m);
                CashDrawerSessionResponseDto? activeSession = null;
                if (_cashDrawerService != null && (hasPaymentWrite || needsCashChange))
                {
                    activeSession = await _cashDrawerService.GetOrCreateActiveSessionAsync(hasIncomingCashIncome ? firstCashRate : anchoredHoldRate, cancellationToken);
                    if (activeSession != null)
                    {
                        await _cashDrawerService.LockOpenSessionForWriteAsync(activeSession.Id, cancellationToken);
                    }
                }

                sale.CustomerId = customer.Id;
                sale.CustomerName = customer.Name;
                sale.CustomerCedula = customer.CedulaOrRif;

                var addedCashIncomeTransactions = new List<CashTransaction>();
                foreach (var (payment, pMethodForValidation, rate, resolvedAmountUsd, resolvedAmountBsS) in resolvedCommercialInputs)
                {
                    var currencyCode = ResolvePaymentMethodCurrency(pMethodForValidation);
                    var paymentEntity = new SalePayment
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
                    paymentEntity.ApplyFeeSnapshot(feeSnapshot);
                    sale.Payments.Add(paymentEntity);

                    if ((resolvedAmountUsd > 0m || resolvedAmountBsS > 0m)
                        && pMethodForValidation != null
                        && pMethodForValidation.IsCash
                        && activeSession != null)
                    {
                        var cashTx = new CashTransaction
                        {
                            SessionId = activeSession.Id,
                            Type = CashTransactionType.Income,
                            Source = CashTransactionSource.SalePayment,
                            AmountUsd = resolvedAmountUsd,
                            ExchangeRate = rate,
                            AmountLocal = Math.Round(resolvedAmountBsS, 2, MidpointRounding.AwayFromZero),
                            IsPhysicalCash = true,
                            Description = $"Abono Inicial Pedido #{sale.Id}",
                            TransactionTime = DateTime.UtcNow,
                            SaleId = sale.Id,
                            PaymentMethodId = payment.PaymentMethodId,
                            CurrencyCode = currencyCode
                        };
                        _context.CashTransactions.Add(cashTx);
                        addedCashIncomeTransactions.Add(cashTx);
                    }
                }

                foreach (var (creditReq, creditRate, creditUsd, creditBsS) in resolvedWalletInputs)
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

                if (isFullyPaid)
                {
                    if (needsCashChange && _cashDrawerService != null && activeSession != null)
                    {
                        decimal changeBsS = Math.Abs(remainingBalanceBsS);
                        if (cashPaidBsS <= 0m || changeBsS > cashPaidBsS + toleranceBsS)
                        {
                            throw new ArgumentException("El vuelto en efectivo solo puede provenir de efectivo físico entregado y no puede superar el efectivo recibido.");
                        }

                        if (changeBsS > cashPaidBsS)
                        {
                            changeBsS = cashPaidBsS;
                        }

                        decimal changeUsd = PricingCalculator.ToUSD(changeBsS, anchoredHoldRate);
                        if (changeUsd > 100m && changeUsd > sale.TotalUSD)
                        {
                            throw new ArgumentException($"El sobrepago o vuelto requerido (${changeUsd:F2} USD) excede los límites operacionales de seguridad.");
                        }

                        string localDrawerCurrency = ResolveLocalDrawerCurrency(monetaryProfile);
                        int? cashMethodId = null;
                        foreach (var paymentMethodId in sale.Payments
                            .Where(p => p.PaymentMethodId.HasValue)
                            .Select(p => p.PaymentMethodId!.Value)
                            .Distinct())
                        {
                            if (pMethodsDict.TryGetValue(paymentMethodId, out var pm)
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

                        decimal pendingCashIncomeBsS = addedCashIncomeTransactions
                            .Where(t => t.SessionId == activeSession.Id
                                     && t.PaymentMethodId.HasValue
                                     && pMethodsDict.TryGetValue(t.PaymentMethodId.Value, out var localCashMethod)
                                     && localCashMethod.IsCash
                                     && string.Equals(
                                         PaymentMethodCurrencyResolver.ResolveStoredOrName(localCashMethod.Currency, localCashMethod.Name),
                                         localDrawerCurrency,
                                         StringComparison.Ordinal))
                            .Sum(t => t.AmountLocal);

                        var existingChangeEntries = _context.CashTransactions.Local
                            .Where(t => t.SessionId == activeSession.Id && t.SaleId == sale.Id && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment)
                            .ToHashSet();

                        await _cashDrawerService.RecordSaleChangeAsync(
                            activeSession.Id,
                            changeUsd,
                            changeBsS,
                            anchoredHoldRate,
                            $"Vuelto Pedido #{sale.Id}",
                            sale.Id,
                            cashMethodId,
                            pendingCashIncomeBsS,
                            cancellationToken);

                        foreach (var changeTx in _context.CashTransactions.Local
                            .Where(t => t.SessionId == activeSession.Id && t.SaleId == sale.Id && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment && !existingChangeEntries.Contains(t)))
                        {
                            changeTx.Description = $"__CHANGE_HOLD_{sale.Id}__";
                        }
                    }

                    // Descuento síncrono de inventario ANTES de generar consecutivo fiscal.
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
                                $"Sale #{sale.Id}",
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

                    var paymentsToRemove = sale.Payments.Where(p => p.Amount == 0m && p.AmountBsS == 0m).ToList();
                    foreach (var paymentToRemove in paymentsToRemove)
                    {
                        sale.Payments.Remove(paymentToRemove);
                    }

                    if (!sale.InvoiceNumber.HasValue)
                    {
                        sale.InvoiceNumber = await InvoiceNumberGenerator.GenerateNextAsync(_context, cancellationToken);
                    }

                    sale.Status = SaleStatus.Completed;
                    sale.Date = DateTime.UtcNow;
                    // 22A-S1: el pagado final suma los pagos previos proyectados y los nuevos
                    // montos reales; las filas SalePayment quedan intactas.
                    sale.FinalPaidAmountBsS = totalPaidBsS;
                    sale.PrimaryAmount = sale.TotalUSD;
                    sale.SecondaryAmount = sale.TotalBsS;
                    sale.AppliedRateSource = ResolveAppliedRateSource(monetaryProfile);
                    sale.PrimaryCurrencyCode = monetaryProfile.PrimaryCurrencyCode;
                    sale.SecondaryCurrencyCode = monetaryProfile.SecondaryCurrencyCode;
                    sale.MonetaryMode = monetaryProfile.MonetaryMode;
                    ApplyLocalCostSnapshots(sale);
                    ClearHoldClaim(sale);

                    foreach (var cashTx in addedCashIncomeTransactions)
                    {
                        cashTx.Description = $"Factura N° {sale.InvoiceNumber.Value}";
                    }

                    foreach (var changeTx in _context.CashTransactions.Local
                        .Where(t => t.SaleId == sale.Id && t.Description == $"__CHANGE_HOLD_{sale.Id}__"))
                    {
                        changeTx.Description = $"Vuelto Factura N° {sale.InvoiceNumber.Value}";
                    }

                    foreach (var creditMove in _context.CustomerCreditMovements.Local
                        .Where(m => m.RelatedSaleId == sale.Id && m.MovementType == CustomerCreditMovementType.PosConsumption))
                    {
                        creditMove.Reason = $"Cobro en POS - Factura N° {sale.InvoiceNumber.Value}";
                    }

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

                    completedItemsSnapshot = sale.Items?.Select(i => (i.ProductId, i.Quantity)).ToList();
                }
                else
                {
                    ClearHoldClaim(sale);
                    sale.Status = SaleStatus.OnHold;
                    sale.DeliveryStatus = SaleDeliveryStatus.PendingPickup;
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
                    await txn.RollbackAsync(CancellationToken.None);
                    if (_inventoryService != null)
                    {
                        await _inventoryService.DetachFromTransactionAsync(CancellationToken.None);
                    }
                }
                _logger?.LogError(ex, "[SalesService] Error en HoldSaleAsync para venta #{SaleId}. Transacción revertida.", saleId);
                throw;
            }
            finally
            {
                txn?.Dispose();
            }
        }, cancellationToken);

        if (completedItemsSnapshot != null && sale.InvoiceNumber.HasValue)
        {
            try
            {
                var itemsSnapshot = completedItemsSnapshot.Select(i => new SaleItemSnapshot(i.ProductId, i.Quantity)).ToList();
                var saleMadeEvent = new SaleMadeEvent(sale.Id, sale.Date, itemsSnapshot, sale.InvoiceNumber.Value);
                await _domainEventDispatcher.DispatchAsync(saleMadeEvent, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "[SalesService] Publicación secundaria de SaleMadeEvent falló para Venta #{SaleId}, pero está respaldada en Outbox.", sale.Id);
            }
        }

        await NotifyHoldOrdersChangedAsync();
        await PopulateItemsMetadataAsync(sale);
        return MapToDto(sale);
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

            // Las líneas con precio manual autorizado son inmutables en cantidad y precio dentro
            // de la edicion: solo se permite eliminarlas. Se resuelve antes de reconstruir los
            // items y dentro de la misma transaccion.
            var preservedManualLines = ResolveManualPriceLocks(sale, request?.Items);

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

            // 22A-S1: el saldo ya abonado se valora con el mismo ancla USD del checkout; sin una
            // tasa de cierre válida se conserva el monto USD persistido (compatibilidad legacy).
            decimal totalPaidUsd = sale.Payments != null
                ? sale.Payments.Sum(payment => sale.AppliedRate > 0m
                    ? CheckoutCalculationService.ResolveProjectedPaymentValuation(
                        payment.Amount,
                        payment.AmountBsS,
                        payment.ExchangeRate,
                        sale.AppliedRate).AmountUsd
                    : payment.Amount)
                : 0;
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

                for (int requestIndex = 0; requestIndex < request.Items.Count; requestIndex++)
                {
                    var reqItem = request.Items[requestIndex];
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

                    // 8.149 (SEC-02): rechazo antes de la lógica de precio, con cualquier precio enviado.
                    if (product.IsCashAdvance)
                    {
                        throw new InvalidOperationException(CashAdvanceSaleItemRejectionMessage);
                    }

                    // Línea manual intacta: se copia su monto aprobado (y su snapshot Bs.S) sin
                    // consumir la autorización. La validación previa ya garantizó cantidad y precio.
                    if (preservedManualLines.TryGetValue(requestIndex, out var preservedManual))
                    {
                        decimal manualSubtotal = Math.Round(preservedManual.UnitPrice * adjustedQty, 2, MidpointRounding.AwayFromZero);
                        newTotalUsd += manualSubtotal;
                        newItemsList.Add(new SaleItem
                        {
                            SaleId = sale.Id,
                            ProductId = reqItem.ProductId,
                            ProductName = preservedManual.ProductName,
                            Quantity = adjustedQty,
                            UnitCostUSD = preservedManual.UnitCostUSD ?? product.CostPriceUSD,
                            UnitPrice = preservedManual.UnitPrice,
                            UnitPriceBsS = preservedManual.UnitPriceBsS,
                            Subtotal = manualSubtotal,
                            IsCustomPrice = true,
                            RoundingRuleCashBs = preservedManual.RoundingRuleCashBs
                        });
                        continue;
                    }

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

                    // El precio unitario del cliente NUNCA manda: solo un monto fuera de catálogo
                    // (ni Detal ni Mayor) es un precio manual y exige rol. Enviar la tarifa Mayor
                    // de una línea que bajó del mínimo es la señal de una cotización vieja, no una
                    // autorización: se reaplica Detal sin consumir el privilegio de override.
                    bool isPriceOverride = reqItem.UnitPrice > 0m
                        && !MatchesCatalogPrice(reqItem.UnitPrice, retailPrice, wholesalePrice);

                    if (isPriceOverride && !isPriceOverrideAuthorized)
                    {
                        throw new UnauthorizedAccessException($"Modificación de precio no autorizada para el producto '{productName}'. Se requiere autorización de Administrador o Supervisor.");
                    }

                    decimal unitPriceUsd = isPriceOverride ? reqItem.UnitPrice : effectivePrice;
                    decimal subtotalUsd = Math.Round(unitPriceUsd * adjustedQty, 2, MidpointRounding.AwayFromZero);
                    bool isCustomPrice = isPriceOverride;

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

    /// <summary>
    /// Compara el precio enviado con las tarifas de catálogo a la precisión persistida (4dp).
    /// Igualar Detal o Mayor no es un precio manual: es una cotización desactualizada del cliente
    /// y el servidor decide con la cantidad y la lista del pedido.
    /// </summary>
    private static bool MatchesCatalogPrice(decimal requestedUnitPrice, decimal retailPrice, decimal wholesalePrice)
    {
        decimal requested = Math.Round(requestedUnitPrice, 4, MidpointRounding.AwayFromZero);
        return requested == Math.Round(retailPrice, 4, MidpointRounding.AwayFromZero)
            || requested == Math.Round(wholesalePrice, 4, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Bloquea la edición de las líneas con precio manual autorizado: su cantidad y su precio no
    /// pueden cambiar; omitirlas del request equivale a eliminarlas (permitido). Devuelve, por
    /// índice del request, la línea manual cuyo monto debe conservarse textualmente.
    /// </summary>
    private static Dictionary<int, SaleItem> ResolveManualPriceLocks(Sale sale, List<UpdateSaleItemDto>? requestItems)
    {
        var preservedManualLines = new Dictionary<int, SaleItem>();
        if (requestItems == null || requestItems.Count == 0 || sale.Items == null)
        {
            return preservedManualLines;
        }

        var manualLines = sale.Items.Where(item => item.IsCustomPrice).ToList();
        if (manualLines.Count == 0)
        {
            return preservedManualLines;
        }

        var existingById = sale.Items.ToDictionary(item => item.Id);
        bool hasLineIdentity = requestItems.Any(item => item.SaleItemId > 0);

        if (hasLineIdentity)
        {
            for (int index = 0; index < requestItems.Count; index++)
            {
                var reqItem = requestItems[index];
                if (reqItem.SaleItemId <= 0)
                {
                    continue;
                }

                if (!existingById.TryGetValue(reqItem.SaleItemId, out var existingLine))
                {
                    throw new InvalidOperationException(
                        $"La línea #{reqItem.SaleItemId} ya no existe en el pedido. Recargue el pedido e intente nuevamente.");
                }

                if (existingLine.ProductId != reqItem.ProductId)
                {
                    throw new InvalidOperationException(
                        $"La línea #{reqItem.SaleItemId} no corresponde al producto enviado. Recargue el pedido e intente nuevamente.");
                }

                if (!existingLine.IsCustomPrice)
                {
                    continue;
                }

                EnsureManualLineUnchanged(existingLine, reqItem);
                preservedManualLines[index] = existingLine;
            }

            // Con identidad explícita, una línea manual ausente del request fue eliminada: el
            // re-agregado del mismo SKU a catálogo se crea como línea nueva y separada.
            return preservedManualLines;
        }

        // Compatibilidad con clientes previos a SaleItemId: la línea manual se reconoce por
        // producto + precio exacto. Misma cantidad = intacta; cantidad distinta = alteración.
        var claimedIndexes = new HashSet<int>(preservedManualLines.Keys);
        foreach (var manualLine in manualLines)
        {
            int exactIndex = -1;
            int alteredIndex = -1;

            for (int index = 0; index < requestItems.Count; index++)
            {
                if (claimedIndexes.Contains(index)) continue;

                var reqItem = requestItems[index];
                if (reqItem.ProductId != manualLine.ProductId
                    || reqItem.UnitPrice <= 0m
                    || !SamePrice(reqItem.UnitPrice, manualLine.UnitPrice))
                {
                    continue;
                }

                if (SameQuantity(reqItem.Quantity, manualLine.Quantity))
                {
                    exactIndex = index;
                    break;
                }

                alteredIndex = index;
            }

            if (exactIndex >= 0)
            {
                claimedIndexes.Add(exactIndex);
                preservedManualLines[exactIndex] = manualLine;
                continue;
            }

            if (alteredIndex >= 0)
            {
                EnsureManualLineUnchanged(manualLine, requestItems[alteredIndex]);
            }
        }

        return preservedManualLines;
    }

    private static void EnsureManualLineUnchanged(SaleItem manualLine, UpdateSaleItemDto reqItem)
    {
        if (!SameQuantity(reqItem.Quantity, manualLine.Quantity) || !SamePrice(reqItem.UnitPrice, manualLine.UnitPrice))
        {
            throw new InvalidOperationException(
                $"La línea '{manualLine.ProductName}' tiene precio manual autorizado: no se puede modificar su cantidad ni su precio. " +
                "Elimínela y agréguela de nuevo al precio de catálogo si necesita cambios.");
        }
    }

    private static bool SamePrice(decimal left, decimal right) =>
        Math.Round(left, 4, MidpointRounding.AwayFromZero) == Math.Round(right, 4, MidpointRounding.AwayFromZero);

    private static bool SameQuantity(decimal left, decimal right) =>
        Math.Round(left, 3, MidpointRounding.AwayFromZero) == Math.Round(right, 3, MidpointRounding.AwayFromZero);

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
        => _context.AddIdempotentRequestRecord(key, payloadHash, requestPath, responseBody, actingUserId, _idempotencyTtl);
}

