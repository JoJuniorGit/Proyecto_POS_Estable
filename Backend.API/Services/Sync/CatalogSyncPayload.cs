using System.Globalization;
using System.Text.Json;
using Core.DTOs;
using Core.Entities;

namespace Backend.API.Services.Sync;

internal readonly record struct ProductPriceValues(
    decimal PriceUsd,
    decimal PriceRetailUsd,
    decimal PriceWholesaleUsd,
    decimal ProfitMarginRetail,
    decimal ProfitMarginWholesale,
    RoundingRuleType? RoundingRuleUsd,
    RoundingRuleType? RoundingRuleCashBs,
    ProductPriceVersionSource Source,
    Guid? SourceRefSyncId,
    Guid? BatchSyncId,
    DateTime EffectiveAtUtc,
    DateTime CreatedAtUtc,
    Guid? VersionSyncId = null);

/// <summary>
/// Lectura defensiva de los payloads de catálogo del handoff 02. System.Text.Json es
/// case-sensitive; los clientes pueden variar el casing, así que se busca por nombre
/// case-insensitive y se validan rangos antes de tocar el modelo.
/// </summary>
internal static class CatalogSyncPayload
{
    private const decimal MaxPrice = 1_000_000m;
    private const decimal MaxMargin = 1_000m;

    public static bool TryGetObject(JsonElement? payload, out JsonElement value)
    {
        if (payload is { ValueKind: JsonValueKind.Object } element)
        {
            value = element;
            return true;
        }

        value = default;
        return false;
    }

    public static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public static string? GetString(JsonElement element, string name)
        => TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static bool GetBool(JsonElement element, string name, bool fallback = false)
        => TryGetProperty(element, name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    public static int? GetInt(JsonElement element, string name)
        => TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    public static decimal? GetDecimal(JsonElement element, string name)
        => TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)
            ? number
            : null;

    public static Guid? GetGuid(JsonElement element, string name)
        => TryGetProperty(element, name, out var value)
            && value.ValueKind == JsonValueKind.String
            && Guid.TryParse(value.GetString(), out var guid)
            && guid != Guid.Empty
                ? guid
                : null;

    public static DateTime? GetDateTimeUtc(JsonElement element, string name)
        => TryGetProperty(element, name, out var value)
            && value.ValueKind == JsonValueKind.String
            && DateTime.TryParse(
                value.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
                ? parsed
                : null;

    public static List<Guid>? GetGuidList(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var result = new List<Guid>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var guid) || guid == Guid.Empty)
            {
                return null;
            }

            result.Add(guid);
        }

        return result;
    }

    public static bool TryGetRoundingRule(JsonElement element, string name, out RoundingRuleType? rule, out string error)
    {
        rule = null;
        error = string.Empty;
        if (!TryGetProperty(element, name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var numeric))
        {
            if (!Enum.IsDefined(typeof(RoundingRuleType), numeric))
            {
                error = $"{name} contiene un valor no reconocido.";
                return false;
            }

            rule = (RoundingRuleType)numeric;
            return true;
        }

        if (value.ValueKind == JsonValueKind.String
            && Enum.TryParse<RoundingRuleType>(value.GetString(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
        {
            rule = parsed;
            return true;
        }

        error = $"{name} debe ser un entero o nombre de RoundingRuleType.";
        return false;
    }

    public static bool TryReadPriceValues(
        JsonElement prices,
        DateTime nowUtc,
        out ProductPriceValues values,
        out string error)
    {
        values = default;
        error = string.Empty;

        var retail = GetDecimal(prices, "priceRetailUsd");
        if (retail is null)
        {
            error = "prices.priceRetailUsd es obligatorio.";
            return false;
        }

        var priceUsd = GetDecimal(prices, "priceUsd") ?? retail.Value;
        var wholesale = GetDecimal(prices, "priceWholesaleUsd") ?? retail.Value;
        var marginRetail = GetDecimal(prices, "profitMarginRetail");
        if (marginRetail is null)
        {
            error = "prices.profitMarginRetail es obligatorio.";
            return false;
        }

        var marginWholesale = GetDecimal(prices, "profitMarginWholesale") ?? marginRetail.Value;

        if (retail is < 0m or > MaxPrice
            || priceUsd is < 0m or > MaxPrice
            || wholesale is < 0m or > MaxPrice)
        {
            error = $"Los precios deben estar entre 0 y {MaxPrice.ToString(CultureInfo.InvariantCulture)}.";
            return false;
        }

        if (marginRetail is < 0m or > MaxMargin || marginWholesale is < 0m or > MaxMargin)
        {
            error = $"Los márgenes deben estar entre 0 y {MaxMargin.ToString(CultureInfo.InvariantCulture)}.";
            return false;
        }

        if (wholesale > retail.Value)
        {
            error = "priceWholesaleUsd no puede superar priceRetailUsd.";
            return false;
        }

        if (!TryGetRoundingRule(prices, "roundingRuleUsd", out var roundingUsd, out error)
            || !TryGetRoundingRule(prices, "roundingRuleCashBs", out var roundingCashBs, out error))
        {
            return false;
        }

        if (!TryParseSource(GetString(prices, "source"), out var source, out error))
        {
            return false;
        }

        values = new ProductPriceValues(
            priceUsd,
            retail.Value,
            wholesale,
            marginRetail.Value,
            marginWholesale,
            roundingUsd,
            roundingCashBs,
            source,
            GetGuid(prices, "sourceRefSyncId"),
            GetGuid(prices, "batchSyncId"),
            GetDateTimeUtc(prices, "effectiveAtUtc") ?? nowUtc,
            GetDateTimeUtc(prices, "createdAtUtc") ?? nowUtc,
            GetGuid(prices, "versionSyncId"));
        return true;
    }

    public static bool TryParseSource(string? source, out ProductPriceVersionSource parsed, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(source))
        {
            parsed = ProductPriceVersionSource.Manual;
            return true;
        }

        if (Enum.TryParse<ProductPriceVersionSource>(source, ignoreCase: true, out parsed)
            && parsed != ProductPriceVersionSource.Legacy)
        {
            return true;
        }

        parsed = ProductPriceVersionSource.Manual;
        error = "prices.source debe ser Manual, SupplierInvoice, BulkImport o PriceList.";
        return false;
    }

    public static bool TryReadPriceVersionNumbers(
        JsonElement element,
        DateTime nowUtc,
        out ProductPriceValues values,
        out string error)
        => TryReadPriceValues(element, nowUtc, out values, out error);
}
