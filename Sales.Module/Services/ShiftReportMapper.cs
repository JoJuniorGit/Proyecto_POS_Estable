using Core.Helpers;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using System.Collections.Generic;
using System.Linq;

namespace Sales.Module.Services;

public static class ShiftReportMapper
{
    public static DailyClosureResponseDto MapClosure(
        DailyClosure closure,
        PettyCashSummaryDto? pettyCashSummary = null,
        CustomerCreditClosureSummaryDto? customerCreditSummary = null,
        IReadOnlyList<ElectronicRefundClosureDto>? electronicRefunds = null,
        RefundsSummaryDto? refundsSummary = null,
        IReadOnlyList<RefundByMethodDto>? refundsByMethod = null,
        IReadOnlyList<RefundItemDto>? refundItems = null)
    {
        return new DailyClosureResponseDto(
            closure.Id,
            closure.ClosureDate,
            closure.UserId,
            closure.ExchangeRate,
            closure.TotalExpectedBsS,
            closure.TotalActualBsS,
            closure.TotalDifferenceBsS,
            closure.Observation,
            closure.Details.Select(MapDetail).ToList(),
            pettyCashSummary,
            closure.ExpectedClosingBalanceUsd,
            closure.ActualClosingBalanceUsd,
            closure.DifferenceUsd,
            customerCreditSummary,
            electronicRefunds,
            closure.CashierName,
            closure.CashierCedula,
            RefundsSummary: refundsSummary,
            RefundsByMethod: refundsByMethod ?? refundsSummary?.ByMethod,
            RefundItems: refundItems ?? refundsSummary?.Items);
    }

    /// <summary>
    /// T2b (S2): agrega el renglón OPEX del cierre. El caller entrega únicamente los gastos
    /// <see cref="PettyCashStatus.Active"/> de la ventana; el desglose se ordena por categoría
    /// para que el reporte sea determinista.
    /// </summary>
    public static PettyCashSummaryDto MapPettyCashSummary(IEnumerable<PettyCashExpense> expenses)
    {
        var materialized = expenses as IReadOnlyList<PettyCashExpense> ?? expenses.ToList();

        var byCategory = materialized
            .GroupBy(expense => expense.Category)
            .OrderBy(group => group.Key)
            .Select(group => new PettyCashCategorySummaryDto(
                group.Key,
                group.Count(),
                group.Sum(expense => expense.AmountBsS),
                group.Sum(expense => expense.AmountUsd)))
            .ToList();

        return new PettyCashSummaryDto(
            materialized.Count,
            materialized.Sum(expense => expense.AmountBsS),
            materialized.Sum(expense => expense.AmountUsd),
            byCategory);
    }

    private static ClosureDetailResponseDto MapDetail(ClosureDetail detail)
    {
        // 8.211-T3b2 (S8/S10): solo se publica la moneda PERSISTIDA del método cuando la navegación
        // fue cargada. Sin navegación (fila legada) el campo queda null y los consumidores aplican
        // la regla histórica por nombre; así el JSON de cierres previos no cambia.
        string? paymentMethodCurrency = detail.PaymentMethod is null
            ? null
            : PaymentMethodCurrencyResolver.ResolveStoredOrName(
                detail.PaymentMethod.Currency,
                // Snapshot del cierre, no el nombre actual: un rename posterior no debe
                // reclasificar un cierre histórico cuando la moneda persistida es null.
                detail.PaymentMethodName);

        return new ClosureDetailResponseDto(
            detail.Id,
            detail.DailyClosureId,
            detail.PaymentMethodId,
            detail.PaymentMethodName,
            detail.ExpectedAmountBsS,
            detail.ActualAmountBsS,
            detail.DifferenceBsS,
            paymentMethodCurrency);
    }

    public static List<ShiftReportDetailDto> MapDetails(
        IReadOnlyList<ClosureDetailResponseDto> details,
        decimal exchangeRate,
        decimal usdTolerance = ClosureTolerancePolicy.DefaultUsdTolerance,
        decimal bsSTolerance = ClosureTolerancePolicy.DefaultBsSTolerance)
    {
        return details.Select(d =>
        {
            // 8.211-T3b2 (S8): con moneda persistida publicada NO se vuelve a inferir por nombre.
            string currency = string.IsNullOrWhiteSpace(d.PaymentMethodCurrency)
                ? PaymentMethodCurrencyResolver.Resolve(d.PaymentMethodName)
                : d.PaymentMethodCurrency;
            bool isUsd = currency == PaymentMethodCurrencyResolver.Usd;
            decimal systemAmt = isUsd
                ? PricingCalculator.ToUSD(d.ExpectedAmountBsS, exchangeRate)
                : d.ExpectedAmountBsS;
            decimal declaredAmt = isUsd
                ? PricingCalculator.ToUSD(d.ActualAmountBsS, exchangeRate)
                : d.ActualAmountBsS;
            decimal diff = declaredAmt - systemAmt;
            decimal tolerance = new ClosureToleranceSettings(usdTolerance, bsSTolerance).ForCurrency(currency);
            string status = Math.Abs(diff) <= tolerance
                ? ClosureStatus.Balanced
                : (diff > 0 ? ClosureStatus.Surplus : ClosureStatus.Shortage);

            return new ShiftReportDetailDto
            {
                PaymentMethodId = d.PaymentMethodId,
                PaymentMethodName = d.PaymentMethodName,
                Currency = currency,
                DeclaredAmount = declaredAmt,
                SystemAmount = systemAmt,
                Difference = diff,
                Status = status
            };
        }).ToList();
    }
}
