using Core.Entities;
using Core.Helpers;
using Microsoft.Extensions.Logging;
using Sales.Module.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public partial class SalesService
{
    // H-SAL-3: Registro de vuelto como egreso (Expense) y validación de límites de sobrepago
    // 8.6-C1: El vuelto pasa por CashDrawerService.RecordSaleChangeAsync, que aplica advisory lock
    // y verifica que la caja tenga saldo para cubrirlo (evita saldo negativo).
    // 8.185-T3 (decisión mantenedor): el vuelto es DUAL — el exceso se mide contra el total
    // EFECTIVO Bs.S (pagos USD acreditados a la tasa anclada), no contra el canónico. Pagar
    // exacto el efectivo publicado no devuelve el escalón de la política (queda en caja) y un
    // pago por encima devuelve SOLO el exceso contra el efectivo. Con ExactMath (efectivo ==
    // canónico) el resultado coincide con el contrato previo (tolerancia 0.05 USD escalada).
    private async Task RecordCheckoutCashChangeAsync(
        Sale sale,
        MonetaryProfileSnapshot monetaryProfile,
        IReadOnlyDictionary<int, PaymentMethod> paymentMethodsDict,
        decimal exchangeRate,
        decimal remainingBalanceBsS,
        decimal toleranceBsS,
        decimal cashPaidBsS,
        int activeSessionId,
        CancellationToken cancellationToken)
    {
        if (remainingBalanceBsS >= -toleranceBsS)
        {
            return;
        }

        decimal changeBsS = Math.Abs(remainingBalanceBsS);
        if (cashPaidBsS <= 0m || changeBsS > cashPaidBsS + toleranceBsS)
        {
            throw new ArgumentException("El vuelto en efectivo solo puede provenir de efectivo físico entregado y no puede superar el efectivo recibido.");
        }

        if (changeBsS > cashPaidBsS)
        {
            changeBsS = cashPaidBsS;
        }

        decimal changeUsd = PricingCalculator.ToUSD(changeBsS, exchangeRate);
        if (changeUsd > 100m && changeUsd > sale.TotalUSD)
        {
            throw new ArgumentException($"El sobrepago o vuelto requerido (${changeUsd:F2} USD) excede los límites operacionales de seguridad.");
        }

        // El vuelto se entrega en la moneda local de la gaveta: Single usa la primaria y
        // Dual la secundaria normalizada (VES se presenta como Bs.S). Se atribuye al
        // efectivo de esa moneda, nunca al primer efectivo del pago original (puede ser USD).
        string localDrawerCurrency = ResolveLocalDrawerCurrency(monetaryProfile);

        int? cashMethodId = null;
        foreach (var paymentMethodId in sale.Payments
            .Where(p => p.PaymentMethodId.HasValue)
            .Select(p => p.PaymentMethodId!.Value)
            .Distinct())
        {
            if (paymentMethodsDict.TryGetValue(paymentMethodId, out var cashMethod)
                && cashMethod.IsCash
                && string.Equals(
                    PaymentMethodCurrencyResolver.ResolveStoredOrName(cashMethod.Currency, cashMethod.Name),
                    localDrawerCurrency,
                    StringComparison.Ordinal))
            {
                cashMethodId = paymentMethodId;
                break;
            }
        }

        // Ingresos cash de la venta aún en el tracker (persistidos junto con todo el cobro): se informan
        // al chequeo de saldo para que el vuelto NO se rechace por no verlos aún en la BD.
        // Solo el efectivo de la moneda local de la gaveta financia un vuelto en esa moneda.
        decimal pendingCashIncomeBsS = _context.CashTransactions.Local
            .Where(t => t.SessionId == activeSessionId
                     && t.Type == CashTransactionType.Income
                     && t.Source == CashTransactionSource.SalePayment
                     && t.IsPhysicalCash
                     && t.PaymentMethodId.HasValue
                     && paymentMethodsDict.TryGetValue(t.PaymentMethodId.Value, out var localCashMethod)
                     && localCashMethod.IsCash
                     && string.Equals(
                         PaymentMethodCurrencyResolver.ResolveStoredOrName(localCashMethod.Currency, localCashMethod.Name),
                         localDrawerCurrency,
                         StringComparison.Ordinal))
            .Sum(t => t.AmountLocal);

        var existingChangeLocalEntries = _context.CashTransactions.Local
            .Where(t => t.SessionId == activeSessionId && t.SaleId == sale.Id && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment)
            .ToHashSet();

        await _cashDrawerService.RecordSaleChangeAsync(
            sessionId: activeSessionId,
            changeUsd: changeUsd,
            changeBsS: changeBsS,
            exchangeRate: exchangeRate,
            description: $"Vuelto Venta #{sale.Id}",
            saleId: sale.Id,
            cashPaymentMethodId: cashMethodId,
            pendingCashIncomeBsS: pendingCashIncomeBsS,
            cancellationToken: cancellationToken);

        foreach (var changeTx in _context.CashTransactions.Local
            .Where(t => t.SessionId == activeSessionId && t.SaleId == sale.Id && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment && !existingChangeLocalEntries.Contains(t)))
        {
            changeTx.Description = $"__CHANGE_SALE_{sale.Id}__";
        }

        _logger?.LogInformation("[SalesService] Vuelto registrado en caja: ${ChangeUsd} USD / Bs. {ChangeBsS} para Venta #{SaleId}",
            changeUsd, changeBsS, sale.Id);
    }
}
