using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class SalesReturnService
{
    private sealed record ExchangeSettlementOutcome(
        Sale ExchangeSale,
        decimal AppliedCreditBsS,
        decimal SurplusCreditBsS,
        int? CashShiftId);

    private sealed record ResolvedExchangePaymentLine(
        bool IsWallet,
        string? CustomerCreditCurrency,
        bool IsUsdPocket,
        decimal DebitQuantity,
        PaymentMethod? PaymentMethod,
        string? MethodCurrency,
        decimal AmountUsd,
        decimal AmountLocal,
        string? Reference);

    private async Task<ExchangeSettlementOutcome> CreateAndSettleExchangeOrderAsync(
        SalesReturn salesReturn,
        Sale originalSale,
        Customer? targetCustomer,
        decimal availableCreditBsS,
        ReturnExchangeOrderRequest request,
        ReturnProfileContext profile,
        int actorUserId,
        int authorizedByUserId,
        bool isPriceOverrideAuthorized,
        CancellationToken cancellationToken)
    {
        if (request.Items == null || request.Items.Count == 0)
        {
            throw new ArgumentException("El Cambio por Mercancía requiere al menos un producto.");
        }

        decimal effectiveRate = await ResolveExchangeRateAsync(profile, cancellationToken);
        // Lote 14A (S7): the manual pair (not USD/VES nor identity) freezes the 4dp quote without
        // ceiling; BCV keeps its canonical 2dp ceiling. effectiveRate itself is never rounded up.
        bool isBcvPair = (string.Equals(profile.PrimaryCurrencyCode, "USD", StringComparison.Ordinal)
                && string.Equals(profile.SecondaryCurrencyCode, "VES", StringComparison.Ordinal))
            || (string.Equals(profile.PrimaryCurrencyCode, "VES", StringComparison.Ordinal)
                && string.Equals(profile.SecondaryCurrencyCode, "USD", StringComparison.Ordinal));
        bool usesManualPairRate = profile.IsDual
            && !isBcvPair
            && !string.Equals(profile.PrimaryCurrencyCode, profile.SecondaryCurrencyCode, StringComparison.Ordinal);
        decimal snapshotRate = !profile.IsDual
            ? 1m
            : usesManualPairRate
                ? PricingCalculator.RoundExchangeRate(effectiveRate, PricingCalculator.RateSnapshotDecimals)
                : PricingCalculator.RoundExchangeRateCeiling(effectiveRate);

        var productIds = request.Items.Select(i => i.ProductId).Distinct().ToList();
        var products = (await _inventoryService.GetSaleProductsByIdsAsync(productIds, cancellationToken))
            .ToDictionary(p => p.Id);

        string priceList = string.Equals(request.PriceListType, "Wholesale", StringComparison.OrdinalIgnoreCase)
            ? "Wholesale"
            : "Retail";

        bool useVesCashRules = profile.IsDual && string.Equals(profile.SecondaryCurrencyCode, "VES", StringComparison.Ordinal);
        bool neverRoundDown = true;
        if (useVesCashRules)
        {
            var neverRoundDownRaw = await _settingsService.GetSettingAsync(SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor);
            neverRoundDown = SalesService.ResolveNeverRoundDownFrom(neverRoundDownRaw);
        }

        string? globalCashRuleRaw = await _settingsService.GetSettingAsync(SettingKeys.Pricing.DefaultCashBsRoundingRule);
        var defaultCashRule = Enum.TryParse<RoundingRuleType>(globalCashRuleRaw, out var parsedRule) && Enum.IsDefined(parsedRule)
            ? parsedRule
            : RoundingRuleType.ExactMath;

        var exchangeCustomer = targetCustomer ?? originalSale.Customer;
        if (request.IsPendingPickup && (exchangeCustomer == null || !CustomerCreditService.IsCustomerEligibleForAdvance(exchangeCustomer)))
        {
            throw new ArgumentException("Para dejar mercancía de cambio en custodia debe seleccionar un cliente registrado.");
        }

        var exchangeSale = new Sale
        {
            CustomerId = exchangeCustomer?.Id ?? originalSale.CustomerId,
            CustomerName = exchangeCustomer?.Name ?? originalSale.CustomerName ?? "CLIENTE GENERAL",
            CustomerCedula = exchangeCustomer?.CedulaOrRif ?? originalSale.CustomerCedula ?? "V-00000000",
            PriceListType = priceList,
            Date = DateTime.UtcNow,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            DeliveryStatus = request.IsPendingPickup ? SaleDeliveryStatus.PendingPickup : SaleDeliveryStatus.Delivered,
            PickupDate = request.IsPendingPickup ? null : DateTime.UtcNow,
            AppliedRate = snapshotRate,
            CashierId = actorUserId,
            PrimaryCurrencyCode = profile.PrimaryCurrencyCode,
            SecondaryCurrencyCode = profile.IsDual ? profile.SecondaryCurrencyCode : null,
            MonetaryMode = profile.IsDual ? "Dual" : "Single",
            AppliedRateSource = !profile.IsDual ? "Identity" : usesManualPairRate ? "Manual" : "Bcv"
        };

        var stockDeductions = new List<StockDeductionRequest>();
        foreach (var lineReq in request.Items)
        {
            if (lineReq.Quantity <= 0m)
            {
                throw new ArgumentException("La cantidad de cada producto de cambio debe ser mayor a cero.");
            }

            if (!products.TryGetValue(lineReq.ProductId, out var product))
            {
                throw new KeyNotFoundException($"Producto #{lineReq.ProductId} no encontrado.");
            }

            if (product.IsDeleted || !product.IsActive)
            {
                throw new InvalidOperationException($"El producto '{product.Name}' no está disponible para la venta.");
            }

            if (product.IsGroupHeader)
            {
                throw new ArgumentException($"El producto '{product.Name}' es un grupo; seleccione una variante.");
            }

            if (product.IsCashAdvance)
            {
                throw new ArgumentException("Los productos de adelanto de efectivo no pueden agregarse en un cambio por mercancía.");
            }

            decimal qty = product.IsFractional
                ? Math.Round(lineReq.Quantity, 3, MidpointRounding.AwayFromZero)
                : Math.Truncate(lineReq.Quantity);
            if (qty <= 0m || (!product.IsFractional && qty != lineReq.Quantity))
            {
                throw new ArgumentException($"Cantidad inválida para el producto '{product.Name}'.");
            }

            decimal unitPriceUsd;
            bool isCustomPrice = lineReq.IsCustomPrice || lineReq.CustomUnitPriceUsd.HasValue || lineReq.CustomUnitPriceLocal.HasValue || lineReq.CustomUnitPrice.HasValue;
            if (isCustomPrice)
            {
                if (!isPriceOverrideAuthorized)
                {
                    Core.Logging.AppLogger.LogSecurityAudit(
                        $"[EXCHANGE_CUSTOM_PRICE_REJECTED] Return={salesReturn.ReturnNumber}, OriginalSaleId={originalSale.Id}, ProductId={product.Id}, ActorUserId={actorUserId}, CustomUsd={lineReq.CustomUnitPriceUsd ?? lineReq.CustomUnitPrice}, CustomLocal={lineReq.CustomUnitPriceLocal}");
                    throw new UnauthorizedAccessException(
                        "Modificación de precios en cambio por mercancía no autorizada. Se requiere rol de Administrador o Supervisor.");
                }

                decimal? requestedUsd = lineReq.CustomUnitPriceUsd ?? lineReq.CustomUnitPrice;
                if (!requestedUsd.HasValue && lineReq.CustomUnitPriceLocal.HasValue && effectiveRate > 0m)
                {
                    requestedUsd = PricingCalculator.ToUSD(lineReq.CustomUnitPriceLocal.Value, effectiveRate, 4);
                }

                if (!requestedUsd.HasValue || requestedUsd.Value <= 0m)
                {
                    throw new ArgumentException($"El precio personalizado para '{product.Name}' debe ser mayor a cero.");
                }
                unitPriceUsd = requestedUsd.Value;

                // Lote 20: misma validación compartida que el alta de ítems; solo contrasta
                // cuando el cliente envía ambas monedas y la tasa efectiva es válida.
                if (lineReq.CustomUnitPriceLocal.HasValue
                    && !ManualPriceConsistency.IsConsistent(unitPriceUsd, lineReq.CustomUnitPriceLocal.Value, effectiveRate))
                {
                    throw new ArgumentException(
                        $"El precio personalizado para '{product.Name}' no coincide con la tasa de cambio vigente.");
                }
            }
            else
            {
                decimal retail = product.PriceRetailUSD > 0m ? product.PriceRetailUSD : product.PriceUSD;
                decimal wholesale = product.PriceWholesaleUSD > 0m ? product.PriceWholesaleUSD : retail;
                decimal minWholesale = product.MinWholesaleQuantity > 0m ? product.MinWholesaleQuantity : 6m;
                unitPriceUsd = string.Equals(priceList, "Wholesale", StringComparison.OrdinalIgnoreCase) && product.HasWholesale && qty >= minWholesale
                    ? wholesale
                    : retail;
            }

            var lineCashRule = product.RoundingRuleCashBs ?? defaultCashRule;
            decimal unitPriceBsS = isCustomPrice && lineReq.CustomUnitPriceLocal.HasValue && lineReq.CustomUnitPriceLocal.Value > 0m
                ? PricingCalculator.RoundToDigital(lineReq.CustomUnitPriceLocal.Value)
                : SalesService.ApplyCashRoundingPolicy(unitPriceUsd, isCustomPrice, lineCashRule, effectiveRate, neverRoundDown, useVesCashRules);

            if (isCustomPrice)
            {
                Core.Logging.AppLogger.LogSecurityAudit(
                    $"[EXCHANGE_CUSTOM_PRICE_APPROVED] Return={salesReturn.ReturnNumber}, OriginalSaleId={originalSale.Id}, ProductId={product.Id}, Qty={qty}, UnitPriceUsd={unitPriceUsd}, UnitPriceBsS={unitPriceBsS}, ActorUserId={actorUserId}, AuthorizedByUserId={authorizedByUserId}");
            }

            decimal lineSubtotalUsd = Math.Round(qty * unitPriceUsd, 4, MidpointRounding.AwayFromZero);
            decimal lineSubtotalBsS = PricingCalculator.RoundToDigital(qty * unitPriceBsS);
            decimal? unitCostLocal = product.CostPriceUSD is > 0m
                ? Math.Round(product.CostPriceUSD.Value * snapshotRate, 4, MidpointRounding.AwayFromZero)
                : null;

            exchangeSale.Items.Add(new SaleItem
            {
                ProductId = product.Id,
                ProductName = product.Name,
                Quantity = qty,
                DeliveredQuantity = request.IsPendingPickup ? 0m : qty,
                UnitPrice = Math.Round(unitPriceUsd, 4, MidpointRounding.AwayFromZero),
                UnitPriceBsS = Math.Round(unitPriceBsS, 4, MidpointRounding.AwayFromZero),
                Subtotal = lineSubtotalUsd,
                SubtotalBsS = lineSubtotalBsS,
                UnitCostUSD = product.CostPriceUSD,
                UnitCostLocal = unitCostLocal,
                RoundingRuleCashBs = lineCashRule,
                IsCustomPrice = isCustomPrice
            });

            stockDeductions.Add(new StockDeductionRequest(product.Id, -qty, $"Cambio {salesReturn.ReturnNumber}"));
        }

        exchangeSale.Subtotal = Math.Round(exchangeSale.Items.Sum(i => i.Subtotal), 4, MidpointRounding.AwayFromZero);
        exchangeSale.SubtotalBsS = PricingCalculator.RoundToDigital(exchangeSale.Items.Sum(i => i.SubtotalBsS));
        exchangeSale.TotalUSD = Math.Round(exchangeSale.Subtotal, 2, MidpointRounding.AwayFromZero);
        exchangeSale.TotalBsS = PricingCalculator.RoundToDigital(exchangeSale.SubtotalBsS);
        exchangeSale.PrimaryAmount = exchangeSale.TotalUSD;
        exchangeSale.SecondaryAmount = profile.IsDual ? exchangeSale.TotalBsS : null;

        decimal appliedFromReturnBsS = Math.Min(exchangeSale.TotalBsS, availableCreditBsS);
        decimal appliedFromReturnUsd = effectiveRate > 0m
            ? Math.Round(appliedFromReturnBsS / effectiveRate, 2, MidpointRounding.AwayFromZero)
            : appliedFromReturnBsS;
        decimal surplusBsS = Math.Max(0m, PricingCalculator.RoundToDigital(availableCreditBsS - appliedFromReturnBsS));

        // Validar regla de CLIENTE GENERAL si queda excedente tras el cambio.
        if (surplusBsS > 0m && (exchangeCustomer == null || !CustomerCreditService.IsCustomerEligibleForAdvance(exchangeCustomer)))
        {
            throw new ArgumentException("El nuevo carrito es menor al crédito devuelto y no puede acreditarse saldo a favor a CLIENTE GENERAL. Seleccione un cliente registrado o agregue mercancía por igual o mayor valor.");
        }

        decimal remainingDifferenceBsS = Math.Max(0m, PricingCalculator.RoundToDigital(exchangeSale.TotalBsS - appliedFromReturnBsS));
        var payments = request.Payments ?? new List<ReturnExchangePaymentRequest>();

        var commercialMethodIds = payments
            .Where(p => string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
            .Select(p => p.PaymentMethodId)
            .Distinct()
            .ToList();
        var methodsById = commercialMethodIds.Count > 0
            ? await _context.PaymentMethods.AsNoTracking().Where(m => commercialMethodIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, cancellationToken)
            : new Dictionary<int, PaymentMethod>();

        string monetaryMode = profile.IsDual ? "Dual" : "Single";
        string? secondaryIso = profile.IsDual ? profile.SecondaryCurrencyCode : null;

        // Pre-validación integral de pagos ANTES de consumir factura o debitar Saldo a Favor.
        decimal walletPaidBsS = 0m;
        decimal nonCashCommercialPaidBsS = 0m;
        decimal cashPaidBsS = 0m;
        decimal localCashPaidBsS = 0m;
        int? firstLocalCashMethodId = null;
        bool needsCashDrawer = false;
        bool hasUsdNativePayment = false;
        var resolvedPayments = new List<ResolvedExchangePaymentLine>(payments.Count);
        var settlementTenders = new List<CheckoutSettlementTender>(payments.Count);

        foreach (var p in payments)
        {
            if (p.Amount < 0m || p.AmountLocal < 0m)
            {
                throw new ArgumentException("Los montos de pago de la diferencia no pueden ser negativos.");
            }

            if (p.Amount == 0m && p.AmountLocal == 0m)
            {
                continue;
            }

            var (consistentUsd, consistentLocal) = PaymentValidationHelper.ResolveConsistentPaymentAmounts(
                p.Amount,
                p.AmountLocal,
                effectiveRate);
            decimal amountUsd = Math.Round(consistentUsd, 2, MidpointRounding.AwayFromZero);
            decimal amountLocal = PricingCalculator.RoundToDigital(consistentLocal);

            if (!string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
            {
                if (exchangeCustomer == null || !CustomerCreditService.IsCustomerEligibleForAdvance(exchangeCustomer))
                {
                    throw new ArgumentException("Para consumir Saldo a Favor adicional debe seleccionar un cliente registrado.");
                }

                PaymentValidationHelper.EnsureCurrencyMatchesProfile(
                    profile.PrimaryCurrencyCode,
                    secondaryIso,
                    monetaryMode,
                    p.CustomerCreditCurrency,
                    "El Saldo a Favor");

                string normIso = CurrencyCodeNormalizer.NormalizeToIso(p.CustomerCreditCurrency)
                    ?? p.CustomerCreditCurrency.Trim().ToUpperInvariant();
                bool isUsdPocket = string.Equals(normIso, "USD", StringComparison.OrdinalIgnoreCase);
                decimal debitQty = isUsdPocket ? amountUsd : amountLocal;
                decimal pocketLineUsd = isUsdPocket ? debitQty : PricingCalculator.ToUSD(debitQty, effectiveRate);
                decimal pocketLineBsS = isUsdPocket ? PricingCalculator.ToBsS(debitQty, effectiveRate) : debitQty;

                walletPaidBsS = PricingCalculator.RoundToDigital(walletPaidBsS + pocketLineBsS);
                if (isUsdPocket)
                {
                    hasUsdNativePayment = true;
                }

                settlementTenders.Add(new CheckoutSettlementTender(
                    pocketLineUsd,
                    pocketLineBsS,
                    IsCash: false,
                    IsWallet: true,
                    IsPhysicalBsSCash: false,
                    IsUsdNative: isUsdPocket));
                resolvedPayments.Add(new ResolvedExchangePaymentLine(
                    IsWallet: true,
                    CustomerCreditCurrency: p.CustomerCreditCurrency,
                    IsUsdPocket: isUsdPocket,
                    DebitQuantity: debitQty,
                    PaymentMethod: null,
                    MethodCurrency: null,
                    AmountUsd: pocketLineUsd,
                    AmountLocal: pocketLineBsS,
                    Reference: PaymentReferenceRules.Normalize(p.Reference)));
                continue;
            }

            if (!methodsById.TryGetValue(p.PaymentMethodId, out var pm) || !pm.IsActive || pm.IsDeleted)
            {
                throw new ArgumentException($"Método de pago inválido o inactivo (ID {p.PaymentMethodId}).");
            }

            PaymentValidationHelper.EnsurePaymentMethodCurrencyMatchesProfile(
                profile.PrimaryCurrencyCode,
                secondaryIso,
                monetaryMode,
                pm);
            string? normalizedReference = PaymentValidationHelper.NormalizeAndValidateReference(pm, p.Reference);

            string methodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(pm.Currency, pm.Name);
            bool isLocalCashMethod = pm.IsCash && MonetaryRateResolver.IsSameCurrency(methodCurrency, profile.LocalPocketCode);
            bool isUsdMethod = string.Equals(
                CurrencyCodeNormalizer.NormalizeToIso(methodCurrency)
                    ?? PaymentMethodCurrencyResolver.Normalize(methodCurrency),
                PaymentMethodCurrencyResolver.Usd,
                StringComparison.Ordinal);
            bool isPhysicalBsSCash = pm.IsCash
                && !isUsdMethod
                && (CurrencyCodeNormalizer.IsLocal(methodCurrency)
                    || string.Equals(PaymentMethodCurrencyResolver.Normalize(methodCurrency), PaymentMethodCurrencyResolver.LocalCurrency, StringComparison.Ordinal));
            if (isUsdMethod)
            {
                hasUsdNativePayment = true;
            }

            if (pm.IsCash)
            {
                needsCashDrawer = true;
                cashPaidBsS = PricingCalculator.RoundToDigital(cashPaidBsS + amountLocal);
                if (isLocalCashMethod)
                {
                    firstLocalCashMethodId ??= pm.Id;
                    localCashPaidBsS = PricingCalculator.RoundToDigital(localCashPaidBsS + amountLocal);
                }
            }
            else
            {
                nonCashCommercialPaidBsS = PricingCalculator.RoundToDigital(nonCashCommercialPaidBsS + amountLocal);
            }

            settlementTenders.Add(new CheckoutSettlementTender(
                amountUsd,
                amountLocal,
                IsCash: pm.IsCash,
                IsWallet: false,
                IsPhysicalBsSCash: isPhysicalBsSCash,
                IsUsdNative: isUsdMethod));
            resolvedPayments.Add(new ResolvedExchangePaymentLine(
                IsWallet: false,
                CustomerCreditCurrency: null,
                IsUsdPocket: false,
                DebitQuantity: 0m,
                PaymentMethod: pm,
                MethodCurrency: methodCurrency,
                AmountUsd: amountUsd,
                AmountLocal: amountLocal,
                Reference: normalizedReference));
        }

        var tolerances = await CheckoutCalculationService.ResolveCheckoutTolerancesAsync(_settingsService, cancellationToken);

        decimal crossCurrencyOverage = hasUsdNativePayment ? CheckoutCalculationService.MinorRoundingToleranceBsS : 0m;
        if (walletPaidBsS > remainingDifferenceBsS + crossCurrencyOverage)
        {
            throw new ArgumentException("El monto aplicado desde Saldo a Favor no puede exceder la diferencia por pagar del cambio.");
        }

        decimal nonCashOverageTolerance = tolerances.ApplySaleTolerancesToElectronicMethods && nonCashCommercialPaidBsS > 0m
            ? Math.Max(tolerances.SaleOverpaymentToleranceBsS, crossCurrencyOverage)
            : crossCurrencyOverage;
        decimal nonCashAndWalletPaidBsS = PricingCalculator.RoundToDigital(walletPaidBsS + nonCashCommercialPaidBsS);
        if (nonCashAndWalletPaidBsS > remainingDifferenceBsS + nonCashOverageTolerance)
        {
            throw new ArgumentException("Los pagos electrónicos y/o Saldo a Favor no pueden exceder la diferencia por pagar del cambio ni generar vuelto en efectivo.");
        }

        var settlement = CheckoutCalculationService.EvaluateCheckoutSettlement(new CheckoutSettlementRequest
        {
            TotalBsS = remainingDifferenceBsS,
            TotalUsd = 0m,
            ExchangeRate = effectiveRate,
            CashBsSSettlementToleranceBsS = tolerances.SaleUnderpaymentToleranceBsS,
            SaleUnderpaymentToleranceBsS = tolerances.SaleUnderpaymentToleranceBsS,
            SaleOverpaymentToleranceBsS = tolerances.SaleOverpaymentToleranceBsS,
            ApplySaleTolerancesToElectronicMethods = tolerances.ApplySaleTolerancesToElectronicMethods,
            ForceLocalCurrencyDomain = true,
            Payments = settlementTenders
        });
        if (!settlement.IsFullyPaid)
        {
            decimal shortfallBsS = Math.Max(0m, settlement.RemainingBalanceBsS);
            throw new ArgumentException($"El pago de la diferencia de cambio es insuficiente. Faltan {profile.LocalCurrencySymbol} {shortfallBsS:N2}.");
        }

        decimal totalDifferencePaidBsS = settlement.TotalPaidBsS;
        decimal excessBsS = PricingCalculator.RoundToDigital(totalDifferencePaidBsS - remainingDifferenceBsS);
        var (changeUsd, changeBsS) = CheckoutCalculationService.ComputeValidatedCashChange(
            excessBsS,
            settlement.CashPaidBsS,
            effectiveRate,
            tolerances.SaleOverpaymentToleranceBsS,
            settlement.HasPhysicalBsSCash,
            settlement.NonCashPaidBsS > 0m,
            tolerances.ApplySaleTolerancesToElectronicMethods);
        if (changeBsS > 0m)
        {
            needsCashDrawer = true;
        }

        int? cashShiftId = null;
        Sales.Module.DTOs.CashDrawerSessionResponseDto? activeSession = null;
        if (needsCashDrawer)
        {
            activeSession = await _cashDrawerService.GetOrCreateActiveSessionAsync(effectiveRate, cancellationToken);
            await _cashDrawerService.LockOpenSessionForWriteAsync(activeSession.Id, cancellationToken);
            cashShiftId = activeSession.Id;
        }

        exchangeSale.InvoiceNumber = null;
        exchangeSale.Status = SaleStatus.Pending;
        _context.Sales.Add(exchangeSale);
        await _context.SaveChangesAsync(cancellationToken);

        // Registrar el tramo cubierto por el crédito de la devolución (sin movimiento de caja).
        if (appliedFromReturnBsS > 0m)
        {
            var returnCreditPayment = new SalePayment
            {
                SaleId = exchangeSale.Id,
                PaymentMethodId = null,
                SalesReturnId = salesReturn.Id,
                Amount = appliedFromReturnUsd,
                AmountBsS = appliedFromReturnBsS,
                ExchangeRate = snapshotRate,
                ReferenceNumber = salesReturn.ReturnNumber,
                CreatedAt = DateTime.UtcNow,
                CurrencyCode = profile.LocalCurrencySymbol,
                OriginalAmount = appliedFromReturnBsS
            };
            returnCreditPayment.ApplyFeeSnapshot(PaymentMethodFeeSnapshot.None);
            exchangeSale.Payments.Add(returnCreditPayment);
        }

        var feeRuleContexts = commercialMethodIds.Count > 0
            ? await PaymentMethodFeeResolver.LoadRuleContextsAsync(_context, commercialMethodIds, DateTime.UtcNow, cancellationToken)
            : new Dictionary<int, PaymentMethodFeeRuleContext>();

        var addedExchangeCashTransactions = new List<CashTransaction>();
        foreach (var line in resolvedPayments)
        {
            if (line.IsWallet)
            {
                var debit = await _customerCreditService.DebitPocketInTransactionAsync(
                    exchangeCustomer!.Id,
                    line.CustomerCreditCurrency!,
                    line.DebitQuantity,
                    CustomerCreditMovementType.PosConsumption,
                    effectiveRate,
                    actorUserId,
                    relatedSaleId: exchangeSale.Id,
                    reason: $"Diferencia en cambio {salesReturn.ReturnNumber} - Venta #{exchangeSale.Id}",
                    cancellationToken: cancellationToken);

                var walletPay = new SalePayment
                {
                    SaleId = exchangeSale.Id,
                    PaymentMethodId = null,
                    CustomerCreditMovementId = debit.PrimaryMovementId,
                    Amount = line.AmountUsd,
                    AmountBsS = line.AmountLocal,
                    ExchangeRate = snapshotRate,
                    ReferenceNumber = line.Reference ?? salesReturn.ReturnNumber,
                    CreatedAt = DateTime.UtcNow,
                    CurrencyCode = line.IsUsdPocket ? "USD" : profile.LocalCurrencySymbol,
                    OriginalAmount = line.DebitQuantity
                };
                walletPay.ApplyFeeSnapshot(PaymentMethodFeeSnapshot.None);
                exchangeSale.Payments.Add(walletPay);
                continue;
            }

            var pm = line.PaymentMethod!;
            string methodCurrency = line.MethodCurrency!;
            var feeSnapshot = feeRuleContexts.TryGetValue(pm.Id, out var feeCtx)
                ? PaymentMethodFeeResolver.ComputeSnapshot(feeCtx, line.AmountUsd, line.AmountLocal, effectiveRate, profile.LocalPocketCode)
                : PaymentMethodFeeSnapshot.None;

            var salePayment = new SalePayment
            {
                SaleId = exchangeSale.Id,
                PaymentMethodId = pm.Id,
                Amount = line.AmountUsd,
                AmountBsS = line.AmountLocal,
                ExchangeRate = snapshotRate,
                ReferenceNumber = line.Reference,
                CreatedAt = DateTime.UtcNow,
                CurrencyCode = methodCurrency,
                OriginalAmount = MonetaryRateResolver.IsSameCurrency(methodCurrency, "USD") ? line.AmountUsd : line.AmountLocal
            };
            salePayment.ApplyFeeSnapshot(feeSnapshot);
            exchangeSale.Payments.Add(salePayment);

            if (pm.IsCash && activeSession != null)
            {
                var cashTx = new CashTransaction
                {
                    SessionId = activeSession.Id,
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    AmountUsd = line.AmountUsd,
                    ExchangeRate = snapshotRate,
                    AmountLocal = line.AmountLocal,
                    IsPhysicalCash = true,
                    Description = $"Venta #{exchangeSale.Id} (Dif. cambio {salesReturn.ReturnNumber})",
                    TransactionTime = DateTime.UtcNow,
                    SaleId = exchangeSale.Id,
                    PaymentMethodId = pm.Id,
                    CurrencyCode = methodCurrency,
                    ReferenceNumber = line.Reference
                };
                _context.CashTransactions.Add(cashTx);
                addedExchangeCashTransactions.Add(cashTx);
            }
        }

        // Vuelto solo sobre el efectivo físico entregado en exceso contra la diferencia (nunca desde
        // Saldo a Favor, pagos electrónicos ni crédito de la devolución).
        HashSet<CashTransaction>? existingChangeCash = null;
        if (changeBsS > 0m && activeSession != null)
        {
            existingChangeCash = _context.CashTransactions.Local
                .Where(t => t.SessionId == activeSession.Id && t.SaleId == exchangeSale.Id && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment)
                .ToHashSet();

            await _cashDrawerService.RecordSaleChangeAsync(
                sessionId: activeSession.Id,
                changeUsd: changeUsd,
                changeBsS: changeBsS,
                exchangeRate: snapshotRate,
                description: $"Vuelto dif. cambio Venta #{exchangeSale.Id}",
                saleId: exchangeSale.Id,
                cashPaymentMethodId: firstLocalCashMethodId,
                pendingCashIncomeBsS: localCashPaidBsS,
                cancellationToken: cancellationToken);
        }

        exchangeSale.FinalPaidAmountBsS = PricingCalculator.RoundToDigital(exchangeSale.Payments.Sum(p => p.AmountBsS));
        exchangeSale.RoundingAdjustment = CheckoutCalculationService.ComputeRoundingAdjustment(
            exchangeSale.FinalPaidAmountBsS,
            exchangeSale.TotalBsS,
            changeBsS);

        // Descontar stock de la mercancía entregada en el cambio.
        var allowNegativeRaw = await _settingsService.GetSettingAsync(SettingKeys.AllowNegativeStock);
        bool allowNegativeStock = string.Equals(allowNegativeRaw, "True", StringComparison.OrdinalIgnoreCase);

        var stampedDeductions = stockDeductions
            .Select(d => d with { SaleId = exchangeSale.Id, Reason = $"Sale #{exchangeSale.Id} (Cambio {salesReturn.ReturnNumber})" })
            .ToList();
        await _inventoryService.UpdateStockBatchAsync(
            stampedDeductions,
            userId: actorUserId.ToString(),
            allowNegativeStock: allowNegativeStock,
            cancellationToken: cancellationToken);

        // Generar consecutivo fiscal solo después de validar pagos, débito, vuelto y stock.
        exchangeSale.InvoiceNumber = await InvoiceNumberGenerator.GenerateNextAsync(_context, cancellationToken);
        exchangeSale.Status = SaleStatus.Completed;

        foreach (var cashTx in addedExchangeCashTransactions)
        {
            cashTx.Description = $"Factura N° {exchangeSale.InvoiceNumber} (Dif. cambio {salesReturn.ReturnNumber})";
        }

        if (existingChangeCash != null && activeSession != null)
        {
            foreach (var changeTx in _context.CashTransactions.Local
                .Where(t => t.SessionId == activeSession.Id && t.SaleId == exchangeSale.Id && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment && !existingChangeCash.Contains(t)))
            {
                changeTx.Description = $"Vuelto dif. cambio Factura N° {exchangeSale.InvoiceNumber}";
            }
        }

        foreach (var creditMove in _context.CustomerCreditMovements.Local
            .Where(m => m.RelatedSaleId == exchangeSale.Id && m.MovementType == CustomerCreditMovementType.PosConsumption))
        {
            creditMove.Reason = $"Diferencia en cambio {salesReturn.ReturnNumber} - Factura N° {exchangeSale.InvoiceNumber}";
        }

        await _context.SaveChangesAsync(cancellationToken);

        return new ExchangeSettlementOutcome(exchangeSale, appliedFromReturnBsS, surplusBsS, cashShiftId);
    }

    private async Task<decimal> ResolveExchangeRateAsync(ReturnProfileContext profile, CancellationToken cancellationToken)
    {
        if (!profile.IsDual)
        {
            return 1m;
        }

        if (!string.Equals(profile.SecondaryCurrencyCode, LocalPocketCode, StringComparison.OrdinalIgnoreCase)
            && _currencyRateService != null)
        {
            var quote = await _currencyRateService.GetRateAsync(profile.PrimaryCurrencyCode, profile.SecondaryCurrencyCode, null, cancellationToken);
            if (quote.Rate > 0m)
            {
                return quote.Rate;
            }
        }

        decimal today = _todayRateProvider != null
            ? await _todayRateProvider.GetEffectiveTodayRateAsync(cancellationToken)
            : await _inventoryService.GetTodayExchangeRateAsync(cancellationToken);
        if (today <= 0m)
        {
            throw new InvalidOperationException("No existe una tasa de cambio válida para emitir la factura de cambio.");
        }

        return today;
    }

}
