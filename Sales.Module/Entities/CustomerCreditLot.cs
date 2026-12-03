using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Core.Entities;

namespace Sales.Module.Entities;

/// <summary>
/// Lote individual de saldo a favor en uno de los bolsillos monetarios del cliente (VES o USD).
/// Diseñado con <see cref="OriginType"/> desacoplado para soportar anticipos (Fase 1) y
/// futuras notas de crédito por devoluciones (Fase 2).
/// </summary>
public class CustomerCreditLot
{
    public int Id { get; set; }

    [Required]
    [MaxLength(30)]
    public string ReceiptNumber { get; set; } = string.Empty;

    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }

    /// <summary>Código ISO del bolsillo: VES (moneda local / Bs.S) o USD.</summary>
    [Required]
    [MaxLength(10)]
    public string Currency { get; set; } = "VES";

    public CustomerCreditOriginType OriginType { get; set; } = CustomerCreditOriginType.CashAdvance;

    public int? OriginReferenceId { get; set; }

    public int? PaymentMethodId { get; set; }
    public PaymentMethod? PaymentMethod { get; set; }

    [MaxLength(100)]
    public string? PaymentReference { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal ExchangeRateAtCreation { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal OriginalAmount { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal RemainingAmount { get; set; }

    public CustomerCreditLotStatus Status { get; set; } = CustomerCreditLotStatus.Active;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? ExpiresAtUtc { get; set; }

    public int CreatedByUserId { get; set; }
    public User? CreatedByUser { get; set; }

    public int? CashShiftId { get; set; }
    public CashDrawerSession? CashShift { get; set; }

    public int? CashTransactionId { get; set; }
    public CashTransaction? CashTransaction { get; set; }

    [MaxLength(500)]
    public string? Notes { get; set; }

    [MaxLength(100)]
    public string? IdempotencyKey { get; set; }

    public DateTime? VoidedAtUtc { get; set; }

    public int? VoidedByUserId { get; set; }
    public User? VoidedByUser { get; set; }

    public int? VoidAuthorizedByUserId { get; set; }
    public User? VoidAuthorizedByUser { get; set; }

    [MaxLength(500)]
    public string? VoidReason { get; set; }

    public int? VoidCashShiftId { get; set; }
    public CashDrawerSession? VoidCashShift { get; set; }

    public int? VoidCashTransactionId { get; set; }
    public CashTransaction? VoidCashTransaction { get; set; }

    public List<CustomerCreditMovement> Movements { get; set; } = new();
}
