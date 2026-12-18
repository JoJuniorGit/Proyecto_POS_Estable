using Core.Helpers;
using Sales.Module.Entities;
using Sales.Module.Interfaces;

namespace Sales.Module.Services;

public partial class DailyClosureService
{
    private static ShiftReportDetailResult BuildReportDetail(
        int paymentMethodId,
        string methodName,
        string currency,
        decimal declaredNative,
        decimal expectedBsS,
        decimal rate,
        ClosureToleranceSettings tolerances,
        decimal? expectedUsd = null)
    {
        decimal systemAmount = currency == PaymentMethodCurrencyResolver.Usd
            ? (expectedUsd ?? PricingCalculator.ToUSD(expectedBsS, rate))
            : expectedBsS;
        decimal difference = declaredNative - systemAmount;
        decimal tolerance = tolerances.ForCurrency(currency);
        string status = Math.Abs(difference) <= tolerance
            ? ClosureStatus.Balanced
            : (difference > 0 ? ClosureStatus.Surplus : ClosureStatus.Shortage);

        return new ShiftReportDetailResult(
            paymentMethodId,
            methodName,
            currency,
            declaredNative,
            systemAmount,
            difference,
            status);
    }

    private static void ValidateDeclaredMethods(
        IReadOnlyList<DeclaredPaymentAmount> declarations,
        Dictionary<int, ExpectedTotalDto> expectedById)
    {
        var duplicatedMethodIds = declarations
            .GroupBy(d => d.PaymentMethodId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        if (duplicatedMethodIds.Count > 0)
        {
            throw new ArgumentException(
                $"El desglose contiene métodos de pago duplicados: {string.Join(", ", duplicatedMethodIds)}.",
                nameof(declarations));
        }

        var unknownMethodIds = declarations
            .Where(d => !expectedById.ContainsKey(d.PaymentMethodId))
            .Select(d => d.PaymentMethodId)
            .Distinct()
            .ToList();

        if (unknownMethodIds.Count > 0)
        {
            throw new ArgumentException(
                $"El desglose contiene métodos de pago no reconocidos: {string.Join(", ", unknownMethodIds)}.",
                nameof(declarations));
        }
    }

    private static void BuildDeclaredDetails(
        IReadOnlyList<DeclaredPaymentAmount> declarations,
        Dictionary<int, ExpectedTotalDto> expectedById,
        decimal exchangeRate,
        ClosureToleranceSettings tolerances,
        List<ClosureDetail> details,
        List<ShiftReportDetailResult> reportDetails)
    {
        foreach (var declared in declarations)
        {
            var expected = expectedById[declared.PaymentMethodId];
            // 8.211-T3b2 (S8): la moneda persistida del método es la autoridad; el nombre solo se
            // usa cuando no hay moneda (fila legacy). La misma moneda gobierna la conversión y el
            // renglón del reporte para que nunca se clasifiquen distinto.
            string currency = string.IsNullOrWhiteSpace(expected.PaymentMethodCurrency)
                ? PaymentMethodCurrencyResolver.Resolve(expected.PaymentMethodName)
                : expected.PaymentMethodCurrency;

            bool isUsdMethod = currency == PaymentMethodCurrencyResolver.Usd;
            // Both sides of the USD row use the same closing rate so an exact native count
            // reconciles to zero even when BCV moved during the shift.
            decimal actualAmountBsS = isUsdMethod
                ? PricingCalculator.ToBsS(declared.Amount, exchangeRate)
                : declared.Amount;
            decimal expectedAmountBsS = isUsdMethod && expected.ExpectedAmountUsd.HasValue
                ? PricingCalculator.ToBsS(expected.ExpectedAmountUsd.Value, exchangeRate)
                : expected.ExpectedAmountBsS;

            details.Add(new ClosureDetail
            {
                PaymentMethodId = declared.PaymentMethodId,
                PaymentMethodName = expected.PaymentMethodName,
                ExpectedAmountBsS = expectedAmountBsS,
                ActualAmountBsS = actualAmountBsS,
                DifferenceBsS = actualAmountBsS - expectedAmountBsS
            });

            reportDetails.Add(BuildReportDetail(
                declared.PaymentMethodId,
                expected.PaymentMethodName,
                currency,
                declared.Amount,
                expectedAmountBsS,
                exchangeRate,
                tolerances,
                expected.ExpectedAmountUsd));
        }
    }

    private static void MergeMissingMethodsWithReport(
        List<ClosureDetail> details,
        List<ShiftReportDetailResult> reportDetails,
        List<ExpectedTotalDto> expectedTotals,
        HashSet<int> existingMethodIds,
        Dictionary<int, PaymentMethod> methodEntities,
        decimal exchangeRate,
        ClosureToleranceSettings tolerances,
        string localCurrency)
    {
        foreach (var exp in expectedTotals)
        {
            if (!existingMethodIds.Contains(exp.PaymentMethodId))
            {
                methodEntities.TryGetValue(exp.PaymentMethodId, out var methodEntity);
                bool isCash = methodEntity?.IsCash ?? false;

                // 8.211-T3b2 (S8): autoridad en cascada para métodos sin declaración explícita:
                // moneda persistida del método cargado -> moneda del esperado -> nombre (legacy).
                string currency = methodEntity is not null
                    ? PaymentMethodCurrencyResolver.ResolveStoredOrName(methodEntity.Currency, methodEntity.Name)
                    : (string.IsNullOrWhiteSpace(exp.PaymentMethodCurrency)
                        ? PaymentMethodCurrencyResolver.Resolve(exp.PaymentMethodName)
                        : exp.PaymentMethodCurrency);
                bool isUsdMethod = currency == PaymentMethodCurrencyResolver.Usd;

                decimal expectedAmountBsS = isUsdMethod && exp.ExpectedAmountUsd.HasValue
                    ? PricingCalculator.ToBsS(exp.ExpectedAmountUsd.Value, exchangeRate)
                    : exp.ExpectedAmountBsS;
                bool hasExpectedBalance = isUsdMethod && exp.ExpectedAmountUsd.HasValue
                    ? exp.ExpectedAmountUsd.Value > 0m
                    : exp.ExpectedAmountBsS > 0m;

                // SEC-12: un método electrónico ACTIVO con movimientos no se auto-aprueba. El
                // cajero debe declarar su arqueo; de lo contrario el cierre mostraría una
                // diferencia cero sobre un monto que nunca fue contado. Un método desactivado
                // no puede declararse desde la UI: se incluye con contado 0 para exponer la
                // diferencia real sin bloquear el cierre.
                bool requiresExplicitCount = methodEntity is { IsActive: true }
                    && !isCash
                    && hasExpectedBalance;
                if (requiresExplicitCount)
                {
                    throw new ArgumentException(
                        $"Debe declarar el monto del método electrónico '{exp.PaymentMethodName}' antes de cerrar.",
                        nameof(expectedTotals));
                }

                decimal actualAmount = 0m;

                details.Add(new ClosureDetail
                {
                    PaymentMethodId = exp.PaymentMethodId,
                    PaymentMethodName = exp.PaymentMethodName,
                    ExpectedAmountBsS = expectedAmountBsS,
                    ActualAmountBsS = actualAmount,
                    DifferenceBsS = actualAmount - expectedAmountBsS
                });

                decimal declaredNative = isUsdMethod
                    ? PricingCalculator.ToUSD(actualAmount, exchangeRate)
                    : actualAmount;

                reportDetails.Add(BuildReportDetail(
                    exp.PaymentMethodId,
                    exp.PaymentMethodName,
                    currency,
                    declaredNative,
                    expectedAmountBsS,
                    exchangeRate,
                    tolerances,
                    exp.ExpectedAmountUsd));
            }
        }
    }

    private static void RecalculateTotals(DailyClosure closure)
    {
        foreach (var detail in closure.Details)
        {
            if (detail.ActualAmountBsS < 0)
            {
                throw new ArgumentException(
                    $"El monto declarado para '{detail.PaymentMethodName}' no puede ser negativo.",
                    nameof(closure));
            }
            detail.DifferenceBsS = detail.ActualAmountBsS - detail.ExpectedAmountBsS;
        }

        closure.TotalExpectedBsS = closure.Details.Sum(d => d.ExpectedAmountBsS);
        closure.TotalActualBsS = closure.Details.Sum(d => d.ActualAmountBsS);
        closure.TotalDifferenceBsS = closure.TotalActualBsS - closure.TotalExpectedBsS;
    }
}
