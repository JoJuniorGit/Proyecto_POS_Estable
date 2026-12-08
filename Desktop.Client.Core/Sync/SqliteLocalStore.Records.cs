using System.Globalization;
using System.Text.Json;
using Core.DTOs;
using Core.Entities;
using Microsoft.Data.Sqlite;

namespace Desktop.Client.Sync;

public sealed partial class SqliteLocalStore
{
    private sealed class ProductRecord
    {
        public int Id { get; set; }
        public Guid SyncId { get; set; }
        public string Sku { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;
        public bool IsDeleted { get; set; }
        public bool IsFractional { get; set; }
        public bool HasWholesale { get; set; }
        public bool IsCashAdvance { get; set; }
        public bool IsGroupHeader { get; set; }
        public bool IsStockShared { get; set; }
        public bool HasIndependentPricing { get; set; }
        public string UnitOfMeasure { get; set; } = "Und";
        public decimal MinWholesaleQuantity { get; set; } = 6m;
        public decimal ConversionFactor { get; set; } = 1m;
        public string? GroupKey { get; set; }
        public Guid? ParentSyncId { get; set; }
        public decimal StockQuantity { get; set; }
        public decimal ReservedQuantity { get; set; }
        public decimal LowStockThreshold { get; set; }
        public decimal PriceUsd { get; set; }
        public decimal PriceRetailUsd { get; set; }
        public decimal PriceWholesaleUsd { get; set; }
        public decimal PriceBsS { get; set; }
        public decimal ProfitMarginRetail { get; set; }
        public decimal ProfitMarginWholesale { get; set; }
        public RoundingRuleType? RoundingRuleUsd { get; set; }
        public RoundingRuleType? RoundingRuleCashBs { get; set; }
        public Guid? ActivePriceVersionSyncId { get; set; }
        public int? ActivePriceVersionNumber { get; set; }
        public DateTime? ActiveEffectiveAtUtc { get; set; }
        public DateTime? ActiveCreatedAtUtc { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? UpdatedAtUtc { get; set; }
    }

    private sealed class CategoryRecord
    {
        public int Id { get; set; }
        public Guid SyncId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string NormalizedName { get; set; } = string.Empty;
        public Guid? ParentSyncId { get; set; }
    }

    private readonly struct DbRow
    {
        private readonly SqliteDataReader _reader;

        public DbRow(SqliteDataReader reader) => _reader = reader;

        public string Str(string name) => _reader.GetString(_reader.GetOrdinal(name));

        public string? StrOrNull(string name)
        {
            var ordinal = _reader.GetOrdinal(name);
            return _reader.IsDBNull(ordinal) ? null : _reader.GetString(ordinal);
        }

        public int Int(string name) => _reader.GetInt32(_reader.GetOrdinal(name));

        public int? IntOrNull(string name)
        {
            var ordinal = _reader.GetOrdinal(name);
            return _reader.IsDBNull(ordinal) ? null : _reader.GetInt32(ordinal);
        }

        public long Long(string name) => _reader.GetInt64(_reader.GetOrdinal(name));

        public long? LongOrNull(string name)
        {
            var ordinal = _reader.GetOrdinal(name);
            return _reader.IsDBNull(ordinal) ? null : _reader.GetInt64(ordinal);
        }

        public bool Bool(string name) => _reader.GetInt64(_reader.GetOrdinal(name)) != 0;

        public decimal Dec(string name) => ToDecimal(StrOrNull(name));

        public DateTime Utc(string name) => ParseUtc(Str(name)) ?? DateTime.MinValue;

        public DateTime? UtcOrNull(string name) => ParseUtc(StrOrNull(name));
    }

    private static ProductRecord ReadProductRecord(SqliteDataReader reader)
    {
        var row = new DbRow(reader);
        return new ProductRecord
        {
            Id = row.Int("id"),
            SyncId = Guid.Parse(row.Str("sync_id")),
            Sku = row.Str("sku"),
            Name = row.Str("name"),
            Description = row.Str("description"),
            IsActive = row.Bool("is_active"),
            IsDeleted = row.Bool("is_deleted"),
            IsFractional = row.Bool("is_fractional"),
            HasWholesale = row.Bool("has_wholesale"),
            IsCashAdvance = row.Bool("is_cash_advance"),
            IsGroupHeader = row.Bool("is_group_header"),
            IsStockShared = row.Bool("is_stock_shared"),
            HasIndependentPricing = row.Bool("has_independent_pricing"),
            UnitOfMeasure = row.Str("unit_of_measure"),
            MinWholesaleQuantity = row.Dec("min_wholesale_quantity"),
            ConversionFactor = row.Dec("conversion_factor"),
            GroupKey = row.StrOrNull("group_key"),
            ParentSyncId = ParseGuidOrNull(row.StrOrNull("parent_sync_id")),
            StockQuantity = row.Dec("stock_quantity"),
            ReservedQuantity = row.Dec("reserved_quantity"),
            LowStockThreshold = row.Dec("low_stock_threshold"),
            PriceUsd = row.Dec("price_usd"),
            PriceRetailUsd = row.Dec("price_retail_usd"),
            PriceWholesaleUsd = row.Dec("price_wholesale_usd"),
            PriceBsS = row.Dec("price_bs_s"),
            ProfitMarginRetail = row.Dec("profit_margin_retail"),
            ProfitMarginWholesale = row.Dec("profit_margin_wholesale"),
            RoundingRuleUsd = ParseRule(row.IntOrNull("rounding_rule_usd")),
            RoundingRuleCashBs = ParseRule(row.IntOrNull("rounding_rule_cash_bs")),
            ActivePriceVersionSyncId = ParseGuidOrNull(row.StrOrNull("active_price_version_sync_id")),
            ActivePriceVersionNumber = row.IntOrNull("active_price_version_number"),
            ActiveEffectiveAtUtc = row.UtcOrNull("active_effective_at_utc"),
            ActiveCreatedAtUtc = row.UtcOrNull("active_created_at_utc"),
            CreatedAtUtc = row.Utc("created_at_utc"),
            UpdatedAtUtc = row.UtcOrNull("updated_at_utc")
        };
    }

    private static CategoryRecord ReadCategoryRecord(SqliteDataReader reader)
    {
        var row = new DbRow(reader);
        return new CategoryRecord
        {
            Id = row.Int("id"),
            SyncId = Guid.Parse(row.Str("sync_id")),
            Name = row.Str("name"),
            NormalizedName = row.Str("normalized_name"),
            ParentSyncId = ParseGuidOrNull(row.StrOrNull("parent_sync_id"))
        };
    }

    private static Guid? ParseGuidOrNull(string? value)
        => Guid.TryParse(value, out var parsed) && parsed != Guid.Empty ? parsed : null;

    private static RoundingRuleType? ParseRule(int? value)
    {
        if (value is null)
        {
            return null;
        }

        var rule = (RoundingRuleType)value.Value;
        return Enum.IsDefined(rule) ? rule : null;
    }

    private static UnitOfMeasureType ParseUnit(string? value)
        => Enum.TryParse<UnitOfMeasureType>(value, ignoreCase: true, out var unit) && Enum.IsDefined(unit)
            ? unit
            : UnitOfMeasureType.Und;

    internal static DateTime? ParseDateOnlyAsUtc(string? value)
        => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc)
            : null;
}

/// <summary>
/// Lectura defensiva de los payloads JSON del journal (case-insensitive y tolerante a enteros o
/// nombres de enum). Los payloads llegan del hub; un cambio conocido malformado se reporta como
/// error para no avanzar el cursor con datos a medio aplicar.
/// </summary>
internal static class LocalJson
{
    public static JsonElement RequireObject(JsonElement? payload, string entityType)
    {
        if (payload is { ValueKind: JsonValueKind.Object } element)
        {
            return element;
        }

        throw new InvalidDataException($"El payload de {entityType} debe ser un objeto JSON.");
    }

    public static bool Has(JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out _))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryGet(JsonElement element, string name, out JsonElement value)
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
        => TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static bool GetBool(JsonElement element, string name, bool fallback = false)
        => TryGet(element, name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    public static int? GetInt(JsonElement element, string name)
        => TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    public static decimal? GetDecimal(JsonElement element, string name)
        => TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)
            ? number
            : null;

    public static Guid? GetGuid(JsonElement element, string name)
        => TryGet(element, name, out var value)
            && value.ValueKind == JsonValueKind.String
            && Guid.TryParse(value.GetString(), out var guid)
            && guid != Guid.Empty
                ? guid
                : null;

    public static DateTime? GetDateTimeUtc(JsonElement element, string name)
        => TryGet(element, name, out var value)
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
        if (!TryGet(element, name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var result = new List<Guid>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var guid) || guid == Guid.Empty)
            {
                continue;
            }

            result.Add(guid);
        }

        return result;
    }

    public static Core.DTOs.RoundingRuleType? GetRoundingRule(JsonElement element, string name)
    {
        if (!TryGet(element, name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var numeric))
        {
            var byNumber = (Core.DTOs.RoundingRuleType)numeric;
            return Enum.IsDefined(byNumber) ? byNumber : null;
        }

        if (value.ValueKind == JsonValueKind.String
            && Enum.TryParse<Core.DTOs.RoundingRuleType>(value.GetString(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        return null;
    }
}
