using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Core.Entities;

namespace Sales.Module.Entities;

/// <summary>
/// Asiento inmutable del libro mayor (ledger) de saldo a favor por cliente, lote y bolsillo.
/// Cada crédito o débito conserva el saldo del bolsillo antes y después, la tasa aplicada y la
/// trazabilidad completa hacia venta, abono CxC, caja y usuario autorizador.
/// </summary>
public class CustomerCreditMovement
{
    public int Id { get; set; }

    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }

    public int LotId { get; set; }
    public CustomerCreditLot? Lot { get; set; }

    [Required]
    [MaxLength(10)]
    public string Currency { get; set; } = "VES";

    public CustomerCreditMovementType MovementType { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal AmountSigned { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal BalanceBefore { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal BalanceAfter { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal ExchangeRateApplied { get; set; }

    public int? RelatedSaleId { get; set; }
    public Sale? RelatedSale { get; set; }

    public int? RelatedReceivablePaymentId { get; set; }
    public ReceivablePayment? RelatedReceivablePayment { get; set; }

    public int? CashShiftId { get; set; }
    public CashDrawerSession? CashShift { get; set; }

    public int? CashTransactionId { get; set; }
    public CashTransaction? CashTransaction { get; set; }

    public int UserId { get; set; }
    public User? User { get; set; }

    public int? AuthorizedByAdminId { get; set; }
    public User? AuthorizedByAdmin { get; set; }

    [MaxLength(500)]
    public string? Reason { get; set; }

    public int? ReversedMovementId { get; set; }
    public CustomerCreditMovement? ReversedMovement { get; set; }

    [MaxLength(100)]
    public string? IdempotencyKey { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
