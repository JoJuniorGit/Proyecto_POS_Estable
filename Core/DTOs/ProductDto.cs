namespace Core.DTOs;

public class ProductDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string SKU { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal PriceUSD { get; set; }
    public decimal PriceRetailUSD { get; set; }
    public decimal PriceWholesaleUSD { get; set; }
    public decimal CostPriceUSD { get; set; }
    public decimal ProfitMarginRetail { get; set; }
    public decimal ProfitMarginWholesale { get; set; }
    public decimal? UnitsPerPackage { get; set; }
    public decimal MinWholesaleQuantity { get; set; } = 6.000m;
    public bool HasWholesale { get; set; } = false;
    public bool IsFractional { get; set; } = false;
    public Core.Entities.UnitOfMeasureType UnitOfMeasure { get; set; } = Core.Entities.UnitOfMeasureType.Und;
    public string UnitOfMeasureStr => UnitOfMeasure.ToString();
    public decimal PriceBsS { get; set; }
    public decimal Cost { get; set; }
    public decimal StockQuantity { get; set; }
    public decimal ProfitPercentage { get; set; }
    public decimal LowStockThreshold { get; set; }
    public bool IsCashAdvance { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsDeleted { get; set; } = false;
    public decimal ReservedQuantity { get; set; }
    public decimal AvailableQuantity => StockQuantity - ReservedQuantity;

    // Parent/Group and Variant Properties
    public int? ParentProductId { get; set; }
    public bool ParentIsStockShared { get; set; }
    public bool IsGroupHeader { get; set; }
    public bool IsStockShared { get; set; }
    public bool HasIndependentPricing { get; set; }
    public decimal ConversionFactor { get; set; } = 1.0000m;
    public string? GroupKey { get; set; }
    public int VariantCount { get; set; }
    public decimal ConsolidatedStock { get; set; }
    public List<ProductDto>? Variants { get; set; }

    // 8.179-T1 (S3): categorías asignadas (id + nombre). Vacío cuando el producto no tiene.
    public IReadOnlyList<CategoryRefDto> Categories { get; set; } = Array.Empty<CategoryRefDto>();

    // 8.184-T2 (S5): reglas de redondeo del artículo; null = hereda la política global de Pricing
    // (el selector del modal las muestra como "Heredar global").
    public RoundingRuleType? RoundingRuleUsd { get; set; }
    public RoundingRuleType? RoundingRuleCashBs { get; set; }

    // 8.186-T1 (S1/S3): precios efectivos Bs.S proyectados server-side con el motor único
    // (PricingRoundingPolicy) — Detal y Mayor — para que web y POS muestren el mismo monto sin
    // duplicar matemática en JS. 0 cuando no hay USD/tasa convertibles o el canal no aplica;
    // los campos canónicos (PriceBsS, reglas crudas) conservan su semántica (aditivo).
    public decimal EffectivePriceBsS { get; set; }
    public decimal EffectiveWholesalePriceBsS { get; set; }
}
