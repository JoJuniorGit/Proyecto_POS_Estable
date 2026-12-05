using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Core.Helpers;
using HtmlAgilityPack;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Backend.API.Services;

/// <summary>
/// Lote 12 (S5): cotización oficial con fecha efectiva real. La fecha viaja junto a la tasa para
/// que el job pueda persistirla bajo su día efectivo y nunca pisar la fila de "hoy" con una tasa
/// publicada para una fecha futura (fines de semana / publicación vespertina).
/// </summary>
public sealed record BcvOfficialUsdQuote(decimal Rate, DateOnly? EffectiveDate, string Source);

public class BcvScraperService
{
    private const string BcvUrl = "https://www.bcv.org.ve/";
    private const string DolarApiCurrentOfficialUrl = "https://ve.dolarapi.com/v1/dolares";
    private const string DolarApiOfficialHistoryUrl = "https://ve.dolarapi.com/v1/historicos/dolares/oficial";

    private readonly HttpClient _httpClient;
    private readonly ILogger<BcvScraperService> _logger;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _fallbackTimeout;

    public BcvScraperService(HttpClient httpClient, ILogger<BcvScraperService> logger, IConfiguration? configuration = null)
    {
        _httpClient = httpClient;
        _logger = logger;

        int timeoutSeconds = 10;
        if (configuration != null && int.TryParse(configuration["BcvSettings:TimeoutSeconds"], out int configuredTimeout) && configuredTimeout > 0)
        {
            timeoutSeconds = configuredTimeout;
        }
        _timeout = TimeSpan.FromSeconds(timeoutSeconds);

        int fallbackTimeoutSeconds = 6;
        if (configuration != null && int.TryParse(configuration["BcvSettings:FallbackTimeoutSeconds"], out int configuredFallbackTimeout) && configuredFallbackTimeout > 0)
        {
            fallbackTimeoutSeconds = configuredFallbackTimeout;
        }
        _fallbackTimeout = TimeSpan.FromSeconds(fallbackTimeoutSeconds);

        _httpClient.Timeout = _timeout;

        // BCV often blocks requests without a browser-like User-Agent
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        _httpClient.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
    }

    /// <summary>
    /// Seam for deterministic tests. Production uses the current Venezuela calendar date.
    /// </summary>
    protected virtual DateOnly GetTodayVenezuelaDate() => TimeZoneHelper.GetVenezuelaDate();

    public virtual async Task<decimal?> GetOfficialUsdRateAsync(CancellationToken cancellationToken = default)
        => (await GetOfficialUsdQuoteAsync(cancellationToken))?.Rate;

    public virtual async Task<BcvOfficialUsdQuote?> GetOfficialUsdQuoteAsync(CancellationToken cancellationToken = default)
    {
        var bcvQuote = await TryGetBcvHtmlRateAsync(cancellationToken);
        if (bcvQuote != null)
        {
            return NormalizeQuote(bcvQuote);
        }

        var dolarApiQuote = await TryGetDolarApiOfficialRateAsync(cancellationToken);
        if (dolarApiQuote != null)
        {
            return NormalizeQuote(dolarApiQuote);
        }

        _logger.LogWarning("[BCV Scraper Audit] No official USD rate could be obtained from BCV HTML or DolarApi. The active system rate will be preserved.");
        return null;
    }

    private BcvOfficialUsdQuote NormalizeQuote(BcvOfficialUsdQuote quote)
    {
        var roundedRate = PricingCalculator.RoundExchangeRateCeiling(quote.Rate);
        _logger.LogInformation(
            "Official USD rate resolved from {Source}: Raw={RawRate}, Rounded={RoundedRate}, EffectiveDate={EffectiveDate}",
            quote.Source,
            quote.Rate,
            roundedRate,
            quote.EffectiveDate);
        return quote with { Rate = roundedRate };
    }

    private async Task<BcvOfficialUsdQuote?> TryGetBcvHtmlRateAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeout);

        try
        {
            _logger.LogInformation("Attempting to fetch official BCV USD rate from bcv.org.ve (timeout: {Timeout}s)...", _timeout.TotalSeconds);
            using var response = await _httpClient.GetAsync(BcvUrl, cts.Token);
            response.EnsureSuccessStatusCode();

            var html = await response.Content.ReadAsStringAsync(cts.Token);
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            // The BCV page has a div with id="dolar", inside which the rate is in a strong tag.
            var node = doc.DocumentNode.SelectSingleNode("//div[@id='dolar']//strong");
            if (node == null)
            {
                _logger.LogWarning("BCV USD rate node (//div[@id='dolar']//strong) not found on the page. Falling back to DolarApi.");
                return null;
            }

            var rawRate = ParseVenezuelanRate(node.InnerText);
            if (rawRate.HasValue && IsValidRate(rawRate.Value))
            {
                // Preferir la fecha del bloque USD; si el portal la publica una sola vez fuera
                // del bloque, se usa el texto completo como fallback.
                var dollarBlock = node.SelectSingleNode("ancestor::div[@id='dolar']");
                var effectiveDate = ParseBcvEffectiveDate(HtmlEntity.DeEntitize(dollarBlock?.InnerText ?? string.Empty))
                    ?? ParseBcvEffectiveDate(HtmlEntity.DeEntitize(doc.DocumentNode.InnerText));
                return new BcvOfficialUsdQuote(rawRate.Value, effectiveDate, "BCV HTML");
            }

            _logger.LogWarning("Failed to parse a valid BCV rate from '{RateText}'. Falling back to DolarApi.", node.InnerText);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Timeout fetching official BCV rate after {Timeout}s. Falling back to DolarApi.", _timeout.TotalSeconds);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to fetch official BCV rate via HTML. Falling back to DolarApi.");
            return null;
        }
    }

    /// <summary>
    /// Parser del formato venezolano: el punto agrupa miles y la coma separa decimales.
    /// Regla explícita para el caso ambiguo de un único separador con exactamente 3 dígitos
    /// finales ("1,050" o "1.050"): se interpreta como separador de miles porque el BCV publica
    /// tasas menores a 10 con 4 decimales ("9,1234"), nunca con 3. Así "1,050" jamás es 1.05.
    /// </summary>
    internal static decimal? ParseVenezuelanRate(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        var text = new string(rawText.Where(c => char.IsDigit(c) || c == '.' || c == ',' || c == '-').ToArray());
        if (!text.Any(char.IsDigit))
        {
            return null;
        }

        bool negative = text.StartsWith('-');
        text = text.TrimStart('-');

        int lastComma = text.LastIndexOf(',');
        int lastDot = text.LastIndexOf('.');

        if (lastComma >= 0 && lastDot >= 0)
        {
            char decimalSeparator = lastComma > lastDot ? ',' : '.';
            char groupSeparator = decimalSeparator == ',' ? '.' : ',';
            text = text.Replace(groupSeparator.ToString(), string.Empty, StringComparison.Ordinal);
            text = text.Replace(decimalSeparator, '.');
        }
        else if (lastComma >= 0 || lastDot >= 0)
        {
            char separator = lastComma >= 0 ? ',' : '.';
            var parts = text.Split(separator);

            if (parts.Length == 2 && parts[1].Length == 3 && parts[0].Length <= 2
                && parts[0].TrimStart('0').Length > 0)
            {
                // "1,050" / "1.050": grupo de miles, nunca 1.05. Un prefijo 0 ("0,050")
                // sigue siendo decimal.
                text = parts[0] + parts[1];
            }
            else if (parts.Length > 2)
            {
                // "1.234.567": todos los separadores son de miles.
                text = string.Concat(parts);
            }
            else
            {
                text = parts[0] + "." + parts[1];
            }
        }

        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        return negative ? -value : value;
    }

    /// <summary>
    /// Lee "Fecha Valor" del portal del BCV (dd/MM/yyyy, ISO o fecha larga en español).
    /// </summary>
    internal static DateOnly? ParseBcvEffectiveDate(string? pageText)
    {
        if (string.IsNullOrWhiteSpace(pageText))
        {
            return null;
        }

        var normalized = Regex.Replace(pageText, @"\s+", " ");
        var match = Regex.Match(normalized, @"Fecha\s+Valor\s*:?\s*(.{0,60})", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        var candidate = match.Groups[1].Value;
        var numeric = Regex.Match(candidate, @"\d{1,4}[/-]\d{1,2}[/-]\d{1,4}");
        if (numeric.Success)
        {
            var formats = new[] { "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy", "yyyy-MM-dd", "yyyy-M-d" };
            if (DateOnly.TryParseExact(numeric.Value, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return parsed;
            }
        }

        var longDate = Regex.Match(candidate, @"(\d{1,2})\s+de\s+([a-záéíóúñ]+)\s+de\s+(\d{4})", RegexOptions.IgnoreCase);
        if (longDate.Success && TryGetSpanishMonth(longDate.Groups[2].Value, out int month))
        {
            int day = int.Parse(longDate.Groups[1].Value, CultureInfo.InvariantCulture);
            int year = int.Parse(longDate.Groups[3].Value, CultureInfo.InvariantCulture);
            if (day is >= 1 and <= 31 && year is >= 1900 and <= 2200)
            {
                try
                {
                    return new DateOnly(year, month, day);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    private static bool TryGetSpanishMonth(string value, out int month)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "enero": month = 1; return true;
            case "febrero": month = 2; return true;
            case "marzo": month = 3; return true;
            case "abril": month = 4; return true;
            case "mayo": month = 5; return true;
            case "junio": month = 6; return true;
            case "julio": month = 7; return true;
            case "agosto": month = 8; return true;
            case "septiembre": month = 9; return true;
            case "octubre": month = 10; return true;
            case "noviembre": month = 11; return true;
            case "diciembre": month = 12; return true;
            default: month = 0; return false;
        }
    }

    private async Task<BcvOfficialUsdQuote?> TryGetDolarApiOfficialRateAsync(CancellationToken cancellationToken)
    {
        var today = GetTodayVenezuelaDate();
        var isWeekend = today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

        var currentRate = await TryGetDolarApiCurrentOfficialAsync(cancellationToken);

        if (!isWeekend)
        {
            if (currentRate != null)
            {
                return currentRate;
            }

            return await TryGetDolarApiHistoricalLatestAsync(today, cancellationToken);
        }

        // On weekends DolarApi's current official quote is usually the previous Friday rate.
        // Prefer the next official date already published in the official history (Monday or later).
        if (currentRate?.EffectiveDate is DateOnly currentDate && currentDate > today)
        {
            _logger.LogInformation(
                "Weekend detected: DolarApi current official already has the next official rate {Rate} for {Date}.",
                currentRate.Rate,
                currentDate);
            return currentRate;
        }

        var nextRate = await TryGetDolarApiHistoricalNextAsync(today, cancellationToken);
        if (nextRate != null)
        {
            return nextRate;
        }

        _logger.LogWarning(
            "Weekend detected and DolarApi has no next official rate after {Today}. Refusing to persist the previous weekday rate.",
            today);
        return null;
    }

    private async Task<BcvOfficialUsdQuote?> TryGetDolarApiCurrentOfficialAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonDocumentAsync(DolarApiCurrentOfficialUrl, "DolarApi current official", cancellationToken);

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("fuente", out var source)
                    || !string.Equals(source.GetString(), "oficial", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!TryGetDecimal(item, "promedio", out var rate) || !IsValidRate(rate))
                {
                    _logger.LogWarning("DolarApi current official returned an invalid rate: {Rate}.", rate);
                    continue;
                }

                var date = TryGetDate(item, "fechaActualizacion");
                _logger.LogInformation("DolarApi current official rate: Raw={Rate}, Date={Date}.", rate, date);
                return new BcvOfficialUsdQuote(rate, date, "DolarApi current official");
            }

            _logger.LogWarning("DolarApi current endpoint did not return a valid official USD rate.");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch DolarApi current official rate.");
            return null;
        }
    }

    private async Task<BcvOfficialUsdQuote?> TryGetDolarApiHistoricalLatestAsync(DateOnly today, CancellationToken cancellationToken)
    {
        var history = await TryGetDolarApiOfficialHistoryAsync(cancellationToken);
        if (history == null || history.Count == 0)
        {
            return null;
        }

        var latest = history
            .Where(entry => entry.EffectiveDate <= today)
            .OrderByDescending(entry => entry.EffectiveDate)
            .FirstOrDefault();

        if (latest == null)
        {
            _logger.LogWarning("DolarApi official history has no rate on or before {Today}.", today);
            return null;
        }

        _logger.LogInformation("DolarApi historical official rate: Raw={Rate}, Date={Date}.", latest.Rate, latest.EffectiveDate);
        return latest;
    }

    private async Task<BcvOfficialUsdQuote?> TryGetDolarApiHistoricalNextAsync(DateOnly today, CancellationToken cancellationToken)
    {
        var history = await TryGetDolarApiOfficialHistoryAsync(cancellationToken);
        if (history == null || history.Count == 0)
        {
            return null;
        }

        var next = history
            .Where(entry => entry.EffectiveDate > today)
            .OrderBy(entry => entry.EffectiveDate)
            .FirstOrDefault();

        if (next == null)
        {
            return null;
        }

        _logger.LogInformation("DolarApi historical next official rate: Raw={Rate}, Date={Date}.", next.Rate, next.EffectiveDate);
        return next;
    }

    private async Task<List<BcvOfficialUsdQuote>?> TryGetDolarApiOfficialHistoryAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonDocumentAsync(DolarApiOfficialHistoryUrl, "DolarApi official history", cancellationToken);
            var history = new List<BcvOfficialUsdQuote>();

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (!TryGetDecimal(item, "promedio", out var rate) || !IsValidRate(rate))
                {
                    continue;
                }

                var date = TryGetDate(item, "fecha");
                if (!date.HasValue)
                {
                    continue;
                }

                history.Add(new BcvOfficialUsdQuote(rate, date, "DolarApi official history"));
            }

            if (history.Count == 0)
            {
                _logger.LogWarning("DolarApi official history returned no valid rates.");
                return null;
            }

            return history;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch DolarApi official history.");
            return null;
        }
    }

    private async Task<JsonDocument> GetJsonDocumentAsync(string url, string provider, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_fallbackTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Timeout fetching {Provider} after {Timeout}s.", provider, _fallbackTimeout.TotalSeconds);
            throw new TimeoutException($"Tiempo de espera agotado ({_fallbackTimeout.TotalSeconds}s) al consultar {provider}.", ex);
        }
    }

    private static bool TryGetDecimal(JsonElement element, string propertyName, out decimal value)
    {
        value = 0;
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return false;
        }

        return property.ValueKind switch
        {
            JsonValueKind.Number => property.TryGetDecimal(out value),
            JsonValueKind.String => decimal.TryParse(property.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value),
            _ => false
        };
    }

    private static DateOnly? TryGetDate(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var raw = property.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateTimeOffset))
        {
            var venezuelaTime = TimeZoneInfo.ConvertTime(dateTimeOffset, TimeZoneHelper.GetVenezuelaTimeZone());
            return DateOnly.FromDateTime(venezuelaTime.Date);
        }

        return null;
    }

    private static bool IsValidRate(decimal rate) => rate > 0 && rate < 1_000_000m;
}
