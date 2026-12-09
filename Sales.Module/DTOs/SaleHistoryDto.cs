using System;
using System.Collections.Generic;
using Core.DTOs;

namespace Sales.Module.DTOs;

public class SaleHistoryDto
{
    private DateTime? _dateLocal;

    public int Id { get; set; }
    public int? InvoiceNumber { get; set; }
    public DateTime Date { get; set; }

    /// <summary>
    /// Store-local sale date. Projections set it from the configured time zone; the Venezuela
    /// fallback keeps direct DTO compositions and legacy clients behaving as before.
    /// </summary>
    public DateTime DateLocal
    {
        get => _dateLocal ?? (Date.Kind == DateTimeKind.Utc
            ? Core.Helpers.TimeZoneHelper.ToVenezuelaTime(Date)
            : Date);
        set => _dateLocal = value;
    }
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
    public int SalesReturnsCount { get; set; }
    public decimal TotalReturnedBsS { get; set; }
    public decimal TotalReturnedUsd { get; set; }
    public bool IsFullyReturned { get; set; }
    public bool IsPartiallyReturned => SalesReturnsCount > 0 && !IsFullyReturned;
    public List<SalesReturnSummaryDto> SalesReturns { get; set; } = new();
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
