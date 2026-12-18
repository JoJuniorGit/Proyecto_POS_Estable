using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Core.DTOs;

public enum SalesReturnReasonCategory
{
    DefectiveOrDamaged = 0,
    ProductExchange = 1,
    CustomerPurchaseError = 2,
    BillingError = 3,
    ExpiredProduct = 4,
    Other = 5
}

public enum SalesReturnResolutionType
{
    StoreCredit = 0,
    MerchandiseExchange = 1,
    CxCDebtReductionOnly = 2,
    CxCDebtReductionWithCashRefund = 3
}

public sealed class ReturnableSaleItemDto
{
    public int OriginalOrderItemId { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public bool IsCashAdvance { get; set; }
    public bool IsFractional { get; set; }
    public decimal OriginalQuantity { get; set; }
    public decimal DeliveredQuantity { get; set; }
    public decimal ReturnedFromCustodyQuantity { get; set; }
    public decimal AlreadyReturnedGoodOrMermaQuantity { get; set; }
    public decimal AvailableDeliveredQuantity { get; set; }
    public decimal AvailableCustodyQuantity { get; set; }

    /// <summary>
    /// Alias explícitos del contrato de lectura: cantidades devolvibles por origen. Se mantienen
    /// las propiedades históricas para compatibilidad con clientes ya desplegados.
    /// </summary>
    public decimal DeliveredAvailableQty => AvailableDeliveredQuantity;
    public decimal CustodyAvailableQty => AvailableCustodyQuantity;

    public decimal TotalAvailableToReturnQuantity { get; set; }
    public decimal OriginalUnitPriceBsS { get; set; }
    public decimal OriginalUnitPriceUsd { get; set; }
    public decimal OriginalSubtotalBsS { get; set; }
    public decimal OriginalSubtotalUsd { get; set; }
    public decimal? UnitCostAtSaleUsd { get; set; }
}

public sealed class ReturnableSaleDto
{
    public int SaleId { get; set; }
    public int? InvoiceNumber { get; set; }
    public DateTime IssuedAtUtc { get; set; }
    public int? CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerCedula { get; set; } = string.Empty;
    public bool IsGeneralCustomer { get; set; }
    public bool HasOpenReceivable { get; set; }
    public bool HadCreditReceivable { get; set; }
    public int? ReceivableId { get; set; }
    public decimal OpenDebtUsd { get; set; }
    public decimal OriginalExchangeRate { get; set; }
    public bool IsDual { get; set; }
    public string PrimaryCurrencyCode { get; set; } = "USD";
    public string SecondaryCurrencyCode { get; set; } = "VES";
    public string LocalCurrencySymbol { get; set; } = "Bs.S";
    public int ReturnWindowDays { get; set; }
    public DateTime? ReturnWindowExpiresAtUtc { get; set; }
    public bool IsWithinReturnWindow { get; set; }
    public bool IsEligible { get; set; }
    public string? IneligibilityReason { get; set; }
    public bool CanRefundMoney { get; set; }
    public List<ReturnableSaleItemDto> Items { get; set; } = new();
    public List<SalesReturnSummaryDto> PreviousReturns { get; set; } = new();
}

public sealed class SalesReturnLineRequest
{
    [Range(1, int.MaxValue)]
    public int OriginalOrderItemId { get; set; }

    public decimal GoodConditionQty { get; set; }
    public decimal DamagedMermaQty { get; set; }
    public decimal CustodyReleasedQty { get; set; }
}

public sealed class PreviewSalesReturnRequest
{
    public int? ReassignCustomerId { get; set; }
    public SalesReturnResolutionType ResolutionType { get; set; } = SalesReturnResolutionType.StoreCredit;
    public int? RefundPayoutMethodId { get; set; }

    [MaxLength(100)]
    public string? RefundReferenceNumber { get; set; }

    public List<SalesReturnLineRequest> Items { get; set; } = new();
}

public sealed class ReturnExchangeCartItemRequest
{
    public int ProductId { get; set; }
    public decimal Quantity { get; set; }
    public bool IsCustomPrice { get; set; }
    public decimal? CustomUnitPriceUsd { get; set; }
    public decimal? CustomUnitPriceLocal { get; set; }
    public decimal? CustomUnitPrice { get; set; }
}

public sealed class ReturnExchangePaymentRequest
{
    public int PaymentMethodId { get; set; }
    public decimal Amount { get; set; }
    public decimal AmountLocal { get; set; }
    public string? Reference { get; set; }
    public string? CustomerCreditCurrency { get; set; }
}

public sealed class ReturnExchangeOrderRequest
{
    public string? PriceListType { get; set; }
    public bool IsPendingPickup { get; set; }
    public List<ReturnExchangeCartItemRequest> Items { get; set; } = new();
    public List<ReturnExchangePaymentRequest> Payments { get; set; } = new();
}

public sealed class CreateSalesReturnRequest
{
    public SalesReturnResolutionType ResolutionType { get; set; } = SalesReturnResolutionType.StoreCredit;
    public SalesReturnReasonCategory ReasonCategory { get; set; } = SalesReturnReasonCategory.DefectiveOrDamaged;

    [MaxLength(500)]
    public string? Notes { get; set; }

    public int? ReassignCustomerId { get; set; }
    public int? RefundPayoutMethodId { get; set; }

    [MaxLength(100)]
    public string? RefundReferenceNumber { get; set; }

    public List<SalesReturnLineRequest> Items { get; set; } = new();
    public ReturnExchangeOrderRequest? ExchangeOrder { get; set; }

    [MaxLength(100)]
    public string? IdempotencyKey { get; set; }
}

public sealed class SalesReturnItemDto
{
    public int Id { get; set; }
    public int OriginalOrderItemId { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal GoodConditionQty { get; set; }
    public decimal DamagedMermaQty { get; set; }
    public decimal CustodyReleasedQty { get; set; }
    public decimal TotalReturnedQty { get; set; }
    public decimal OriginalUnitPriceBsS { get; set; }
    public decimal OriginalUnitPriceUsd { get; set; }
    public decimal? UnitCostAtSale { get; set; }
    public decimal LineTotalBsS { get; set; }
    public decimal LineTotalUsd { get; set; }
    public int? KardexReturnMovementId { get; set; }
    public int? KardexMermaMovementId { get; set; }
}

public sealed class SalesReturnPreviewDto
{
    public int OriginalSaleId { get; set; }
    public int? OriginalInvoiceNumber { get; set; }
    public int? EffectiveCustomerId { get; set; }
    public decimal OriginalExchangeRate { get; set; }
    public decimal TotalReturnedBsS { get; set; }
    public decimal TotalReturnedUsd { get; set; }

    /// <summary>Additive cap fields: max amount actually refundable/creditable from net paid.</summary>
    public decimal RefundableCapBsS { get; set; }
    public decimal UnpaidSettlementShortfallBsS { get; set; }

    public decimal OpenDebtBeforeUsd { get; set; }
    public decimal CxcDebtReducedUsd { get; set; }
    public decimal OpenDebtAfterUsd { get; set; }
    public bool ReceivableSettled { get; set; }
    public decimal AvailableCreditBsS { get; set; }
    public decimal AvailableCreditUsd { get; set; }
    public decimal EligibleCashRefundUsd { get; set; }
    public decimal EligibleCashRefundBsS { get; set; }
    public bool CanRefundMoney { get; set; }
    public int? RefundPayoutMethodId { get; set; }
    public string? RefundPayoutMethodName { get; set; }
    public string? RefundCurrencyCode { get; set; }
    public string? RefundReferenceNumber { get; set; }
    public decimal RefundedUsd { get; set; }
    public decimal RefundedLocal { get; set; }
    public bool? RefundIsPhysicalCash { get; set; }
    public decimal TotalGoodConditionUnits { get; set; }
    public decimal TotalDamagedMermaUnits { get; set; }
    public decimal TotalCustodyReleasedUnits { get; set; }
    public bool RequiresRegisteredCustomerForCredit { get; set; }
    public List<SalesReturnItemDto> Lines { get; set; } = new();
}

public sealed class SalesReturnResultDto
{
    public int Id { get; set; }
    public string ReturnNumber { get; set; } = string.Empty;
    public int OriginalOrderId { get; set; }
    public int? OriginalInvoiceNumber { get; set; }
    public int? CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public SalesReturnResolutionType ResolutionType { get; set; }
    public string ResolutionLabel { get; set; } = string.Empty;
    public int? ExchangeOrderId { get; set; }
    public int? ExchangeInvoiceNumber { get; set; }
    public decimal? ExchangeTotalBsS { get; set; }
    public decimal TotalReturnedBsS { get; set; }
    public decimal TotalReturnedUsd { get; set; }

    /// <summary>Additive cap fields: max amount actually refundable/creditable from net paid.</summary>
    public decimal RefundableCapBsS { get; set; }
    public decimal UnpaidSettlementShortfallBsS { get; set; }

    public decimal OriginalExchangeRate { get; set; }
    public decimal CxcDebtReducedUsd { get; set; }
    public decimal OpenDebtAfterUsd { get; set; }
    public decimal CreditNoteGeneratedBsS { get; set; }
    public decimal CashRefundedUsd { get; set; }
    public decimal CashRefundedBsS { get; set; }
    public decimal? CashRefundRate { get; set; }
    public int? CashTransactionId { get; set; }
    public int? RefundPayoutMethodId { get; set; }
    public string? RefundPayoutMethodName { get; set; }
    public string? RefundCurrencyCode { get; set; }
    public string? RefundReferenceNumber { get; set; }
    public decimal RefundedUsd { get; set; }
    public decimal RefundedLocal { get; set; }
    public bool? RefundIsPhysicalCash { get; set; }
    public int? CreditLotId { get; set; }
    public string? CreditLotReceiptNumber { get; set; }
    public decimal? NewCustomerLocalPocketBalance { get; set; }
    public SalesReturnReasonCategory ReasonCategory { get; set; }
    public string ReasonLabel { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public int? CreatedByUserId { get; set; }
    public string CreatedByUserName { get; set; } = string.Empty;
    public int? AuthorizedByUserId { get; set; }
    public string? AuthorizedByUserName { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public bool IsReplay { get; set; }
    public List<SalesReturnItemDto> Items { get; set; } = new();
}

public sealed class SalesReturnSummaryDto
{
    public int Id { get; set; }
    public string ReturnNumber { get; set; } = string.Empty;
    public SalesReturnResolutionType ResolutionType { get; set; }
    public string ResolutionLabel { get; set; } = string.Empty;
    public SalesReturnReasonCategory ReasonCategory { get; set; }
    public string ReasonLabel { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public decimal TotalReturnedBsS { get; set; }
    public decimal TotalReturnedUsd { get; set; }
    public decimal CxcDebtReducedUsd { get; set; }
    public decimal CreditNoteGeneratedBsS { get; set; }
    public int? RefundPayoutMethodId { get; set; }
    public string? RefundPayoutMethodName { get; set; }
    public string? RefundCurrencyCode { get; set; }
    public string? RefundReferenceNumber { get; set; }
    public decimal RefundedUsd { get; set; }
    public decimal RefundedLocal { get; set; }
    public bool? RefundIsPhysicalCash { get; set; }
    public int? ExchangeOrderId { get; set; }
    public int? ExchangeInvoiceNumber { get; set; }
    public string CreatedByUserName { get; set; } = string.Empty;
    public string? AuthorizedByUserName { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public List<SalesReturnItemDto> Items { get; set; } = new();
}

public sealed class SalesReturnTicketDto
{
    public int ReturnId { get; set; }
    public string ReturnNumber { get; set; } = string.Empty;
    public int OriginalOrderId { get; set; }
    public int? OriginalInvoiceNumber { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string CashierName { get; set; } = string.Empty;
    public string? AuthorizerName { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerCedula { get; set; } = string.Empty;
    public string ReasonLabel { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public string ResolutionLabel { get; set; } = string.Empty;
    public int? ExchangeInvoiceNumber { get; set; }
    public decimal? ExchangeTotalBsS { get; set; }
    public decimal? ExchangeAppliedBsS { get; set; }
    public decimal TotalReturnedBsS { get; set; }
    public decimal TotalReturnedUsd { get; set; }
    public decimal CxcDebtReducedUsd { get; set; }
    public decimal CreditNoteGeneratedBsS { get; set; }
    public decimal CashRefundedUsd { get; set; }
    public decimal CashRefundedBsS { get; set; }
    public int? RefundPayoutMethodId { get; set; }
    public string? RefundPayoutMethodName { get; set; }
    public string? RefundCurrencyCode { get; set; }
    public string? RefundReferenceNumber { get; set; }
    public decimal RefundedUsd { get; set; }
    public decimal RefundedLocal { get; set; }
    public bool? RefundIsPhysicalCash { get; set; }
    public string? CreditLotReceiptNumber { get; set; }
    public decimal? PocketVesBalanceAfter { get; set; }
    public string LocalCurrencyCode { get; set; } = "VES";
    public string LocalCurrencySymbol { get; set; } = "Bs.S";
    public bool IsDual { get; set; }
    public string CompanyName { get; set; } = "COMMANDCENTER POS";
    public string? CompanyRif { get; set; }
    public string? CompanyAddress { get; set; }
    public List<SalesReturnTicketItemDto> Items { get; set; } = new();
}

public sealed class SalesReturnTicketItemDto
{
    public string ProductName { get; set; } = string.Empty;
    public decimal GoodConditionQty { get; set; }
    public decimal DamagedMermaQty { get; set; }
    public decimal CustodyReleasedQty { get; set; }
    public decimal LineTotalBsS { get; set; }
    public decimal LineTotalUsd { get; set; }
}

public sealed class ReturnWindowSettingDto
{
    public int Days { get; set; }
}
