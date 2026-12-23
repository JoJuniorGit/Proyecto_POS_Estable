namespace Core.Constants;

public static class SettingKeys
{
    public const string AllowNegativeStock = "Inventory.AllowNegativeStock";

    // La tasa BCV no se replica como setting genérico: tiene su flujo append-only (handoff 02).
    public const string ExchangeRate = "ExchangeRate";
    public const string CashAdvanceTransferCommissionPct = "CashAdvance.TransferCommissionPct";

    // Facturacion propia del punto de venta. Ausente o ilegible = apagada (default seguro).
    public static class Invoicing
    {
        public const string Enabled = "Invoicing.Enabled";
    }
    public const string CashAdvanceCashCommissionPct = "CashAdvance.CashCommissionPct";

    // 8.184-T1 (S1): políticas globales de precios y redondeo. Storage: enum por NOMBRE
    // (Enum.TryParse + Enum.IsDefined) y bool ("True"/"False"); el lector resuelve defaults
    // ExactMath / ExactMath / true cuando la clave falta o es ilegible.
    public static class Pricing
    {
        public const string DefaultUsdRoundingRule = "Pricing.DefaultUsdRoundingRule";
        public const string DefaultCashBsRoundingRule = "Pricing.DefaultCashBsRoundingRule";
        public const string DefaultEnforceMinimumMarginFloor = "Pricing.DefaultEnforceMinimumMarginFloor";
        // 8.244: porcentaje de ganancia por defecto para líneas nuevas/sin producto (30 si falta).
        public const string DefaultProfitMarginPercent = "Pricing.DefaultProfitMarginPercent";
    }

    // 8.211-T1 (S2): perfil monetario configurable sobre el almacén key-value existente. El modo se
    // persiste por NOMBRE (Single/Dual); los símbolos son texto de presentación recortado (1-8).
    public static class Monetary
    {
        public const string Mode = "Monetary.Mode";
        public const string PrimaryCurrencyCode = "Monetary.PrimaryCurrencyCode";
        public const string PrimaryCurrencySymbol = "Monetary.PrimaryCurrencySymbol";
        public const string SecondaryCurrencyCode = "Monetary.SecondaryCurrencyCode";
        public const string SecondaryCurrencySymbol = "Monetary.SecondaryCurrencySymbol";
    }
}
