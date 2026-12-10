using System.Collections.Generic;
using Core.Entities;

namespace Desktop.Client.Services;

/// <summary>
/// Contract between variant management and the product editor when creating a variant. Carries
/// the parent's identity, categories and inherited configuration so the editor never has to
/// re-query the parent; every field is a read-only snapshot taken when the dialog opens.
/// </summary>
public sealed class VariantCreationContext
{
    public int ParentProductId { get; init; }
    public string ParentName { get; init; } = string.Empty;
    public string ParentSku { get; init; } = string.Empty;

    public IReadOnlyList<int> CategoryIds { get; init; } = new List<int>();
    public string CategoryDisplay { get; init; } = "Sin categoría";

    public bool IsFractional { get; init; }
    public UnitOfMeasureType Unit { get; init; } = UnitOfMeasureType.Und;

    public bool InheritPrices { get; init; }
    public bool ShareStock { get; init; }

    public decimal ParentCost { get; init; }
    public decimal ParentRetailPrice { get; init; }
    public decimal ParentWholesalePrice { get; init; }
    public decimal ParentRetailMargin { get; init; }
    public decimal ParentWholesaleMargin { get; init; }

    public bool ParentHasWholesale { get; init; }
    public decimal ParentMinWholesaleQuantity { get; init; } = 6m;
    public decimal ParentLowStockThreshold { get; init; }
}
