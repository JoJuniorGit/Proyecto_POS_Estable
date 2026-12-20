namespace Core.Constants;

public static class SettingKeys
{
    public const string AllowNegativeStock = "Inventory.AllowNegativeStock";
    public const string ManualPriceOverrideAllowedRoles = "Authorization.ManualPriceOverrideAllowedRoles";
    public const string CashAdvanceTransferCommissionPct = "CashAdvance.TransferCommissionPct";
    public const string CashAdvanceCashCommissionPct = "CashAdvance.CashCommissionPct";

    // Blind daily closure per-currency tolerance settings (invariant decimal strings; invalid or
    // negative values fall back to the defaults 0.05 USD / 5.00 Bs.S).
    public const string DailyClosureToleranceUsd = "DailyClosureToleranceUsd";
    public const string DailyClosureToleranceBsS = "DailyClosureToleranceBsS";

    // 8.184-T1 (S1): políticas globales de precios y redondeo. Storage: enum por NOMBRE
    // (Enum.TryParse + Enum.IsDefined) y bool ("True"/"False"); el lector resuelve defaults
    // ExactMath / ExactMath / true cuando la clave falta o es ilegible.
    public static class Pricing
    {
        public const string DefaultUsdRoundingRule = "Pricing.DefaultUsdRoundingRule";
        public const string DefaultCashBsRoundingRule = "Pricing.DefaultCashBsRoundingRule";
        public const string DefaultEnforceMinimumMarginFloor = "Pricing.DefaultEnforceMinimumMarginFloor";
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

    // Fase 1 (Anticipos y Saldo a Favor): vigencia por defecto en días (0 = sin vencimiento).
    public static class CustomerCredit
    {
        public const string AdvanceExpirationDays = "CustomerCredit.AdvanceExpirationDays";
    }

    // Multi-leg Change (Vuelto): default true when missing/unparseable. When true and the
    // sale's tenders are all local Bs.S, the checkout may auto-deliver physical Bs.S change
    // without explicit ChangeLegs; otherwise explicit ChangeLegs are required.
    public static class Checkout
    {
        public const string AutoBsSChangeEnabled = "Checkout.AutoBsSChangeEnabled";

        // Maximum physical Bs.S cash settlement forgiveness in Bs.S (fixed local amount, never a
        // USD figure multiplied by the rate). Legacy compatibility alias for
        // SaleUnderpaymentToleranceBsS. Default 1.00 Bs.S, range [0.00, 50.00].
        public const string CashBsSSettlementToleranceBsS = "Checkout.CashBsSSettlementToleranceBsS";

        public const string SaleUnderpaymentToleranceBsS = "Checkout.SaleUnderpaymentToleranceBsS";
        public const string SaleOverpaymentToleranceBsS = "Checkout.SaleOverpaymentToleranceBsS";
        public const string ChangeShortfallToleranceBsS = "Checkout.ChangeShortfallToleranceBsS";
        public const string ChangeOverpaymentToleranceBsS = "Checkout.ChangeOverpaymentToleranceBsS";
        public const string ApplySaleTolerancesToElectronicMethods = "Checkout.ApplySaleTolerancesToElectronicMethods";
    }

    // Fase 2 (Devoluciones): plazo máximo en días desde emisión de la factura (0 = sin límite).
    public static class Returns
    {
        public const string ReturnWindowDays = "Returns.ReturnWindowDays";
    }

    // Respaldos automatizados y verificación semanal de restauración (cambios en caliente por Admin).
    public static class Backup
    {
        public const string Enabled = "Backup.Enabled";
        public const string Directory = "Backup.Directory";
        public const string IntervalHours = "Backup.IntervalHours";
        public const string PreferredLocalTime = "Backup.PreferredLocalTime";
        public const string RetentionDays = "Backup.RetentionDays";
        public const string WeeklyVerifyDayOfWeek = "Backup.WeeklyVerifyDayOfWeek";
        public const string WeeklyVerifyLocalTime = "Backup.WeeklyVerifyLocalTime";
    }
}
