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
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class SalesReturnService
{
    private sealed record ExchangeSettlementOutcome(
        Sale ExchangeSale,
        decimal AppliedCreditBsS,
        decimal SurplusCreditBsS,
        int? CashShiftId);

    private async Task<ExchangeSettlementOutcome> CreateAndSettleExchangeOrderAsync(
        SalesReturn salesReturn,
        Sale originalSale,
        Customer? targetCustomer,
        decimal availableCreditBsS,
        ReturnExchangeOrderRequest request,
        ReturnProfileContext profile,
        int actorUserId,
        int authorizedByUserId,
        CancellationToken cancellationToken)
    {
        if (request.Items == null || request.Items.Count == 0)
        {
            throw new ArgumentException("El Cambio por Mercancía requiere al menos un producto.");
        }

        decimal effectiveRate = await ResolveExchangeRateAsync(profile, cancellationToken);
        decimal snapshotRate = profile.IsDual
            ? PricingCalculator.RoundExchangeRateCeiling(effectiveRate)
            : 1m;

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
            var nrd = await _settingsService.GetSettingAsync("NeverRoundDown");
            neverRoundDown = !string.Equals(nrd, "False", StringComparison.OrdinalIgnoreCase);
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
            AppliedRateSource = profile.IsDual ? "Bcv" : "Identity"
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
        exchangeSale.InvoiceNumber = await InvoiceNumberGenerator.GenerateNextAsync(_context, cancellationToken);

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

        int? cashShiftId = null;
        decimal commercialPaidBsS = 0m;
        decimal commercialCashBsS = 0m;
        int? firstLocalCashMethodId = null;

        bool needsCashDrawer = payments.Any(p => string.IsNullOrWhiteSpace(p.CustomerCreditCurrency)
            && (p.Amount > 0m || p.AmountLocal > 0m)
            && methodsById.TryGetValue(p.PaymentMethodId, out var pm) && pm.IsCash);

        Sales.Module.DTOs.CashDrawerSessionResponseDto? activeSession = null;
        if (needsCashDrawer)
        {
            activeSession = await _cashDrawerService.GetOrCreateActiveSessionAsync(effectiveRate, cancellationToken);
            await _cashDrawerService.LockOpenSessionForWriteAsync(activeSession.Id, cancellationToken);
            cashShiftId = activeSession.Id;
        }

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

            if (!string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
            {
                if (exchangeCustomer == null || !CustomerCreditService.IsCustomerEligibleForAdvance(exchangeCustomer))
                {
                    throw new ArgumentException("Para consumir Saldo a Favor adicional debe seleccionar un cliente registrado.");
                }

                decimal pocketUsd = p.Amount > 0m ? Math.Round(p.Amount, 2, MidpointRounding.AwayFromZero) : PricingCalculator.ToUSD(p.AmountLocal, effectiveRate);
                decimal pocketLocal = p.AmountLocal > 0m ? PricingCalculator.RoundToDigital(p.AmountLocal) : PricingCalculator.ToBsS(pocketUsd, effectiveRate);
                string normIso = CurrencyCodeNormalizer.NormalizeToIso(p.CustomerCreditCurrency) ?? p.CustomerCreditCurrency.Trim().ToUpperInvariant();
                bool isUsdPocket = string.Equals(normIso, "USD", StringComparison.OrdinalIgnoreCase);
                decimal debitQty = isUsdPocket ? pocketUsd : pocketLocal;

                var debit = await _customerCreditService.DebitPocketInTransactionAsync(
                    exchangeCustomer.Id,
                    p.CustomerCreditCurrency,
                    debitQty,
                    CustomerCreditMovementType.PosConsumption,
                    effectiveRate,
                    actorUserId,
                    relatedSaleId: exchangeSale.Id,
                    reason: $"Diferencia en cambio {salesReturn.ReturnNumber} - Factura N° {exchangeSale.InvoiceNumber}",
                    cancellationToken: cancellationToken);

                var walletPay = new SalePayment
                {
                    SaleId = exchangeSale.Id,
                    PaymentMethodId = null,
                    CustomerCreditMovementId = debit.PrimaryMovementId,
                    Amount = isUsdPocket ? debitQty : PricingCalculator.ToUSD(debitQty, effectiveRate),
                    AmountBsS = isUsdPocket ? PricingCalculator.ToBsS(debitQty, effectiveRate) : debitQty,
                    ExchangeRate = snapshotRate,
                    ReferenceNumber = p.Reference ?? salesReturn.ReturnNumber,
                    CreatedAt = DateTime.UtcNow,
                    CurrencyCode = isUsdPocket ? "USD" : profile.LocalCurrencySymbol,
                    OriginalAmount = debitQty
                };
                walletPay.ApplyFeeSnapshot(PaymentMethodFeeSnapshot.None);
                exchangeSale.Payments.Add(walletPay);
                commercialPaidBsS = PricingCalculator.RoundToDigital(commercialPaidBsS + walletPay.AmountBsS);
                continue;
            }

            if (!methodsById.TryGetValue(p.PaymentMethodId, out var pm) || !pm.IsActive || pm.IsDeleted)
            {
                throw new ArgumentException($"Método de pago inválido o inactivo (ID {p.PaymentMethodId}).");
            }

            decimal amountUsd = p.Amount > 0m ? Math.Round(p.Amount, 2, MidpointRounding.AwayFromZero) : PricingCalculator.ToUSD(p.AmountLocal, effectiveRate);
            decimal amountLocal = p.AmountLocal > 0m ? PricingCalculator.RoundToDigital(p.AmountLocal) : PricingCalculator.ToBsS(amountUsd, effectiveRate);
            string methodCurrency = PaymentMethodCurrencyResolver.ResolveStoredOrName(pm.Currency, pm.Name);

            var feeSnapshot = feeRuleContexts.TryGetValue(p.PaymentMethodId, out var feeCtx)
                ? PaymentMethodFeeResolver.ComputeSnapshot(feeCtx, amountUsd, amountLocal, effectiveRate, profile.LocalPocketCode)
                : PaymentMethodFeeSnapshot.None;

            var salePayment = new SalePayment
            {
                SaleId = exchangeSale.Id,
                PaymentMethodId = pm.Id,
                Amount = amountUsd,
                AmountBsS = amountLocal,
                ExchangeRate = snapshotRate,
                ReferenceNumber = p.Reference,
                CreatedAt = DateTime.UtcNow,
                CurrencyCode = methodCurrency,
                OriginalAmount = MonetaryRateResolver.IsSameCurrency(methodCurrency, "USD") ? amountUsd : amountLocal
            };
            salePayment.ApplyFeeSnapshot(feeSnapshot);
            exchangeSale.Payments.Add(salePayment);
            commercialPaidBsS = PricingCalculator.RoundToDigital(commercialPaidBsS + amountLocal);

            if (pm.IsCash && activeSession != null)
            {
                if (MonetaryRateResolver.IsSameCurrency(methodCurrency, profile.LocalPocketCode))
                {
                    firstLocalCashMethodId ??= pm.Id;
                    commercialCashBsS += amountLocal;
                }

                _context.CashTransactions.Add(new CashTransaction
                {
                    SessionId = activeSession.Id,
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    AmountUsd = amountUsd,
                    ExchangeRate = snapshotRate,
                    AmountLocal = amountLocal,
                    IsPhysicalCash = true,
                    Description = $"Factura N° {exchangeSale.InvoiceNumber} (Dif. cambio {salesReturn.ReturnNumber})",
                    TransactionTime = DateTime.UtcNow,
                    SaleId = exchangeSale.Id,
                    PaymentMethodId = pm.Id,
                    CurrencyCode = methodCurrency
                });
            }
        }

        decimal shortfallBsS = PricingCalculator.RoundToDigital(remainingDifferenceBsS - commercialPaidBsS);
        if (shortfallBsS > 0.05m * effectiveRate)
        {
            throw new ArgumentException($"El pago de la diferencia de cambio es insuficiente. Faltan {profile.LocalCurrencySymbol} {shortfallBsS:N2}.");
        }

        // Vuelto solo sobre el pago comercial en exceso contra la diferencia (nunca del crédito de devolución).
        decimal commercialExcessBsS = PricingCalculator.RoundToDigital(commercialPaidBsS - remainingDifferenceBsS);
        if (commercialExcessBsS > 0.05m * effectiveRate && activeSession != null)
        {
            decimal changeUsd = PricingCalculator.ToUSD(commercialExcessBsS, effectiveRate);
            await _cashDrawerService.RecordSaleChangeAsync(
                sessionId: activeSession.Id,
                changeUsd: changeUsd,
                changeBsS: commercialExcessBsS,
                exchangeRate: snapshotRate,
                description: $"Vuelto dif. cambio Factura N° {exchangeSale.InvoiceNumber}",
                saleId: exchangeSale.Id,
                cashPaymentMethodId: firstLocalCashMethodId,
                pendingCashIncomeBsS: commercialCashBsS,
                cancellationToken: cancellationToken);
        }

        exchangeSale.FinalPaidAmountBsS = exchangeSale.Payments.Sum(p => p.AmountBsS);

        // Descontar stock de la mercancía entregada en el cambio.
        var allowNegativeRaw = await _settingsService.GetSettingAsync(SettingKeys.AllowNegativeStock);
        bool allowNegativeStock = string.Equals(allowNegativeRaw, "True", StringComparison.OrdinalIgnoreCase);

        var stampedDeductions = stockDeductions
            .Select(d => d with { SaleId = exchangeSale.Id, Reason = $"Sale #{exchangeSale.InvoiceNumber} (Cambio {salesReturn.ReturnNumber})" })
            .ToList();
        await _inventoryService.UpdateStockBatchAsync(
            stampedDeductions,
            userId: actorUserId.ToString(),
            allowNegativeStock: allowNegativeStock,
            cancellationToken: cancellationToken);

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
