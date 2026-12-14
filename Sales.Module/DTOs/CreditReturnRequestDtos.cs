using System;
using Sales.Module.Entities;

namespace Sales.Module.DTOs;

/// <summary>
/// T3b2 (F2b, S7): solicitud de anulación de una venta a crédito SIN abonos. La anulación simple
/// solo procede cuando el saldo vigente es igual al original (cero movimientos de cartera).
/// </summary>
public class CreditCancelRequest
{
    /// <summary>Motivo de la anulación (máximo 500 caracteres).</summary>
    public string? Reason { get; set; }
}

/// <summary>Resultado de la anulación sin abonos: obligación anulada, cupo restituido y venta cancelada.</summary>
public class CreditCancelResultDto
{
    public int SaleId { get; set; }
    public int ReceivableId { get; set; }
    public int CustomerId { get; set; }

    /// <summary>Monto original de la obligación anulada (USD 4dp).</summary>
    public decimal CancelledOriginalUSD { get; set; }

    public ReceivableStatus Status { get; set; }
    public SaleStatus SaleStatus { get; set; }
    public DateTime CancelledAtUtc { get; set; }
    public string? Reason { get; set; }
}
