using Core.DTOs;
using Core.Entities;

namespace Desktop.Client.Sync;

/// <summary>
/// 04-C: datos de alta/edición local de un producto. Las categorías llegan como ids locales del
/// store y se traducen a SyncId antes de encolar el cambio. El costo no viaja al hub (el protocolo
/// Product no lo transporta); el precio resultante sí viaja como versión.
/// </summary>
public sealed record OfflineProductData
{
    public string Name { get; init; } = string.Empty;
    public string Sku { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public bool IsActive { get; init; } = true;
    public bool IsFractional { get; init; }
    public UnitOfMeasureType UnitOfMeasure { get; init; } = UnitOfMeasureType.Und;
    public decimal MinWholesaleQuantity { get; init; } = 6m;
    public bool HasWholesale { get; init; }
    public decimal LowStockThreshold { get; init; }
    public decimal StockQuantity { get; init; }
    public bool IsCashAdvance { get; init; }
    public bool IsGroupHeader { get; init; }
    public bool IsStockShared { get; init; }
    public bool HasIndependentPricing { get; init; }
    public decimal ConversionFactor { get; init; } = 1m;
    public string? GroupKey { get; init; }
    public Guid? ParentProductSyncId { get; init; }
    public decimal CostPriceUsd { get; init; }
    public decimal PriceRetailUsd { get; init; }
    public decimal PriceWholesaleUsd { get; init; }
    public decimal ProfitMarginRetail { get; init; }
    public decimal ProfitMarginWholesale { get; init; }
    public RoundingRuleType? RoundingRuleUsd { get; init; }
    public RoundingRuleType? RoundingRuleCashBs { get; init; }
}

/// <summary>
/// 06-B (A): producto local y versión de precio activa leídos en una sola operación, para que la
/// línea de venta capture exactamente la versión que produjo su precio aunque un pull llegue en
/// medio.
/// </summary>
public sealed record LocalSaleProductSnapshot(ProductDto Product, Guid? ActivePriceVersionSyncId);

/// <summary>04-C: fila del historial local de precios (append-only).</summary>
public sealed record LocalPriceVersionInfo(
    Guid SyncId,
    int VersionNumber,
    decimal PriceUsd,
    decimal PriceRetailUsd,
    decimal PriceWholesaleUsd,
    decimal ProfitMarginRetail,
    decimal ProfitMarginWholesale,
    RoundingRuleType? RoundingRuleUsd,
    RoundingRuleType? RoundingRuleCashBs,
    string Source,
    Guid? SourceRefSyncId,
    Guid? BatchSyncId,
    DateTime EffectiveAtUtc,
    DateTime CreatedAtUtc,
    bool IsActive);

/// <summary>04-C: aviso de merge por SKU (mismo producto creado en dos dispositivos).</summary>
public sealed record LocalMergeNotice(
    long Id,
    Guid LocalSyncId,
    Guid GlobalSyncId,
    string? Sku,
    DateTime CreatedAtUtc);

/// <summary>04-C: datos mínimos de un producto local para resolver una línea de factura por código.</summary>
public sealed record ProductForInvoiceMatch(
    int LocalId,
    Guid SyncId,
    string Sku,
    string Name,
    decimal CostPriceUsd,
    decimal ProfitMarginRetail,
    decimal ProfitMarginWholesale,
    bool HasWholesale,
    decimal StockQuantity,
    RoundingRuleType? RoundingRuleCashBs);
