namespace Core.Common;

/// <summary>Tipos de entidad del protocolo de sync (discriminador persistido por nombre).</summary>
public static class SyncEntityTypes
{
    public const string SystemSetting = "SystemSetting";
    public const string Product = "Product";
    public const string ProductMerge = "ProductMerge";
    public const string ProductPriceVersion = "ProductPriceVersion";
    public const string Category = "Category";
    public const string ExchangeRate = "ExchangeRate";
    // Handoff 03: venta append-only aplicada por el hub y corrección del día de negocio.
    public const string Sale = "Sale";
    public const string SaleBusinessDayCorrected = "SaleBusinessDayCorrected";
}
