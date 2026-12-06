using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Sales.Module.Entities;

/// <summary>
/// Fase 2 (Devoluciones): detalle por línea devuelta desglosando reingreso en buen estado,
/// merma (asiento doble en Kardex) y liberación de unidades aún en custodia.
/// </summary>
public class SalesReturnItem
{
    public int Id { get; set; }

    public int SalesReturnId { get; set; }
    public SalesReturn SalesReturn { get; set; } = null!;

    public int OriginalOrderItemId { get; set; }
    public SaleItem OriginalOrderItem { get; set; } = null!;

    public int ProductId { get; set; }

    [Required]
    [MaxLength(250)]
    public string ProductName { get; set; } = string.Empty;

    [Column(TypeName = "decimal(18,4)")]
    public decimal GoodConditionQty { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal DamagedMermaQty { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal CustodyReleasedQty { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal OriginalUnitPriceBsS { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal OriginalUnitPriceUsd { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal? UnitCostAtSale { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal? UnitCostLocalAtSale { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal LineTotalBsS { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal LineTotalUsd { get; set; }

    public int? KardexReturnMovementId { get; set; }
    public int? KardexMermaMovementId { get; set; }
}
