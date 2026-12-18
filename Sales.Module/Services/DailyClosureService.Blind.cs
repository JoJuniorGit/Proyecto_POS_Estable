using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public partial class DailyClosureService
{
    /// <inheritdoc />
    public async Task<List<ShiftPaymentMethodDto>> GetBlindPaymentMethodsAsync(
        DateTime dateUtc,
        CancellationToken cancellationToken = default)
    {
        var monetaryProfile = await GetMonetaryProfileAsync(cancellationToken);
        string localCurrency = MonetaryRateResolver.ResolveLocalCurrency(monetaryProfile);
        var (startUtc, endUtc, _, _) = await ResolveClosureWindowAsync(dateUtc, cancellationToken);
        var expectedTotals = await GetExpectedTotalsForWindowAsync(startUtc, endUtc, localCurrency, cancellationToken);
        var resolvedRate = await MonetaryRateResolver.ResolveTodayRateForProfileAsync(
            monetaryProfile,
            _currencyRateService,
            _rateProvider.GetEffectiveTodayRateAsync,
            "la metadata de métodos del cierre de caja",
            cancellationToken);
        var tolerances = await ClosureTolerancePolicy.ResolveAsync(_systemSettingsService, cancellationToken);

        return expectedTotals
            .Where(total => total.HasActivity)
            .Select(total => new ShiftPaymentMethodDto
            {
                Id = total.PaymentMethodId,
                Name = total.PaymentMethodName,
                Currency = ResolveExpectedCurrency(total),
                IsCash = total.IsCash,
                HasActivity = total.HasActivity,
                ExchangeRate = resolvedRate.SnapshotRate,
                UsdTolerance = tolerances.UsdTolerance,
                BsSTolerance = tolerances.BsSTolerance
            })
            .ToList();
    }

    /// <summary>
    /// S6: blind cashier expected physical existence = shift movement expected + active-session
    /// opening float per physical method (native currency). Admin/Manager never pass through this
    /// transformation so legacy expected totals and Pilot E2E stay unchanged.
    /// </summary>
    private async Task<List<ExpectedTotalDto>> ApplyBlindOpeningFloatAsync(
        List<ExpectedTotalDto> baseTotals,
        int? sessionId,
        string localCurrency,
        decimal exchangeRate,
        CancellationToken cancellationToken)
    {
        var adjusted = baseTotals
            .Select(total => new ExpectedTotalDto
            {
                PaymentMethodId = total.PaymentMethodId,
                PaymentMethodName = total.PaymentMethodName,
                ExpectedAmountBsS = total.ExpectedAmountBsS,
                ExpectedAmountUsd = total.ExpectedAmountUsd,
                PaymentMethodCurrency = total.PaymentMethodCurrency,
                IsCash = total.IsCash,
                HasActivity = total.HasActivity
            })
            .ToList();

        if (!sessionId.HasValue)
        {
            return adjusted;
        }

        var openingByMethodId = new Dictionary<int, decimal>();
        var balanceRows = await _context.CashDrawerSessionMethodBalances
            .AsNoTracking()
            .Where(row => row.CashDrawerSessionId == sessionId.Value)
            .Select(row => new { row.PaymentMethodId, row.OpeningAmount })
            .ToListAsync(cancellationToken);

        if (balanceRows.Count > 0)
        {
            foreach (var row in balanceRows)
            {
                if (row.OpeningAmount > 0m)
                {
                    openingByMethodId[row.PaymentMethodId] =
                        openingByMethodId.GetValueOrDefault(row.PaymentMethodId) + row.OpeningAmount;
                }
            }
        }
        else
        {
            // Legacy sessions opened before per-method balance rows existed: fall back to the
            // session opening headers, assigning each currency bucket to its primary physical method.
            var session = await _context.CashDrawerSessions
                .AsNoTracking()
                .Where(candidate => candidate.Id == sessionId.Value)
                .Select(candidate => new { candidate.OpeningBalanceLocal, candidate.OpeningBalanceUsd })
                .FirstOrDefaultAsync(cancellationToken);

            if (session is not null)
            {
                var physicalMethods = adjusted.Where(total => total.IsCash).ToList();
                if (ClosureTolerancePolicy.IsUsdCurrency(localCurrency))
                {
                    var usdMethod = physicalMethods
                        .FirstOrDefault(total => ClosureTolerancePolicy.IsUsdCurrency(ResolveExpectedCurrency(total)));
                    if (usdMethod is not null && session.OpeningBalanceLocal > 0m)
                    {
                        openingByMethodId[usdMethod.PaymentMethodId] = session.OpeningBalanceLocal;
                    }
                }
                else
                {
                    var localMethod = physicalMethods
                        .FirstOrDefault(total =>
                            !ClosureTolerancePolicy.IsUsdCurrency(ResolveExpectedCurrency(total))
                            && string.Equals(
                                ResolveExpectedCurrency(total),
                                localCurrency,
                                StringComparison.OrdinalIgnoreCase))
                        ?? physicalMethods.FirstOrDefault(total =>
                            !ClosureTolerancePolicy.IsUsdCurrency(ResolveExpectedCurrency(total)));
                    if (localMethod is not null && session.OpeningBalanceLocal > 0m)
                    {
                        openingByMethodId[localMethod.PaymentMethodId] = session.OpeningBalanceLocal;
                    }

                    var usdMethod = physicalMethods
                        .FirstOrDefault(total => ClosureTolerancePolicy.IsUsdCurrency(ResolveExpectedCurrency(total)));
                    if (usdMethod is not null && session.OpeningBalanceUsd > 0m)
                    {
                        openingByMethodId[usdMethod.PaymentMethodId] = session.OpeningBalanceUsd;
                    }
                }
            }
        }

        foreach (var total in adjusted.Where(total => total.IsCash))
        {
            if (!openingByMethodId.TryGetValue(total.PaymentMethodId, out decimal opening) || opening <= 0m)
            {
                continue;
            }

            if (ClosureTolerancePolicy.IsUsdCurrency(ResolveExpectedCurrency(total)))
            {
                decimal baseUsd = total.ExpectedAmountUsd
                    ?? PricingCalculator.ToUSD(total.ExpectedAmountBsS, exchangeRate, 4);
                total.ExpectedAmountUsd = baseUsd + opening;
                total.ExpectedAmountBsS = PricingCalculator.ToBsS(total.ExpectedAmountUsd.Value, exchangeRate);
            }
            else
            {
                total.ExpectedAmountBsS += opening;
            }

            total.HasActivity = true;
        }

        return adjusted;
    }

    /// <summary>
    /// Blind cashier detail builder: physical declarations are evaluated against physical expected
    /// existences; electronic declarations from the client are ignored and every electronic method
    /// is auto-reconciled at its gross incoming total (difference 0). Missing physical methods are
    /// included with declared 0 so they still produce a variance decision.
    /// </summary>
    private static void BuildBlindClosureDetails(
        IReadOnlyList<DeclaredPaymentAmount> declarations,
        List<ExpectedTotalDto> expectedTotals,
        Dictionary<int, ExpectedTotalDto> expectedById,
        decimal exchangeRate,
        ClosureToleranceSettings tolerances,
        List<ClosureDetail> details,
        List<ShiftReportDetailResult> reportDetails)
    {
        var unknownMethodIds = declarations
            .Where(declared => !expectedById.ContainsKey(declared.PaymentMethodId))
            .Select(declared => declared.PaymentMethodId)
            .Distinct()
            .ToList();
        if (unknownMethodIds.Count > 0)
        {
            throw new ArgumentException(
                $"El desglose contiene métodos de pago no reconocidos: {string.Join(", ", unknownMethodIds)}.",
                nameof(declarations));
        }

        var physicalDeclarations = declarations
            .Where(declared => expectedById[declared.PaymentMethodId].IsCash)
            .ToList();
        var duplicatedMethodIds = physicalDeclarations
            .GroupBy(declared => declared.PaymentMethodId)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        if (duplicatedMethodIds.Count > 0)
        {
            throw new ArgumentException(
                $"El desglose contiene métodos de pago duplicados: {string.Join(", ", duplicatedMethodIds)}.",
                nameof(declarations));
        }

        var existingMethodIds = new HashSet<int>();
        foreach (var declared in physicalDeclarations)
        {
            var expected = expectedById[declared.PaymentMethodId];
            if (declared.Amount < 0m)
            {
                throw new ArgumentException(
                    $"El monto declarado para '{expected.PaymentMethodName}' no puede ser negativo.",
                    nameof(declarations));
            }

            string currency = ResolveExpectedCurrency(expected);
            bool isUsdMethod = currency == PaymentMethodCurrencyResolver.Usd;
            // Single closing-rate valuation for the USD row; native USD governs variance status.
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
            existingMethodIds.Add(declared.PaymentMethodId);
        }

        foreach (var expected in expectedTotals)
        {
            if (existingMethodIds.Contains(expected.PaymentMethodId))
            {
                continue;
            }

            string currency = ResolveExpectedCurrency(expected);
            bool isUsdMethod = currency == PaymentMethodCurrencyResolver.Usd;
            decimal expectedAmountBsS = isUsdMethod && expected.ExpectedAmountUsd.HasValue
                ? PricingCalculator.ToBsS(expected.ExpectedAmountUsd.Value, exchangeRate)
                : expected.ExpectedAmountBsS;

            if (!expected.IsCash)
            {
                decimal systemNative = isUsdMethod
                    ? Math.Max(0m, expected.ExpectedAmountUsd ?? PricingCalculator.ToUSD(expectedAmountBsS, exchangeRate))
                    : Math.Max(0m, expectedAmountBsS);
                details.Add(new ClosureDetail
                {
                    PaymentMethodId = expected.PaymentMethodId,
                    PaymentMethodName = expected.PaymentMethodName,
                    ExpectedAmountBsS = expectedAmountBsS,
                    ActualAmountBsS = expectedAmountBsS,
                    DifferenceBsS = 0m
                });
                reportDetails.Add(BuildReportDetail(
                    expected.PaymentMethodId,
                    expected.PaymentMethodName,
                    currency,
                    systemNative,
                    expectedAmountBsS,
                    exchangeRate,
                    tolerances,
                    expected.ExpectedAmountUsd));
                continue;
            }

            details.Add(new ClosureDetail
            {
                PaymentMethodId = expected.PaymentMethodId,
                PaymentMethodName = expected.PaymentMethodName,
                ExpectedAmountBsS = expectedAmountBsS,
                ActualAmountBsS = 0m,
                DifferenceBsS = -expectedAmountBsS
            });
            reportDetails.Add(BuildReportDetail(
                expected.PaymentMethodId,
                expected.PaymentMethodName,
                currency,
                0m,
                expectedAmountBsS,
                exchangeRate,
                tolerances,
                expected.ExpectedAmountUsd));
        }
    }

    private static string ResolveExpectedCurrency(ExpectedTotalDto expected)
        => PaymentMethodCurrencyResolver.Normalize(expected.PaymentMethodCurrency)
            ?? (string.IsNullOrWhiteSpace(expected.PaymentMethodName)
                ? PaymentMethodCurrencyResolver.LocalCurrency
                : PaymentMethodCurrencyResolver.Resolve(expected.PaymentMethodName));
}
