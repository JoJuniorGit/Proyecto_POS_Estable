using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public partial class SalesService
{
    private sealed record CheckoutPaymentPrevalidation(
        Dictionary<int, PaymentMethod> PaymentMethods,
        bool HasCustomerCreditPayment);

    private sealed record CheckoutTotalsResult(
        decimal TotalPaidUsd,
        decimal RemainingBalanceUsd,
        decimal TotalPaidBsSDomain,
        decimal RemainingBalanceBsS,
        bool IsFullyPaid,
        decimal CashPaidBsS,
        bool HasPhysicalBsSCash,
        decimal PhysicalBsSCashPaidBsS,
        decimal NonCashPaidBsS);

    private async Task<CheckoutPaymentPrevalidation> ValidateAndLoadCheckoutPaymentMethodsAsync(
        Sale sale,
        IReadOnlyList<PaymentInfo> payments,
        MonetaryProfileSnapshot monetaryProfile,
        decimal exchangeRate,
        CancellationToken cancellationToken)
    {
        // PERF-06: Pre-validación de métodos de pago y carga de catálogo fuera de la transacción
        // y del advisory lock para reducir la ventana de contención sobre tablas de ventas/caja.
        var paymentMethodsDict = new Dictionary<int, PaymentMethod>();
        bool hasCustomerCreditPayment = payments.Any(p => !string.IsNullOrWhiteSpace(p.CustomerCreditCurrency));
        if (payments.Count == 0)
        {
            return new CheckoutPaymentPrevalidation(paymentMethodsDict, hasCustomerCreditPayment);
        }

        var paymentMethodIds = payments
            .Where(p => string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
            .Select(p => p.PaymentMethodId)
            .Distinct()
            .ToList();
        if (paymentMethodIds.Count > 0)
        {
            paymentMethodsDict = await _context.PaymentMethods
                .AsNoTracking()
                .Where(pm => paymentMethodIds.Contains(pm.Id))
                .ToDictionaryAsync(pm => pm.Id, cancellationToken);
        }

        foreach (var p in payments)
        {
            if (p.Amount < 0m || p.AmountLocal < 0m)
            {
                throw new ArgumentException($"La validación del método de pago (PaymentMethodId={p.PaymentMethodId}) rechaza montos negativos. Monto USD={p.Amount}, Monto Bs.S={p.AmountLocal}.");
            }

            if (!string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
            {
                if (_customerCreditService == null)
                {
                    throw new InvalidOperationException("El servicio de saldo a favor no está configurado en esta instancia.");
                }

                if (!sale.CustomerId.HasValue)
                {
                    throw new ArgumentException("Para pagar con Saldo a Favor debe seleccionar un cliente registrado.");
                }

                if (p.Amount > 0m || p.AmountLocal > 0m)
                {
                    ResolveConsistentPaymentAmounts(p.Amount, p.AmountLocal, exchangeRate);
                }

                continue;
            }

            _ = ResolveConsistentPaymentAmounts(p.Amount, p.AmountLocal, exchangeRate);

            paymentMethodsDict.TryGetValue(p.PaymentMethodId, out var paymentMethod);

            // 8.6-B3: Validación pre-persistencia del método de pago: un PaymentMethodId inexistente
            // o inactivo aborta el cobro (evita asociar pagos a configuraciones inválidas).
            if (paymentMethod == null || !paymentMethod.IsActive)
            {
                throw new ArgumentException($"Método de pago inválido o inactivo: PaymentMethodId={p.PaymentMethodId}. Verifique la configuración de métodos de pago.");
            }

            // 8.211-T3c3b2 (S7/S8): el método debe pertenecer al perfil monetario activo.
            EnsurePaymentMethodCurrencyMatchesProfile(monetaryProfile, paymentMethod);
            PaymentValidationHelper.NormalizeAndValidateReference(paymentMethod, p.Reference);

            // Multi-leg Change (S1): all physical/electronic tender methods accept 2-decimal
            // amounts; the legacy local-cash integer-only restriction is removed.
        }

        return new CheckoutPaymentPrevalidation(paymentMethodsDict, hasCustomerCreditPayment);
    }

    private static CheckoutTotalsResult ComputeCheckoutPaymentTotals(
        Sale sale,
        IReadOnlyList<PaymentInfo> payments,
        IReadOnlyDictionary<int, PaymentMethod> paymentMethodsDict,
        decimal exchangeRate,
        CheckoutToleranceSettingsDto tolerances)
    {
        // 22A-S1 + Audit #4: resolve every tender ONCE into a single list and run the shared
        // method-aware settlement validator used by preview, hold and exchange.
        var resolvedPayments = new List<ResolvedCheckoutPayment>(sale.Payments.Count + payments.Count);
        foreach (var existing in sale.Payments)
        {
            var (existingUsd, existingBsS) = CheckoutCalculationService.ResolveProjectedPaymentValuation(
                existing.Amount,
                existing.AmountBsS,
                existing.ExchangeRate,
                exchangeRate);

            CheckoutPaymentTenderKind existingKind;
            if (existing.CustomerCreditMovementId.HasValue || existing.SalesReturnId.HasValue)
            {
                existingKind = CheckoutPaymentTenderKind.Wallet;
            }
            else if (existing.PaymentMethodId.HasValue
                     && paymentMethodsDict.TryGetValue(existing.PaymentMethodId.Value, out var existingPm)
                     && existingPm.IsCash)
            {
                existingKind = CheckoutPaymentTenderKind.Cash;
            }
            else
            {
                existingKind = CheckoutPaymentTenderKind.NonCash;
            }

            string? existingCurrency = existing.PaymentMethodId.HasValue
                && paymentMethodsDict.TryGetValue(existing.PaymentMethodId.Value, out var existingMethod)
                    ? PaymentMethodCurrencyResolver.ResolveStoredOrName(existingMethod.Currency, existingMethod.Name)
                    : existing.CurrencyCode;
            bool existingIsUsd = IsUsdCurrency(existingCurrency);
            bool existingIsLocalBsS = IsBsSCurrency(existingCurrency);
            resolvedPayments.Add(new ResolvedCheckoutPayment(
                existingUsd,
                existingBsS,
                existingKind,
                existingKind == CheckoutPaymentTenderKind.Cash && !existingIsUsd && (existingIsLocalBsS || string.IsNullOrWhiteSpace(existingCurrency)),
                existingIsUsd));
        }

        foreach (var payment in payments)
        {
            var (newUsd, newBsS) = ResolveConsistentPaymentAmounts(
                payment.Amount,
                payment.AmountLocal,
                exchangeRate);

            bool isWallet = !string.IsNullOrWhiteSpace(payment.CustomerCreditCurrency);
            paymentMethodsDict.TryGetValue(payment.PaymentMethodId, out var pm);
            string? currencyCode = isWallet
                ? payment.CustomerCreditCurrency
                : pm is not null
                    ? PaymentMethodCurrencyResolver.ResolveStoredOrName(pm.Currency, pm.Name)
                    : (payment.Amount > 0m && payment.AmountLocal <= 0m ? PaymentMethodCurrencyResolver.Usd : null);
            CheckoutPaymentTenderKind newKind;
            if (isWallet)
            {
                newKind = CheckoutPaymentTenderKind.Wallet;
            }
            else if (pm is not null && pm.IsCash)
            {
                newKind = CheckoutPaymentTenderKind.Cash;
            }
            else
            {
                newKind = CheckoutPaymentTenderKind.NonCash;
            }

            bool newIsUsd = isWallet
                ? IsUsdCurrency(currencyCode)
                : payment.Amount > 0m
                    && (payment.AmountLocal <= 0m || IsUsdCurrency(currencyCode));
            bool newIsLocalBsS = IsBsSCurrency(currencyCode);
            resolvedPayments.Add(new ResolvedCheckoutPayment(
                newUsd,
                newBsS,
                newKind,
                newKind == CheckoutPaymentTenderKind.Cash && !newIsUsd && (newIsLocalBsS || string.IsNullOrWhiteSpace(currencyCode)),
                newIsUsd));
        }

        var paymentTotals = CheckoutPaymentTotals.Compute(
            resolvedPayments,
            sale.TotalBsS,
            sale.TotalUSD,
            exchangeRate,
            tolerances.SaleUnderpaymentToleranceBsS,
            forceLocalCurrencyDomain: false,
            saleOverpaymentToleranceBsS: tolerances.SaleOverpaymentToleranceBsS,
            applySaleTolerancesToElectronicMethods: tolerances.ApplySaleTolerancesToElectronicMethods);

        return new CheckoutTotalsResult(
            paymentTotals.TotalPaidUsd,
            paymentTotals.RemainingBalanceUsd,
            paymentTotals.TotalPaidBsS,
            paymentTotals.RemainingBalanceBsS,
            paymentTotals.IsFullyPaid,
            paymentTotals.CashPaidBsS,
            paymentTotals.HasPhysicalBsSCash,
            paymentTotals.PhysicalBsSCashPaidBsS,
            paymentTotals.NonCashPaidBsS);
    }

    private static bool IsUsdCurrency(string? currencyCode)
        => string.Equals(
            CurrencyCodeNormalizer.NormalizeToIso(currencyCode) ?? PaymentMethodCurrencyResolver.Normalize(currencyCode),
            PaymentMethodCurrencyResolver.Usd,
            StringComparison.Ordinal);

    private static bool IsBsSCurrency(string? currencyCode)
        => CurrencyCodeNormalizer.IsLocal(currencyCode)
            || string.Equals(PaymentMethodCurrencyResolver.Normalize(currencyCode), PaymentMethodCurrencyResolver.LocalCurrency, StringComparison.Ordinal);

    private async Task<List<CashTransaction>> PersistCheckoutPaymentsAsync(
        Sale sale,
        IReadOnlyList<PaymentInfo> payments,
        IReadOnlyDictionary<int, PaymentMethod> paymentMethodsDict,
        MonetaryProfileSnapshot monetaryProfile,
        decimal exchangeRate,
        int activeSessionId,
        int? actingUserId,
        CancellationToken cancellationToken)
    {
        var addedCashIncomeTransactions = new List<CashTransaction>();
        if (payments.Count == 0)
        {
            return addedCashIncomeTransactions;
        }

        string localCurrencyCode = ResolveLocalCurrencyCode(monetaryProfile);

        // Paso 14 (F2-S5): una sola carga de contextos de comision para todo el
        // multipago; cada linea calcula su snapshot con la matematica compartida del
        // resolver en lugar de consultar el metodo/regla por pago.
        var commercialMethodIds = payments
            .Where(p => string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
            .Select(p => p.PaymentMethodId)
            .Distinct()
            .ToList();
        var feeRuleContexts = commercialMethodIds.Count > 0
            ? await PaymentMethodFeeResolver.LoadRuleContextsAsync(
                _context,
                commercialMethodIds,
                DateTime.UtcNow,
                cancellationToken)
            : new Dictionary<int, PaymentMethodFeeRuleContext>();

        foreach (var p in payments)
        {
            var (amountUsd, amountLocal) = ResolveConsistentPaymentAmounts(p.Amount, p.AmountLocal, exchangeRate);

            if (!string.IsNullOrWhiteSpace(p.CustomerCreditCurrency))
            {
                if (amountUsd <= 0m && amountLocal <= 0m)
                {
                    continue;
                }

                var normalizedIso = CurrencyCodeNormalizer.NormalizeToIso(p.CustomerCreditCurrency) ?? p.CustomerCreditCurrency.Trim().ToUpperInvariant();
                bool isUsdPocket = string.Equals(normalizedIso, "USD", StringComparison.OrdinalIgnoreCase);
                decimal pocketDebitAmount = isUsdPocket
                    ? Math.Round(amountUsd, 2, MidpointRounding.AwayFromZero)
                    : Math.Round(amountLocal, 2, MidpointRounding.AwayFromZero);

                decimal effectiveUsd = isUsdPocket
                    ? pocketDebitAmount
                    : Math.Round(amountUsd, 2, MidpointRounding.AwayFromZero);
                decimal effectiveLocal = isUsdPocket
                    ? PricingCalculator.ToBsS(pocketDebitAmount, exchangeRate)
                    : pocketDebitAmount;

                var debit = await _customerCreditService!.DebitPocketInTransactionAsync(
                    sale.CustomerId!.Value,
                    p.CustomerCreditCurrency!,
                    pocketDebitAmount,
                    CustomerCreditMovementType.PosConsumption,
                    exchangeRate,
                    actingUserId ?? sale.CashierId ?? 1,
                    relatedSaleId: sale.Id,
                    reason: $"Cobro en POS - Venta #{sale.Id}",
                    cancellationToken: cancellationToken);

                string creditCurrencyLabel = string.Equals(debit.CanonicalCurrency, "VES", StringComparison.OrdinalIgnoreCase)
                    ? "Bs.S"
                    : debit.CanonicalCurrency;

                var creditPaymentEntity = new SalePayment
                {
                    SaleId = sale.Id,
                    PaymentMethodId = null,
                    CustomerCreditMovementId = debit.PrimaryMovementId,
                    Amount = effectiveUsd,
                    AmountBsS = effectiveLocal,
                    ExchangeRate = exchangeRate,
                    ReferenceNumber = PaymentReferenceRules.Normalize(p.Reference),
                    CreatedAt = DateTime.UtcNow,
                    CurrencyCode = creditCurrencyLabel,
                    OriginalAmount = pocketDebitAmount
                };
                creditPaymentEntity.ApplyFeeSnapshot(PaymentMethodFeeSnapshot.None);
                sale.Payments.Add(creditPaymentEntity);
                continue;
            }

            paymentMethodsDict.TryGetValue(p.PaymentMethodId, out var paymentMethod);

            _logger?.LogDebug("[CURRENCY CONVERSION DEBUG] Método: {Method}, Monto Bs.S: {BsS}, Tasa AppliedRate: {Rate}, Monto USD Calculado: {Usd}", p.PaymentMethodId, amountLocal, exchangeRate, amountUsd);

            var currencyCode = ResolvePaymentMethodCurrency(paymentMethod);
            var paymentEntity = new SalePayment
            {
                SaleId = sale.Id,
                PaymentMethodId = p.PaymentMethodId,
                Amount = Math.Round(amountUsd, 2, MidpointRounding.AwayFromZero),
                AmountBsS = Math.Round(amountLocal, 2, MidpointRounding.AwayFromZero),
                ExchangeRate = exchangeRate,
                ReferenceNumber = PaymentValidationHelper.NormalizeAndValidateReference(paymentMethod, p.Reference),
                CreatedAt = DateTime.UtcNow,
                CurrencyCode = currencyCode,
                OriginalAmount = ResolveOriginalAmount(amountUsd, amountLocal, currencyCode)
            };

            // Paso 14 (S7/F2-S5): la comision es un costo del negocio; se congela aqui y
            // no participa de los totales, la tasa ni el vuelto que se cobra al cliente.
            // Un contexto ausente (catalogo legacy) conserva el snapshot None.
            var feeSnapshot = feeRuleContexts.TryGetValue(p.PaymentMethodId, out var feeRuleContext)
                ? PaymentMethodFeeResolver.ComputeSnapshot(
                    feeRuleContext,
                    amountUsd,
                    amountLocal,
                    exchangeRate,
                    localCurrencyCode)
                : PaymentMethodFeeSnapshot.None;
            paymentEntity.ApplyFeeSnapshot(feeSnapshot);

            sale.Payments.Add(paymentEntity);

            if ((amountUsd > 0m || amountLocal > 0m) && paymentMethod != null && paymentMethod.IsCash)
            {
                var cashTx = new CashTransaction
                {
                    SessionId = activeSessionId,
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    AmountUsd = Math.Round(amountUsd, 2, MidpointRounding.AwayFromZero),
                    ExchangeRate = exchangeRate,
                    AmountLocal = Math.Round(amountLocal, 2, MidpointRounding.AwayFromZero),
                    IsPhysicalCash = true,
                    Description = $"Venta #{sale.Id}",
                    TransactionTime = DateTime.UtcNow,
                    SaleId = sale.Id,
                    PaymentMethodId = p.PaymentMethodId,
                    // 8.211-T3b3 (S6): la moneda del ingreso fisico acompania al metodo.
                    CurrencyCode = currencyCode,
                    ReferenceNumber = paymentEntity.ReferenceNumber
                };
                _context.CashTransactions.Add(cashTx);
                addedCashIncomeTransactions.Add(cashTx);
            }
        }

        return addedCashIncomeTransactions;
    }
}
