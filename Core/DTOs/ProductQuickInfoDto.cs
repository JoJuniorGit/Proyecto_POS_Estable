using Core.Helpers;

namespace Core.DTOs;

public class ProductQuickInfoDto
{
    public int Id { get; set; }
    public string SKU { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal PriceUSD { get; set; }
    public decimal PriceRetailUSD { get; set; }
    public decimal PriceWholesaleUSD { get; set; }
    public decimal PriceBsS { get; set; } // The "tagged" price in local currency
    public bool HasWholesale { get; set; }
    public bool IsFractional { get; set; }
    public Core.Entities.UnitOfMeasureType UnitOfMeasure { get; set; } = Core.Entities.UnitOfMeasureType.Und;
    public decimal MinWholesaleQuantity { get; set; } = 6.000m;
    public decimal StockQuantity { get; set; }
    public bool IsCashAdvance { get; set; }
    public bool IsActive { get; set; }
    public decimal ProfitPercentage { get; set; }
    // Lote 21 (S12): las reservas legacy se retiraron; "disponible" es el stock real.
    public decimal AvailableQuantity => StockQuantity;

    // Parent/Group and Variant Properties
    public int? ParentProductId { get; set; }
    public bool ParentIsStockShared { get; set; }
    public bool IsGroupHeader { get; set; }
    public bool IsStockShared { get; set; }
    public bool HasIndependentPricing { get; set; }
    public decimal ConversionFactor { get; set; } = 1.0000m;
    public int VariantCount { get; set; }
    public decimal ConsolidatedStock { get; set; }

    // 8.185-T2 (S1/S2/S6): regla de efectivo RESUELTA por el servidor (override del artículo ??
    // default global de Pricing). No sensible (no expone costo/margen) y sobrevive al masking de Cashier.
    public RoundingRuleType? RoundingRuleCashBs { get; set; }

    // 8.186-T1 (S1/S3): precios efectivos Bs.S proyectados server-side con el motor único; Mayor = 0
    // cuando !HasWholesale o PriceWholesaleUSD <= 0. No sensibles: sobreviven al masking de Cashier.
    public decimal EffectivePriceBsS { get; set; }
    public decimal EffectiveWholesalePriceBsS { get; set; }

    // 8.143: convención es-VE determinista del producto (MoneyFormat), independiente de la cultura del SO.
    public string DisplayPriceBsS => (IsGroupHeader && HasIndependentPricing) ? "Precios indiv." : MoneyFormat.N2(PriceBsS);
    public string DisplayPriceUSD => (IsGroupHeader && HasIndependentPricing) ? "Precios indiv." : $"${MoneyFormat.N2(PriceUSD)}";
}
