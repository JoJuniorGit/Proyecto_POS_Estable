using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Core.Entities;

namespace Core.DTOs;

public sealed class CustomerCreditFilterDto
{
    public string? Search { get; set; }

    /// <summary>WithActiveBalance | All | ExpiringSoon | Expired | Voided</summary>
    public string Status { get; set; } = "WithActiveBalance";

    /// <summary>All | VES | USD (acepta también Bs.S).</summary>
    public string? Currency { get; set; }

    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}

public sealed class CustomerCreditKpiDto
{
    public decimal TotalLocalActive { get; set; }
    public decimal TotalUsdActive { get; set; }
    public int CustomersWithBalanceCount { get; set; }
    public int ExpiringSoonCount { get; set; }
    public decimal ExpiringSoonLocal { get; set; }
    public decimal ExpiringSoonUsd { get; set; }
    public int AdvanceExpirationDays { get; set; }
    public bool IsDual { get; set; }
    public string LocalCurrencyCode { get; set; } = "VES";
    public string LocalCurrencySymbol { get; set; } = "Bs.S";
    public string PrimaryCurrencyCode { get; set; } = "USD";
    public string PrimaryCurrencySymbol { get; set; } = "$";
}

public sealed class CustomerCreditSummaryItemDto
{
    public int CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CedulaOrRif { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public decimal BalanceLocal { get; set; }
    public decimal BalanceUsd { get; set; }
    public DateTime? LastMovementAtUtc { get; set; }
    public DateTime? NextExpirationAtUtc { get; set; }
    public bool HasExpiringSoon { get; set; }
    public bool HasExpiredLots { get; set; }
    public bool HasVoidedLots { get; set; }
    public int ActiveLotCount { get; set; }
    public string StatusLabel { get; set; } = "Activo";
}

public sealed class CustomerCreditSummaryListDto
{
    public List<CustomerCreditSummaryItemDto> Items { get; set; } = new();
    public int TotalCount { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public CustomerCreditKpiDto Kpis { get; set; } = new();
}

public sealed class CustomerCreditBalancesDto
{
    public int CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CedulaOrRif { get; set; } = string.Empty;
    public bool IsEligible { get; set; }
    public bool IsDual { get; set; }
    public string LocalCurrencyCode { get; set; } = "VES";
    public string LocalCurrencySymbol { get; set; } = "Bs.S";
    public string PrimaryCurrencyCode { get; set; } = "USD";
    public string PrimaryCurrencySymbol { get; set; } = "$";
    public decimal BalanceLocal { get; set; }
    public decimal BalanceUsd { get; set; }
    public DateTime? NextExpirationLocalUtc { get; set; }
    public DateTime? NextExpirationUsdUtc { get; set; }
    public int AdvanceExpirationDays { get; set; }
}

public sealed class CustomerCreditLotDto
{
    public int Id { get; set; }
    public string ReceiptNumber { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public string Currency { get; set; } = "VES";
    public string CurrencyDisplay { get; set; } = "Bs.S";
    public CustomerCreditOriginType OriginType { get; set; }
    public string OriginLabel { get; set; } = "Anticipo";
    public int? OriginReferenceId { get; set; }
    public int? PaymentMethodId { get; set; }
    public string? PaymentMethodName { get; set; }
    public string? PaymentReference { get; set; }
    public decimal ExchangeRateAtCreation { get; set; }
    public decimal OriginalAmount { get; set; }
    public decimal RemainingAmount { get; set; }
    public CustomerCreditLotStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public bool IsExpiringSoon { get; set; }
    public int CreatedByUserId { get; set; }
    public string CreatedByUserName { get; set; } = string.Empty;
    public int? CashShiftId { get; set; }
    public string? Notes { get; set; }
    public bool CanVoid { get; set; }
    public DateTime? VoidedAtUtc { get; set; }
    public string? VoidedByUserName { get; set; }
    public string? VoidReason { get; set; }
}

public sealed class CustomerCreditMovementDto
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public int LotId { get; set; }
    public string ReceiptNumber { get; set; } = string.Empty;
    public string Currency { get; set; } = "VES";
    public string CurrencyDisplay { get; set; } = "Bs.S";
    public CustomerCreditMovementType MovementType { get; set; }
    public string MovementLabel { get; set; } = string.Empty;
    public decimal AmountSigned { get; set; }
    public decimal BalanceBefore { get; set; }
    public decimal BalanceAfter { get; set; }
    public decimal ExchangeRateApplied { get; set; }
    public int? RelatedSaleId { get; set; }
    public int? RelatedInvoiceNumber { get; set; }
    public int? RelatedReceivablePaymentId { get; set; }
    public int? CashShiftId { get; set; }
    public int UserId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public int? AuthorizedByAdminId { get; set; }
    public string? AuthorizedByAdminName { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class CustomerCreditDetailDto
{
    public int CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CedulaOrRif { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public bool IsDual { get; set; }
    public string LocalCurrencyCode { get; set; } = "VES";
    public string LocalCurrencySymbol { get; set; } = "Bs.S";
    public string PrimaryCurrencyCode { get; set; } = "USD";
    public string PrimaryCurrencySymbol { get; set; } = "$";
    public decimal BalanceLocal { get; set; }
    public decimal BalanceUsd { get; set; }
    public int AdvanceExpirationDays { get; set; }
    public List<CustomerCreditLotDto> Lots { get; set; } = new();
    public int LotsTotalCount { get; set; }
    public int LotsPage { get; set; } = 1;
    public int LotsPageSize { get; set; } = 100;
    public List<CustomerCreditMovementDto> Movements { get; set; } = new();
    public int MovementsTotalCount { get; set; }
    public int MovementsPage { get; set; } = 1;
    public int MovementsPageSize { get; set; } = 100;
}

public sealed class RegisterCustomerAdvanceRequest
{
    public int CustomerId { get; set; }
    public int PaymentMethodId { get; set; }

    [Range(0.01, 999_999_999.99, ErrorMessage = "El monto del anticipo debe ser mayor a cero.")]
    public decimal Amount { get; set; }

    [MaxLength(100)]
    public string? PaymentReference { get; set; }

    [MaxLength(500)]
    public string? Notes { get; set; }

    [MaxLength(100)]
    public string? IdempotencyKey { get; set; }
}

public sealed class RegisterCustomerAdvanceResultDto
{
    public CustomerCreditLotDto Lot { get; set; } = new();
    public decimal BalanceBeforePocket { get; set; }
    public decimal BalanceAfterPocket { get; set; }
    public int? CashTransactionId { get; set; }
    public bool IsReplay { get; set; }
}

public sealed class VoidCustomerAdvanceRequest
{
    [Required(ErrorMessage = "El motivo de anulación es obligatorio.")]
    [MinLength(5, ErrorMessage = "El motivo debe tener al menos 5 caracteres.")]
    [MaxLength(500)]
    public string Reason { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? IdempotencyKey { get; set; }
}

public sealed class VoidCustomerAdvanceResultDto
{
    public CustomerCreditLotDto Lot { get; set; } = new();
    public decimal BalanceAfterPocket { get; set; }
    public bool RevertedInOriginalShift { get; set; }
    public int? CashTransactionId { get; set; }
    public bool IsReplay { get; set; }
}

public sealed class RefundCustomerAdvanceRequest
{
    /// <summary>VES/Bs.S o USD.</summary>
    [Required]
    [MaxLength(10)]
    public string Currency { get; set; } = string.Empty;

    [Range(0.01, 999_999_999.99, ErrorMessage = "El monto a retirar debe ser mayor a cero.")]
    public decimal Amount { get; set; }

    /// <summary>Opcional: método físico de efectivo exacto de la gaveta en esa moneda.</summary>
    public int? DispensedCashPaymentMethodId { get; set; }

    /// <summary>Opcional: referencia del método de pago; obligatoria cuando el método tiene RequiresReference=true.</summary>
    [MaxLength(100)]
    public string? ReferenceNumber { get; set; }

    [Required(ErrorMessage = "El motivo del retiro es obligatorio.")]
    [MinLength(5, ErrorMessage = "El motivo debe tener al menos 5 caracteres.")]
    [MaxLength(500)]
    public string Reason { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? IdempotencyKey { get; set; }
}

public sealed class RefundCustomerAdvanceResultDto
{
    public int CustomerId { get; set; }
    public string Currency { get; set; } = "VES";
    public string CurrencyDisplay { get; set; } = "Bs.S";
    public decimal RefundedAmount { get; set; }
    public decimal BalanceBeforePocket { get; set; }
    public decimal BalanceAfterPocket { get; set; }
    public int CashTransactionId { get; set; }
    public int CashShiftId { get; set; }
    public int AuthorizedByAdminId { get; set; }
    public string AuthorizedByAdminName { get; set; } = string.Empty;
    public List<int> AffectedLotIds { get; set; } = new();
    public bool IsReplay { get; set; }
}

public sealed class AdvanceExpirationSettingDto
{
    [Range(0, 3650, ErrorMessage = "La vigencia de anticipos debe estar entre 0 y 3650 días.")]
    public int Days { get; set; }
}

public sealed class CustomerAdvanceTicketDto
{
    public int LotId { get; set; }
    public string ReceiptNumber { get; set; } = string.Empty;
    public string BusinessName { get; set; } = string.Empty;
    public string BusinessRif { get; set; } = string.Empty;
    public string BusinessAddress { get; set; } = string.Empty;
    public string BusinessPhone { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public string CreatedAtLocalFormatted { get; set; } = string.Empty;
    public string CashierName { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerCedulaOrRif { get; set; } = string.Empty;
    public string PaymentMethodName { get; set; } = string.Empty;
    public string? PaymentReference { get; set; }
    public string Currency { get; set; } = "VES";
    public string CurrencySymbol { get; set; } = "Bs.S";
    public decimal AmountReceived { get; set; }
    public decimal BalanceBefore { get; set; }
    public decimal BalanceAfter { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public string ExpirationLabel { get; set; } = "Sin vencimiento";
    public string StatusLabel { get; set; } = "Activo";
    public string LegalNotice { get; set; } = "Este documento acredita saldo a favor para consumos futuros; no constituye factura fiscal.";
    public List<string> ThermalLines { get; set; } = new();
}
