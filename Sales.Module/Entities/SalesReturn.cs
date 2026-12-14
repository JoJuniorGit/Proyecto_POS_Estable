using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Core.DTOs;
using Core.Entities;

namespace Sales.Module.Entities;

/// <summary>
/// Fase 2 (Devoluciones): cabecera inmutable de devolución de factura, cambio por mercancía y
/// emisión de nota de crédito en bolsillo local VES (cero reembolso físico en caja).
/// </summary>
public class SalesReturn
{
    public int Id { get; set; }

    [Required]
    [MaxLength(30)]
    public string ReturnNumber { get; set; } = string.Empty;

    public int OriginalOrderId { get; set; }
    public Sale OriginalOrder { get; set; } = null!;

    public int? CustomerId { get; set; }
    public Customer? Customer { get; set; }

    [MaxLength(150)]
    public string? CustomerName { get; set; }

    [MaxLength(20)]
    public string? CustomerCedula { get; set; }

    public SalesReturnResolutionType ResolutionType { get; set; }

    public int? ExchangeOrderId { get; set; }
    public Sale? ExchangeOrder { get; set; }

    public int? ReceivableId { get; set; }
    public Receivable? Receivable { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal TotalReturnedBsS { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal TotalReturnedUsd { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal OriginalExchangeRate { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal CxcDebtReducedUsd { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal ExchangeAppliedBsS { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal CreditNoteGeneratedBsS { get; set; }

    public int? CreditLotId { get; set; }
    public CustomerCreditLot? CreditLot { get; set; }

    public SalesReturnReasonCategory ReasonCategory { get; set; }

    [MaxLength(500)]
    public string? Notes { get; set; }

    public int? CreatedByUserId { get; set; }
    public User? CreatedByUser { get; set; }

    public int? AuthorizedByUserId { get; set; }
    public User? AuthorizedByUser { get; set; }

    public int? CashShiftId { get; set; }
    public CashDrawerSession? CashShift { get; set; }

    // Money Refund Wave 1: payout snapshot for resolution 3 (physical cash or electronic
    // transfer). Null/zero on non-refund resolutions and on pre-Wave-1 rows the migration
    // could not match to a drawer movement.
    public int? RefundPayoutMethodId { get; set; }
    public PaymentMethod? RefundPayoutMethod { get; set; }

    [MaxLength(80)]
    public string? RefundPayoutMethodName { get; set; }

    [MaxLength(10)]
    public string? RefundCurrencyCode { get; set; }

    [MaxLength(100)]
    public string? RefundReferenceNumber { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal RefundedUsd { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal RefundedLocal { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal? RefundRate { get; set; }

    public bool? RefundIsPhysicalCash { get; set; }

    public int? RefundCashTransactionId { get; set; }
    public CashTransaction? RefundCashTransaction { get; set; }

    [MaxLength(100)]
    public string? IdempotencyKey { get; set; }

    [MaxLength(3)]
    public string PrimaryCurrencyCode { get; set; } = "USD";

    [MaxLength(3)]
    public string? SecondaryCurrencyCode { get; set; } = "VES";

    [MaxLength(16)]
    public string MonetaryMode { get; set; } = "Dual";

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<SalesReturnItem> Items { get; set; } = new();
}
