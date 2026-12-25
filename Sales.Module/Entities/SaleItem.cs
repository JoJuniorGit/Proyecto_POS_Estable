using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Sales.Module.Entities;

/// <summary>
/// Naturaleza de una linea de venta: producto inventariable, concepto de deuda CxC (sin stock)
/// o cobro de una cuenta por cobrar agregado como linea cobrable del carrito.
/// </summary>
public enum SaleItemKind
{
    Product = 0,
    Concept = 1,
    ReceivableCollection = 2
}

public class SaleItem
{
    public int Id { get; set; }

    public int SaleId { get; set; }
    public Sale Sale { get; set; } = null!;

    [Column(TypeName = "decimal(18,3)")]
    public decimal Quantity { get; set; }

    public decimal DeliveredQuantity { get; set; }

    // Financial Snapshot
    [Column(TypeName = "decimal(18,4)")]
    public decimal UnitPrice { get; set; }
    [Column(TypeName = "decimal(18,4)")]
    public decimal Subtotal { get; set; } // Quantity * UnitPrice

    [Column(TypeName = "decimal(18,4)")]
    public decimal UnitPriceBsS { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal SubtotalBsS { get; set; }

    // Snapshot del costo unitario del catalogo al momento de la venta (COGS historico, Paso 14
    // de docs/Ideas.txt). Nullable a proposito: NULL = costo desconocido (lineas anteriores a
    // 8.142), nunca 0, para no fabricar margen del 100% sobre el historico.
    [Column(TypeName = "decimal(18,2)")]
    public decimal? UnitCostUSD { get; set; }

    // Paso 14 (S4): snapshot del costo unitario en la moneda del regimen/transaccion. Permite
    // calcular el CMV de ventas Single/Dual sin consultar tasas ni costos fuera de la venta.
    [Column(TypeName = "decimal(18,4)")]
    public decimal? UnitCostLocal { get; set; }

    // 8.185-T2 (S5/S8): regla de efectivo RESUELTA al agregar la línea (override del producto ??
    // default global de Pricing) y persistida por NOMBRE como snapshot de política. Null = línea
    // previa a 8.185 sin política registrada (conserva el techo canónico 8.104 al recalcular).
    public Core.DTOs.RoundingRuleType? RoundingRuleCashBs { get; set; }

    public int ProductId { get; set; }

    // 8.254: tipo de linea. Las lineas Concept (deuda manual) y ReceivableCollection (cobro de
    // deuda en carrito) no tocan inventario ni se fusionan con lineas de producto.
    public SaleItemKind Kind { get; set; } = SaleItemKind.Product;

    // 8.254: obligacion imputada por una linea ReceivableCollection (null en lineas de producto).
    public int? ReceivableId { get; set; }
    public Receivable? Receivable { get; set; }

    [Required]
    public string ProductName { get; set; } = string.Empty;

    [NotMapped]
    public bool IsWholesaleApplied { get; set; }

    public bool IsCustomPrice { get; set; } = false;

    [NotMapped]
    public bool IsFractional { get; set; }

    [NotMapped]
    public Core.Entities.UnitOfMeasureType UnitOfMeasure { get; set; } = Core.Entities.UnitOfMeasureType.Und;
}
