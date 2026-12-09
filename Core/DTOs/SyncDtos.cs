using System.Text.Json;

namespace Core.DTOs;

/// <summary>Estados por ítem del push. El cliente decide reintentos con este contrato.</summary>
public static class SyncPushStatuses
{
    public const string Applied = "applied";
    public const string Duplicate = "duplicate";
    public const string Conflict = "conflict";
    public const string Rejected = "rejected";
}

public sealed class SyncPushRequest
{
    public Guid DeviceId { get; set; }

    public List<SyncPushItem> Changes { get; set; } = new();
}

public sealed class SyncPushItem
{
    public Guid ClientChangeId { get; set; }

    public string EntityType { get; set; } = string.Empty;

    public Guid EntitySyncId { get; set; }

    /// <summary>Upsert | Append | Delete (el handler de cada entidad valida cuáles acepta).</summary>
    public string Operation { get; set; } = "Upsert";

    public JsonElement? Payload { get; set; }

    /// <summary>Secuencia base que el dispositivo conocía al crear el cambio (política de conflicto).</summary>
    public long? BaseSequence { get; set; }
}

public sealed class SyncPushItemResult
{
    public Guid ClientChangeId { get; set; }

    public string Status { get; set; } = SyncPushStatuses.Rejected;

    public long? Sequence { get; set; }

    public JsonElement? Result { get; set; }

    public string? Error { get; set; }
}

public sealed class SyncPushResponse
{
    public List<SyncPushItemResult> Items { get; set; } = new();
}

public sealed class SyncChangeDto
{
    public long Sequence { get; set; }

    public Guid DeviceId { get; set; }

    public Guid ClientChangeId { get; set; }

    public string EntityType { get; set; } = string.Empty;

    public Guid EntitySyncId { get; set; }

    public string Operation { get; set; } = string.Empty;

    public JsonElement? Payload { get; set; }

    public DateTime AppliedAtUtc { get; set; }
}

public sealed class SyncPullResponse
{
    public List<SyncChangeDto> Changes { get; set; } = new();

    public long NextSequence { get; set; }

    public bool HasMore { get; set; }
}

/// <summary>
/// Snapshot inicial del hub (handoff 02). Pagina productos; la página 1 incluye settings, tasa y
/// todas las categorías. El cliente no está sincronizado hasta que HasMore=false y el checksum
/// acumulado coincide. Los clientes mínimos quedan fuera de v1 (ver feature doc).
/// </summary>
public sealed class SyncSnapshotDto
{
    public string SnapshotVersion { get; set; } = "0";

    public long ServerSequence { get; set; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 100;

    public int TotalProducts { get; set; }

    public int TotalCategories { get; set; }

    public bool HasMore { get; set; }

    /// <summary>SHA-256 del catálogo completo (productos + categorías), no solo de esta página.</summary>
    public string Checksum { get; set; } = string.Empty;

    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.Ordinal);

    public SyncSnapshotExchangeRateDto? ExchangeRate { get; set; }

    public List<SyncSnapshotProductDto> Products { get; set; } = new();

    public List<SyncSnapshotCategoryDto> Categories { get; set; } = new();
}

public sealed class SyncSnapshotProductDto
{
    public Guid SyncId { get; set; }
    public string SKU { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool IsFractional { get; set; }
    public bool HasWholesale { get; set; }
    public bool IsCashAdvance { get; set; }
    public bool IsGroupHeader { get; set; }
    public bool IsStockShared { get; set; }
    public bool HasIndependentPricing { get; set; }
    public string UnitOfMeasure { get; set; } = string.Empty;
    public decimal MinWholesaleQuantity { get; set; }
    public decimal ConversionFactor { get; set; }
    public string? GroupKey { get; set; }
    public Guid? ParentProductSyncId { get; set; }
    public decimal StockQuantity { get; set; }
    public decimal ReservedQuantity { get; set; }
    public decimal LowStockThreshold { get; set; }
    public decimal PriceUsd { get; set; }
    public decimal PriceRetailUsd { get; set; }
    public decimal PriceWholesaleUsd { get; set; }
    public decimal PriceBsS { get; set; }
    public decimal LastConversionRate { get; set; }
    public RoundingRuleType? RoundingRuleUsd { get; set; }
    public RoundingRuleType? RoundingRuleCashBs { get; set; }
    public List<Guid> CategorySyncIds { get; set; } = new();
    public SyncSnapshotPriceVersionDto? ActivePriceVersion { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}

public sealed class SyncSnapshotPriceVersionDto
{
    public Guid SyncId { get; set; }
    public int VersionNumber { get; set; }
    public decimal PriceUsd { get; set; }
    public decimal PriceRetailUsd { get; set; }
    public decimal PriceWholesaleUsd { get; set; }
    public decimal ProfitMarginRetail { get; set; }
    public decimal ProfitMarginWholesale { get; set; }
    public RoundingRuleType? RoundingRuleUsd { get; set; }
    public RoundingRuleType? RoundingRuleCashBs { get; set; }
    public string Source { get; set; } = string.Empty;
    public Guid? SourceRefSyncId { get; set; }
    public Guid? BatchSyncId { get; set; }
    public DateTime EffectiveAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public int? CreatedBy { get; set; }
}

public sealed class SyncSnapshotCategoryDto
{
    public Guid SyncId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public Guid? ParentCategorySyncId { get; set; }
}

public sealed class SyncSnapshotExchangeRateDto
{
    public Guid SyncId { get; set; }
    public decimal Rate { get; set; }
    public DateOnly Date { get; set; }
    public DateTime EffectiveAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string Source { get; set; } = string.Empty;
}

/// <summary>
/// Handoff 03: reporte de reconciliación del stock aplicado por ventas offline. No altera datos;
/// expone ventas aplicadas, movimientos aplicados, cuarentenas, negativos y diferencias entre el
/// stock vivo del hub y el derivado de sus movimientos (posibles ajustes absolutos).
/// </summary>
public sealed class SyncReconciliationDto
{
    public int AppliedSales { get; set; }

    public int ConflictSales { get; set; }

    public int AppliedStockMovements { get; set; }

    public List<SyncReconciliationConflictDto> QuarantinedSales { get; set; } = new();

    public List<SyncReconciliationProductDto> NegativeStockProducts { get; set; } = new();

    public List<SyncReconciliationProductDto> LedgerDifferences { get; set; } = new();
}

public sealed class SyncReconciliationConflictDto
{
    public Guid SaleSyncId { get; set; }

    public int SaleId { get; set; }

    public DateTime Date { get; set; }

    public DateOnly BusinessDay { get; set; }

    public string? Reason { get; set; }
}

public sealed class SyncReconciliationProductDto
{
    public Guid ProductSyncId { get; set; }

    public string SKU { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public decimal StockQuantity { get; set; }

    /// <summary>Suma de los movimientos del Kardex; null cuando el producto no tiene movimientos.</summary>
    public decimal? MovementSum { get; set; }

    /// <summary>StockQuantity - MovementSum; solo se informa cuando difiere.</summary>
    public decimal? Difference { get; set; }
}

public sealed class SyncDeviceDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Platform { get; set; } = string.Empty;

    /// <summary>Huella informativa del cliente (handoff 05); no participa de la autorización.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public int UserId { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? LastSeenAtUtc { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    public int? RevokedByUserId { get; set; }
}
