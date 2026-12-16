using Core.Common;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class CashDrawerService
{
    private bool IsSqliteProvider => _context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";

    /// <summary>
    /// Lote 21 (S6): the per-currency summary needs the whole session, so it reads only the columns
    /// the summary builder consumes (no Includes, no Sale join) instead of the full ledger graph.
    /// </summary>
    private async Task<IReadOnlyList<CurrencySessionSummaryDto>> GetCurrencySummaryProjectionAsync(
        CashDrawerSession session,
        CancellationToken cancellationToken)
    {
        var summarySession = new CashDrawerSession
        {
            Id = session.Id,
            OpenedAt = session.OpenedAt,
            Status = session.Status,
            OpeningBalanceLocal = session.OpeningBalanceLocal,
            OpeningBalanceUsd = session.OpeningBalanceUsd
        };

        var physicalTransactions = _context.CashTransactions
            .AsNoTracking()
            .Where(t => t.SessionId == session.Id && t.IsPhysicalCash);

        summarySession.Transactions = IsSqliteProvider
            ? await physicalTransactions
                .Select(t => new CashTransaction
                {
                    IsPhysicalCash = true,
                    Type = t.Type,
                    Source = t.Source,
                    AmountLocal = t.AmountLocal,
                    AmountUsd = t.AmountUsd,
                    ExchangeRate = t.ExchangeRate,
                    CurrencyCode = t.CurrencyCode
                })
                .ToListAsync(cancellationToken)
            : await physicalTransactions
                .GroupBy(t => new { t.Type, t.Source, t.CurrencyCode })
                .Select(g => new CashTransaction
                {
                    IsPhysicalCash = true,
                    Type = g.Key.Type,
                    Source = g.Key.Source,
                    CurrencyCode = g.Key.CurrencyCode,
                    AmountLocal = g.Sum(t => t.AmountLocal),
                    AmountUsd = g.Sum(t => t.AmountUsd != 0m
                        ? t.AmountUsd
                        : (t.ExchangeRate > 0m ? t.AmountLocal / t.ExchangeRate : 0m)),
                    ExchangeRate = 0m
                })
                .ToListAsync(cancellationToken);

        return await _balances.GetCurrencySessionSummariesAsync(summarySession, cancellationToken);
    }

    public Task<decimal> GetCurrentBalanceLocalAsync(int sessionId, CancellationToken cancellationToken = default)
        => _balances.GetCurrentBalanceLocalAsync(sessionId, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<PhysicalMethodBalanceDto>> GetPhysicalMethodBalancesAsync(
        int sessionId,
        CancellationToken cancellationToken = default)
        => _balances.GetPhysicalMethodBalancesAsync(sessionId, cancellationToken);

    /// <inheritdoc />
    public Task<decimal> GetPhysicalBalanceAsync(int sessionId, PettyCashCurrency currency, CancellationToken cancellationToken = default)
        => _balances.GetPhysicalBalanceAsync(sessionId, currency, cancellationToken);

    /// <summary>
    /// 8.211-T3c3b1/T3c3c1 (S4/S6): local drawer rows use the primary currency in Single and the
    /// normalized secondary in Dual (VES displays as Bs.S, other ISO as-is). A missing profile
    /// keeps the historical Bs.S local currency.
    /// </summary>
    private async Task<string> ResolveLocalDrawerCurrencyAsync(CancellationToken cancellationToken)
    {
        var profile = await ResolveMonetaryProfileOrNullAsync(cancellationToken);
        return profile is null
            ? PaymentMethodCurrencyResolver.LocalCurrency
            : CashDrawerBalanceService.ResolveLocalCurrency(profile);
    }

    private async Task<IReadOnlyList<CashDrawerSessionMethodBalance>> BuildSessionMethodBalancesAsync(
        Core.DTOs.MonetaryProfileDto? profile,
        string localDrawerCurrency,
        decimal openingBalanceLocal,
        decimal openingBalanceUsd,
        IReadOnlyList<OpenSessionMethodBalanceRequest>? requested,
        CancellationToken cancellationToken)
    {
        var methods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(method => method.IsCash && method.IsActive && !method.IsDeleted)
            .OrderBy(method => method.DisplayOrder)
            .ThenBy(method => method.Id)
            .ToListAsync(cancellationToken);

        var allowedCurrencies = ResolveAllowedPhysicalCurrencies(profile, localDrawerCurrency);
        var snapshots = new List<(PaymentMethod Method, string CurrencyCode)>();
        foreach (var method in methods)
        {
            var currency = CurrencyCodeNormalizer.NormalizeToIso(
                PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name));
            if (currency is null || !allowedCurrencies.Contains(currency))
            {
                continue;
            }

            snapshots.Add((method, currency));
        }

        if (snapshots.Count == 0)
        {
            return Array.Empty<CashDrawerSessionMethodBalance>();
        }

        var requestedById = new Dictionary<int, decimal>();
        if (requested is not null)
        {
            foreach (var item in requested)
            {
                if (item.OpeningAmount < 0m)
                {
                    throw new ArgumentException("El fondo por método físico no puede ser negativo.", nameof(requested));
                }

                if (!requestedById.TryAdd(item.PaymentMethodId, item.OpeningAmount))
                {
                    throw new ArgumentException("El desglose de apertura contiene un método físico duplicado.", nameof(requested));
                }
            }

            foreach (var methodId in requestedById.Keys)
            {
                if (!snapshots.Any(snapshot => snapshot.Method.Id == methodId))
                {
                    throw new ArgumentException($"El método físico {methodId} no está activo o no pertenece al régimen monetario actual.", nameof(requested));
                }
            }
        }

        string localIso = CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;
        int localMethodCount = snapshots.Count(snapshot => snapshot.CurrencyCode == localIso);
        int usdMethodCount = snapshots.Count(snapshot => snapshot.CurrencyCode == "USD");
        var rows = new List<CashDrawerSessionMethodBalance>(snapshots.Count);

        foreach (var (method, currencyCode) in snapshots)
        {
            decimal openingAmount;
            if (requestedById.TryGetValue(method.Id, out var explicitAmount))
            {
                openingAmount = explicitAmount;
            }
            else if (currencyCode == localIso && localMethodCount == 1)
            {
                openingAmount = openingBalanceLocal;
            }
            else if (currencyCode == "USD"
                && !string.Equals(localIso, "USD", StringComparison.Ordinal)
                && usdMethodCount == 1)
            {
                openingAmount = openingBalanceUsd;
            }
            else if (requested is null)
            {
                // Lote 14A (S5): auto-open without an explicit breakdown cannot attribute a
                // per-currency total across 2+ cash methods; every ambiguous bucket starts at 0
                // instead of rejecting the session with a missing/duplicate key error.
                openingAmount = 0m;
            }
            else if (currencyCode == localIso)
            {
                throw new ArgumentException(
                    "Hay más de un método físico para la moneda local. Envíe el desglose de apertura por método (MethodBalances).",
                    nameof(requested));
            }
            else if (currencyCode == "USD")
            {
                throw new ArgumentException(
                    "Hay más de un método físico USD. Envíe el desglose de apertura por método (MethodBalances).",
                    nameof(requested));
            }
            else
            {
                openingAmount = 0m;
            }

            rows.Add(new CashDrawerSessionMethodBalance
            {
                PaymentMethodId = method.Id,
                PaymentMethodName = method.Name,
                CurrencyCode = currencyCode,
                OpeningAmount = openingAmount
            });
        }

        if (requestedById.Count > 0)
        {
            decimal localSum = rows.Where(row => row.CurrencyCode == localIso).Sum(row => row.OpeningAmount);
            if (localMethodCount > 0 && localSum != openingBalanceLocal)
            {
                throw new ArgumentException("El desglose por método no coincide con OpeningBalanceLocal.", nameof(requested));
            }

            if (!string.Equals(localIso, "USD", StringComparison.Ordinal) && usdMethodCount > 0)
            {
                decimal usdSum = rows.Where(row => row.CurrencyCode == "USD").Sum(row => row.OpeningAmount);
                if (usdSum != openingBalanceUsd)
                {
                    throw new ArgumentException("El desglose por método no coincide con OpeningBalanceUsd.", nameof(requested));
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// Model A (S2): per-method opening breakdown for an operator-specified next-shift fund.
    /// An explicit fund goes in full to the primary physical method of its currency
    /// (DisplayOrder, then Id, same ordering as session snapshots) and zeroes the sibling
    /// methods of that currency. A null side falls back to the carried per-method amounts when
    /// supplied (Daily Closure rollover), or to zero when no carry-over map exists (manual close).
    /// </summary>
    private async Task<(IReadOnlyList<OpenSessionMethodBalanceRequest>? Requested, decimal TotalLocal, decimal TotalUsd)>
        BuildExplicitNextOpeningBalancesAsync(
            decimal? nextOpeningFundLocal,
            decimal? nextOpeningFundUsd,
            IReadOnlyDictionary<int, decimal>? carriedAmountsByMethodId,
            IReadOnlyDictionary<int, string>? carriedCurrencyByMethodId,
            CancellationToken cancellationToken)
    {
        string localDrawerCurrency = await ResolveLocalDrawerCurrencyAsync(cancellationToken);
        string localIso = CurrencyCodeNormalizer.NormalizeToIso(localDrawerCurrency) ?? localDrawerCurrency;
        bool localIsUsd = string.Equals(localIso, PaymentMethodCurrencyResolver.Usd, StringComparison.Ordinal);
        var profile = await ResolveMonetaryProfileOrNullAsync(cancellationToken);
        var allowedCurrencies = ResolveAllowedPhysicalCurrencies(profile, localDrawerCurrency);

        var activeCashMethods = await _context.PaymentMethods
            .AsNoTracking()
            .Where(method => method.IsCash && method.IsActive && !method.IsDeleted)
            .OrderBy(method => method.DisplayOrder)
            .ThenBy(method => method.Id)
            .ToListAsync(cancellationToken);

        var candidates = new List<(PaymentMethod Method, string CurrencyCode)>();
        foreach (var method in activeCashMethods)
        {
            string? currency = CurrencyCodeNormalizer.NormalizeToIso(
                PaymentMethodCurrencyResolver.ResolveStoredOrName(method.Currency, method.Name));
            if (currency is null || !allowedCurrencies.Contains(currency))
            {
                continue;
            }

            candidates.Add((method, currency));
        }

        decimal CarriedAmount(int methodId)
            => carriedAmountsByMethodId is not null
                && carriedAmountsByMethodId.TryGetValue(methodId, out decimal carried)
                    ? carried
                    : 0m;

        decimal CarriedTotal(string currencyCode)
        {
            if (carriedAmountsByMethodId is null || carriedCurrencyByMethodId is null)
            {
                return 0m;
            }

            return carriedAmountsByMethodId
                .Where(entry => carriedCurrencyByMethodId.TryGetValue(entry.Key, out string? currency)
                    && string.Equals(currency, currencyCode, StringComparison.Ordinal))
                .Sum(entry => entry.Value);
        }

        if (candidates.Count == 0)
        {
            decimal fallbackLocal = nextOpeningFundLocal ?? CarriedTotal(localIso);
            decimal fallbackUsd = nextOpeningFundUsd
                ?? (localIsUsd ? 0m : CarriedTotal(PaymentMethodCurrencyResolver.Usd));
            return (null, fallbackLocal, fallbackUsd);
        }

        var primaryLocal = candidates.FirstOrDefault(candidate => candidate.CurrencyCode == localIso);
        var primaryUsd = candidates.FirstOrDefault(candidate =>
            candidate.CurrencyCode == PaymentMethodCurrencyResolver.Usd
            && candidate.Method.Id != primaryLocal.Method?.Id);

        decimal ResolveOpeningAmount((PaymentMethod Method, string CurrencyCode) candidate)
        {
            if (localIsUsd && candidate.CurrencyCode == PaymentMethodCurrencyResolver.Usd)
            {
                if (primaryLocal.Method is not null && candidate.Method.Id == primaryLocal.Method.Id)
                {
                    return nextOpeningFundLocal ?? CarriedAmount(candidate.Method.Id);
                }

                if (primaryUsd.Method is not null && candidate.Method.Id == primaryUsd.Method.Id)
                {
                    return nextOpeningFundUsd ?? CarriedAmount(candidate.Method.Id);
                }

                return CarriedAmount(candidate.Method.Id);
            }

            if (candidate.CurrencyCode == localIso)
            {
                if (nextOpeningFundLocal.HasValue)
                {
                    return candidate.Method.Id == primaryLocal.Method?.Id ? nextOpeningFundLocal.Value : 0m;
                }

                return CarriedAmount(candidate.Method.Id);
            }

            if (candidate.CurrencyCode == PaymentMethodCurrencyResolver.Usd)
            {
                if (nextOpeningFundUsd.HasValue)
                {
                    return candidate.Method.Id == primaryUsd.Method?.Id ? nextOpeningFundUsd.Value : 0m;
                }

                return CarriedAmount(candidate.Method.Id);
            }

            return CarriedAmount(candidate.Method.Id);
        }

        var requested = candidates
            .Select(candidate => new OpenSessionMethodBalanceRequest
            {
                PaymentMethodId = candidate.Method.Id,
                OpeningAmount = ResolveOpeningAmount(candidate)
            })
            .ToList();

        bool hasLocalCandidate = candidates.Any(candidate => candidate.CurrencyCode == localIso);
        bool hasUsdCandidate = !localIsUsd
            && candidates.Any(candidate => candidate.CurrencyCode == PaymentMethodCurrencyResolver.Usd);
        decimal totalLocal = hasLocalCandidate
            ? requested
                .Where((_, index) => candidates[index].CurrencyCode == localIso)
                .Sum(request => request.OpeningAmount)
            : nextOpeningFundLocal ?? CarriedTotal(localIso);
        decimal totalUsd = hasUsdCandidate
            ? requested
                .Where((_, index) => candidates[index].CurrencyCode == PaymentMethodCurrencyResolver.Usd)
                .Sum(request => request.OpeningAmount)
            : nextOpeningFundUsd ?? (localIsUsd ? 0m : CarriedTotal(PaymentMethodCurrencyResolver.Usd));

        return (requested, totalLocal, totalUsd);
    }

    private static HashSet<string> ResolveAllowedPhysicalCurrencies(
        Core.DTOs.MonetaryProfileDto? profile,
        string localDrawerCurrency)
        => CashDrawerBalanceService.ResolveAllowedCurrencies(profile, localDrawerCurrency);
}
