using System;
using System.Collections.Generic;

namespace Core.DTOs;

/// <summary>Claves estables de las tres listas de la Auditoría de ventas por medio de pago.</summary>
public static class SalesAuditPaymentGroupKeys
{
    public const string Punto = "punto";
    public const string Biopago = "biopago";
    public const string TransferenciaPagoMovil = "transferencia-pago-movil";
}

/// <summary>Categoría de revisión a la que pertenece un medio de pago.</summary>
public enum SalesAuditPaymentCategory
{
    Punto = 0,
    Biopago = 1,
    TransferenciaPagoMovil = 2
}

/// <summary>Cierre de caja cerrado que puede seleccionarse en la Auditoría.</summary>
public sealed class SalesAuditClosureDto
{
    public int Id { get; set; }
    public DateOnly BusinessDay { get; set; }
    public DateTime ClosedAtUtc { get; set; }
    public string CashierName { get; set; } = string.Empty;
}

/// <summary>Pago de una venta de la caja cerrada, listo para conciliar contra el banco o el punto.</summary>
public sealed class SalesAuditPaymentRowDto
{
    public int SaleId { get; set; }
    public int? InvoiceNumber { get; set; }
    public DateTime PaymentDateUtc { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string PaymentMethodName { get; set; } = string.Empty;
    public string? ReferenceNumber { get; set; }
    public decimal AmountUsd { get; set; }
    public decimal AmountBsS { get; set; }
    public string CurrencyCode { get; set; } = string.Empty;
    public bool IsCashAdvance { get; set; }
}

/// <summary>Una de las tres listas: Punto, Biopago o Transferencia / Pago Móvil.</summary>
public sealed class SalesAuditGroupDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int Count { get; set; }
    public decimal TotalAmountUsd { get; set; }
    public decimal TotalAmountBsS { get; set; }
    public IReadOnlyList<SalesAuditPaymentRowDto> Items { get; set; } = Array.Empty<SalesAuditPaymentRowDto>();
}

/// <summary>Respuesta única de la Auditoría: cajas cerradas, caja seleccionada y sus tres listas.</summary>
public sealed class SalesAuditResponseDto
{
    public IReadOnlyList<SalesAuditClosureDto> Closures { get; set; } = Array.Empty<SalesAuditClosureDto>();
    public SalesAuditClosureDto? SelectedClosure { get; set; }
    public IReadOnlyList<SalesAuditGroupDto> Groups { get; set; } = Array.Empty<SalesAuditGroupDto>();
}
