using System;
using System.Collections.Generic;
using Core.DTOs;
using Desktop.Client.Services;

namespace Desktop.Client.Messages;

/// <summary>
/// Contexto activo de Cambio por Mercancía iniciado desde una devolución:
/// la PosView y CheckoutViewModel aplican este crédito devuelto como base inmutable.
/// </summary>
public sealed class PendingExchangeContext
{
    public required int OriginalSaleId { get; init; }
    public int? OriginalInvoiceNumber { get; init; }
    public int? CustomerId { get; init; }
    public string CustomerName { get; init; } = string.Empty;
    public string CustomerCedula { get; init; } = string.Empty;
    public bool IsGeneralCustomer { get; init; }
    public int? ReassignCustomerId { get; init; }
    public SalesReturnReasonCategory ReasonCategory { get; init; }
    public string? Notes { get; init; }
    public required List<SalesReturnLineRequest> ReturnItems { get; init; }
    public decimal AvailableCreditBsS { get; init; }
    public decimal OriginalExchangeRate { get; init; }
    public decimal TotalReturnedBsS { get; init; }
    public decimal CxcDebtReducedUsd { get; init; }
    public bool IsDual { get; init; } = true;
    public string LocalCurrencySymbol { get; init; } = "Bs.S";
    public SalesReturnClaimClientContext? ClaimContext { get; init; }

    public string InvoiceLabel => OriginalInvoiceNumber.HasValue
        ? $"Factura N° {OriginalInvoiceNumber.Value:D6}"
        : $"Venta #{OriginalSaleId}";
}

/// <summary>Solicita a MainViewModel navegar al POS y activar Modo Cambio por Mercancía.</summary>
public sealed record StartMerchandiseExchangeMessage(PendingExchangeContext Context);

/// <summary>Notifica que se completó una devolución (nota de crédito o cambio) para refrescar vistas.</summary>
public sealed record SalesReturnCompletedMessage(SalesReturnResultDto Result);
