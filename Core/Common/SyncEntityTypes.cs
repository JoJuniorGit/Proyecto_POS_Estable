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
}
