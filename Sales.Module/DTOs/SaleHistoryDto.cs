using System;
using System.Collections.Generic;

namespace Sales.Module.DTOs;

public class SaleHistoryDto
{
    public int Id { get; set; }
    public int? InvoiceNumber { get; set; }
    public DateTime Date { get; set; }

    /// <summary>
    /// Handoff 03: identidad interna de sync (no fiscal). Permite reconocer una venta offline
    /// sin depender del consecutivo de factura, que puede estar apagado.
    /// </summary>
    public Guid SyncId { get; set; }

    /// <summary>
    /// Día de negocio local al que pertenece la venta. Es la fecha que usa el historial y la
    /// búsqueda por rango; puede diferir de <see cref="Date"/> cuando la venta ocurrió después
    /// del corte de cierre.
    /// </summary>
    public DateOnly BusinessDay { get; set; }
    public DateTime DateLocal => Date.Kind == DateTimeKind.Utc
        ? Core.Helpers.TimeZoneHelper.ToVenezuelaTime(Date)
        : Date;
    public decimal TotalUSD { get; set; }
    public decimal AppliedRate { get; set; }
    public decimal TotalBsS { get; set; }

    /// <summary>
    /// Sincronizacion USD efectivo (ANEXO XIII): inverso del Bs.S EFECTIVO a la tasa anclada
    /// (monto realmente transado, incluye la sobre-ganancia del redondeo). Se serializa a los
    /// clientes (web usa este valor y deriva local como respaldo); no reemplaza a TotalUSD.
    /// </summary>
    public decimal EffectiveTotalUSD => TotalBsS <= 0m || AppliedRate <= 0m
        ? TotalUSD
        : Math.Round(TotalBsS / AppliedRate, 4, MidpointRounding.AwayFromZero);
    public string Status { get; set; } = string.Empty;
    public decimal FinalPaidAmountBsS { get; set; }
    public int? CashierId { get; set; }
    public string CashierName { get; set; } = "Usuario Desconocido";
    public string? CustomerName { get; set; }
    public string? CustomerCedula { get; set; }
    public string DeliveryStatus { get; set; } = "Delivered";
    public DateTime? PickupDate { get; set; }
    public List<SaleItemHistoryDto> Items { get; set; } = new();
    public List<PaymentDetailDto> Payments { get; set; } = new();
}

public class PaymentDetailDto
{
    public string MethodName { get; set; } = string.Empty;
    public decimal AmountBsS { get; set; }
    public string? Reference { get; set; }
}

public class SaleItemHistoryDto
{
    public int Id { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal UnitPriceBsS { get; set; }
    public decimal SubtotalBsS { get; set; }
    public bool IsCustomPrice { get; set; }
}
