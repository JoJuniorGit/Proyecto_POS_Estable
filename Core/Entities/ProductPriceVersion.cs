namespace Core.Entities;

/// <summary>
/// Origen de una versión de precio. Se persiste por nombre (estilo del repo) para que el
/// historial sea legible y estable entre dispositivos.
/// </summary>
public enum ProductPriceVersionSource
{
    Legacy = 0,
    Manual = 1,
    SupplierInvoice = 2,
    BulkImport = 3,
    PriceList = 4
}

/// <summary>
/// Handoff 02 (D5): versión append-only del precio de un producto. Una versión nunca se
/// actualiza ni se borra; el cambio de precio se representa creando otra fila y moviendo
/// <see cref="Product.ActivePriceVersionId"/>. Los precios de referencia son USD; el Bs.S se
/// deriva con la tasa y la política de redondeo vigentes.
/// </summary>
public class ProductPriceVersion
{
    public int Id { get; set; }

    /// <summary>Identidad global de sync de la versión (UUIDv7, handoff 01/02).</summary>
    public Guid SyncId { get; set; } = Guid.CreateVersion7();

    public int ProductId { get; set; }
    public Product? Product { get; set; }

    /// <summary>Correlativo por producto (1, 2, 3...); se apoya en el índice único.</summary>
    public int VersionNumber { get; set; }

    public decimal PriceUsd { get; set; }
    public decimal PriceRetailUsd { get; set; }
    public decimal PriceWholesaleUsd { get; set; }
    public decimal ProfitMarginRetail { get; set; }
    public decimal ProfitMarginWholesale { get; set; }
    public Core.DTOs.RoundingRuleType? RoundingRuleUsd { get; set; }
    public Core.DTOs.RoundingRuleType? RoundingRuleCashBs { get; set; }

    public ProductPriceVersionSource Source { get; set; } = ProductPriceVersionSource.Manual;

    /// <summary>Factura de proveedor o batch que originó el cambio, cuando aplica.</summary>
    public Guid? SourceRefSyncId { get; set; }

    /// <summary>Agrupa los cambios masivos de una misma operación (bulk/import).</summary>
    public Guid? BatchSyncId { get; set; }

    public DateTime EffectiveAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int? CreatedBy { get; set; }
}
