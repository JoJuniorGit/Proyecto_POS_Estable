using Core.Entities;

namespace Desktop.Client.ViewModels;

/// <summary>Opción de motivo estandarizado para el ajuste manual de stock.</summary>
public sealed record StockMovementReasonOption(StockMovementReason? Value, string Label);

/// <summary>Etiquetas en español de la clasificación de movimientos de inventario.</summary>
public static class StockMovementLabels
{
    public static string Reason(StockMovementReason? reason) => reason switch
    {
        StockMovementReason.Sale => "Venta",
        StockMovementReason.PurchaseEntry => "Entrada por Compra",
        StockMovementReason.Damage => "Merma/Daño",
        StockMovementReason.Expiry => "Vencimiento",
        StockMovementReason.PhysicalCountCorrection => "Corrección de Conteo Físico",
        StockMovementReason.Return => "Devolución",
        StockMovementReason.InitialLoad => "Carga inicial",
        StockMovementReason.ImportAdjustment => "Ajuste de Importación",
        StockMovementReason.CreditDebt => "Deuda CxC",
        _ => "Sin clasificar"
    };
}
