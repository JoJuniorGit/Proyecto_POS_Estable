using Core.Common;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class CashDrawerService
{
    public Task RolloverSessionAfterClosureAsync(decimal currentExchangeRate, CancellationToken cancellationToken = default)
        => RolloverSessionAfterClosureAsync(
            currentExchangeRate,
            declaredNativeAmountsByMethodId: null,
            cancellationToken: cancellationToken);

    public Task RolloverSessionAfterClosureAsync(
        decimal currentExchangeRate,
        IReadOnlyDictionary<int, decimal>? declaredNativeAmountsByMethodId,
        CancellationToken cancellationToken = default)
        => RolloverSessionAfterClosureCoreAsync(
            currentExchangeRate,
            declaredNativeAmountsByMethodId,
            nextOpeningFundLocal: null,
            nextOpeningFundUsd: null,
            cancellationToken);

    /// <inheritdoc />
    public Task RolloverSessionAfterClosureAsync(
        decimal currentExchangeRate,
        IReadOnlyDictionary<int, decimal>? declaredNativeAmountsByMethodId,
        decimal? nextOpeningFundLocal,
        decimal? nextOpeningFundUsd,
        CancellationToken cancellationToken = default)
        => RolloverSessionAfterClosureCoreAsync(
            currentExchangeRate,
            declaredNativeAmountsByMethodId,
            nextOpeningFundLocal,
            nextOpeningFundUsd,
            cancellationToken);

    private async Task RolloverSessionAfterClosureCoreAsync(
        decimal currentExchangeRate,
        IReadOnlyDictionary<int, decimal>? declaredNativeAmountsByMethodId,
        decimal? nextOpeningFundLocal,
        decimal? nextOpeningFundUsd,
        CancellationToken cancellationToken)
    {
        // Model A (S2): the operator-specified next-shift fund, when provided, must be >= 0.
        if (nextOpeningFundLocal is < 0m)
        {
            throw new ArgumentException("El fondo de apertura del turno siguiente no puede ser negativo.", nameof(nextOpeningFundLocal));
        }

        if (nextOpeningFundUsd is < 0m)
        {
            throw new ArgumentException("El fondo de apertura en USD del turno siguiente no puede ser negativo.", nameof(nextOpeningFundUsd));
        }

        var activeSession = await LoadActiveSessionEntityAsync(cancellationToken);
        if (activeSession == null) return;

        var carryOverMethodBalances = await _balances.GetMethodBalancesAsync(activeSession.Id, cancellationToken);

        decimal carryOverBalance = await GetCurrentBalanceLocalAsync(activeSession.Id, cancellationToken);
        decimal carryOverBalanceUsd = await GetPhysicalBalanceAsync(activeSession.Id, PettyCashCurrency.Usd, cancellationToken);

        string localDrawerCurrency = await ResolveLocalDrawerCurrencyAsync(cancellationToken);
        string localIso = CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;
        var profile = await ResolveMonetaryProfileOrNullAsync(cancellationToken);
        var allowedCurrencies = ResolveAllowedPhysicalCurrencies(profile, localDrawerCurrency);

        // Lote 20: el cierre recién persistido manda el arqueo real por método. Sin cierre
        // (rollover directo o legacy), se conserva el arrastre teórico histórico.
        var closure = await LoadLatestClosureForSessionAsync(activeSession.Id, cancellationToken);
        var declaredAmounts = closure is null
            ? new Dictionary<int, DeclaredSessionAmount>()
            : await ResolveDeclaredSessionAmountsAsync(
                closure,
                allowedCurrencies,
                declaredNativeAmountsByMethodId,
                cancellationToken);

        var openingAmountByMethodId = carryOverMethodBalances
            .ToDictionary(entry => entry.Row.PaymentMethodId, entry => entry.Balance);
        var currencyByMethodId = carryOverMethodBalances
            .ToDictionary(entry => entry.Row.PaymentMethodId, entry => entry.Row.CurrencyCode);

        decimal closingBalanceLocal = carryOverBalance;
        decimal closingBalanceUsd = carryOverBalanceUsd;

        if (declaredAmounts.Count > 0)
        {
            foreach (var (methodId, declared) in declaredAmounts)
            {
                if (openingAmountByMethodId.TryGetValue(methodId, out decimal theoretical))
                {
                    decimal difference = declared.Amount - theoretical;
                    if (difference != 0m)
                    {
                        // El faltante/sobrante se asienta en la sesión que cierra; la caja
                        // siguiente abre solo con lo contado y nunca hereda el descuadre.
                        await PostRolloverSettlementAsync(
                            activeSession.Id,
                            methodId,
                            declared,
                            theoretical,
                            difference,
                            currentExchangeRate,
                            closure!.Id,
                            cancellationToken);
                    }
                }

                openingAmountByMethodId[methodId] = declared.Amount;
                currencyByMethodId[methodId] = declared.CurrencyCode;
            }

            closingBalanceLocal = openingAmountByMethodId
                .Where(entry => string.Equals(currencyByMethodId[entry.Key], localIso, StringComparison.Ordinal))
                .Sum(entry => entry.Value);
            closingBalanceUsd = openingAmountByMethodId
                .Where(entry => string.Equals(currencyByMethodId[entry.Key], PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal))
                .Sum(entry => entry.Value);
        }

        await CloseSessionCoreAsync(
            closingBalanceLocal,
            currentExchangeRate,
            actualClosingBalanceUsd: closingBalanceUsd,
            requireDailyClosure: false,
            expectedSessionId: null,
            idempotency: null,
            nextOpeningFundLocal: null,
            nextOpeningFundUsd: null,
            cancellationToken: cancellationToken);

        // Model A (S2): an explicit fund overrides the declared carry-over opening entirely;
        // the just-closed session keeps its counted balances above, and the next session
        // opens clean with the specified funds (primary physical method per currency).
        if (nextOpeningFundLocal.HasValue || nextOpeningFundUsd.HasValue)
        {
            // Model A correction: a null side keeps the legacy declared-amount carry-over for
            // that currency (per method); only an explicit value replaces it (0 opens at zero).
            var explicitOpening = await BuildExplicitNextOpeningBalancesAsync(
                nextOpeningFundLocal,
                nextOpeningFundUsd,
                openingAmountByMethodId,
                currencyByMethodId,
                cancellationToken);
            await OpenSessionAsync(
                explicitOpening.TotalLocal,
                currentExchangeRate,
                cancellationToken,
                explicitOpening.TotalUsd,
                explicitOpening.Requested);
            return;
        }

        var requestedOpeningBalances = openingAmountByMethodId
            .Select(entry => new OpenSessionMethodBalanceRequest
            {
                PaymentMethodId = entry.Key,
                OpeningAmount = entry.Value
            })
            .ToList();

        // Lote 14A (S5): the new session must open a row for every active cash method of the
        // current regime. Methods that did not exist in the just-closed session start at zero,
        // so the breakdown stays complete when 2+ cash methods share a currency.
        if (carryOverMethodBalances.Count > 0)
        {
            var requestedMethodIds = requestedOpeningBalances
                .Select(request => request.PaymentMethodId)
                .ToHashSet();

            var activeCashMethods = await _context.PaymentMethods
                .AsNoTracking()
                .Where(method => method.IsCash && method.IsActive && !method.IsDeleted)
                .OrderBy(method => method.DisplayOrder)
                .ThenBy(method => method.Id)
                .ToListAsync(cancellationToken);

            foreach (var method in activeCashMethods)
            {
                var currency = CurrencyCodeNormalizer.NormalizeToIso(
                    PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name));
                if (currency is null || !allowedCurrencies.Contains(currency) || !requestedMethodIds.Add(method.Id))
                {
                    continue;
                }

                requestedOpeningBalances.Add(new OpenSessionMethodBalanceRequest
                {
                    PaymentMethodId = method.Id,
                    OpeningAmount = 0m
                });
            }
        }

        await OpenSessionAsync(
            closingBalanceLocal,
            currentExchangeRate,
            cancellationToken,
            closingBalanceUsd,
            requestedOpeningBalances.Count > 0 ? requestedOpeningBalances : null);
    }

    private sealed record DeclaredSessionAmount(decimal Amount, string CurrencyCode);

    private async Task<DailyClosure?> LoadLatestClosureForSessionAsync(int sessionId, CancellationToken cancellationToken)
    {
        return await _context.DailyClosures
            .AsNoTracking()
            .Include(closure => closure.Details)
            .Where(closure => closure.SessionId == sessionId)
            .OrderByDescending(closure => closure.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Lote 20: traduce el arqueo declarado del cierre al monto nativo de cada método físico.
    /// Cuando el llamador entrega el mapa nativo (moneda propia del método) se usa tal cual; el
    /// fallback divide por la tasa anclada del cierre solo para llamadores legacy sin mapa.
    /// </summary>
    private async Task<Dictionary<int, DeclaredSessionAmount>> ResolveDeclaredSessionAmountsAsync(
        DailyClosure closure,
        HashSet<string> allowedCurrencies,
        IReadOnlyDictionary<int, decimal>? declaredNativeAmountsByMethodId,
        CancellationToken cancellationToken)
    {
        var declared = new Dictionary<int, DeclaredSessionAmount>();
        if (closure.Details.Count == 0 || closure.ExchangeRate <= 0m)
        {
            return declared;
        }

        var methodIds = closure.Details
            .Select(detail => detail.PaymentMethodId)
            .Distinct()
            .ToList();

        var cashMethods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(method => method.IsCash && method.IsActive && !method.IsDeleted && methodIds.Contains(method.Id))
            .ToListAsync(cancellationToken);

        var detailByMethodId = closure.Details
            .GroupBy(detail => detail.PaymentMethodId)
            .ToDictionary(group => group.Key, group => group.First());

        foreach (var method in cashMethods)
        {
            string? currency = CurrencyCodeNormalizer.NormalizeToIso(
                PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name));
            if (currency is null || !allowedCurrencies.Contains(currency))
            {
                continue;
            }

            decimal amount = declaredNativeAmountsByMethodId is null
                ? ResolveLegacyDeclaredAmount(closure, detailByMethodId[method.Id], currency)
                : declaredNativeAmountsByMethodId.GetValueOrDefault(method.Id);

            declared[method.Id] = new DeclaredSessionAmount(Math.Max(0m, amount), currency);
        }

        return declared;
    }

    private static decimal ResolveLegacyDeclaredAmount(
        DailyClosure closure,
        ClosureDetail detail,
        string currency)
        => string.Equals(currency, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal)
            ? PricingCalculator.ToUSD(detail.ActualAmountBsS, closure.ExchangeRate, 4)
            : detail.ActualAmountBsS;

    private async Task PostRolloverSettlementAsync(
        int sessionId,
        int paymentMethodId,
        DeclaredSessionAmount declared,
        decimal theoretical,
        decimal difference,
        decimal currentExchangeRate,
        int closureId,
        CancellationToken cancellationToken)
    {
        bool isUsdBucket = string.Equals(declared.CurrencyCode, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);
        decimal amount = Math.Abs(difference);
        decimal amountLocal = isUsdBucket
            ? PricingCalculator.RoundToDigital(amount * currentExchangeRate)
            : amount;
        // Un descuadre que no alcanza un centavo local no se puede asentar como movimiento.
        if (amountLocal <= 0m)
        {
            return;
        }

        decimal amountUsd = isUsdBucket
            ? amount
            : PricingCalculator.ToUSD(amount, currentExchangeRate, 4);

        string kind = difference > 0m ? "sobrante" : "faltante";
        await AddTransactionCoreAsync(
            sessionId: sessionId,
            type: difference > 0m ? CashTransactionType.Income : CashTransactionType.Expense,
            source: CashTransactionSource.ManualAdjustment,
            amountLocal: amountLocal,
            amountUsd: amountUsd,
            exchangeRate: currentExchangeRate,
            description: $"Ajuste por arqueo (cierre #{closureId}, {kind}): sistema {MoneyFormat.N2(theoretical)} -> contado {MoneyFormat.N2(declared.Amount)} {declared.CurrencyCode}",
            referenceId: null,
            isPhysicalCash: true,
            paymentMethodId: paymentMethodId,
            referenceNumber: null,
            validateMethodReference: false,
            cancellationToken: cancellationToken,
            idempotency: null,
            resolvedCurrencyCode: declared.CurrencyCode);
    }
}
