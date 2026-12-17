using System;
using System.Collections.Generic;
using Sales.Module.Interfaces;

namespace Sales.Module.DTOs;

/// <summary>
/// Separated refunds/reimbursements (Devoluciones) snapshot for a closure window. Physical and
/// electronic payouts are reported together here and never netted into incoming payment totals.
/// </summary>
public sealed record RefundsSummaryDto(
    decimal TotalRefundsBsS,
    decimal TotalRefundsUsd,
    decimal PhysicalRefundsBsS,
    decimal PhysicalRefundsUsd,
    decimal ElectronicRefundsBsS,
    decimal ElectronicRefundsUsd,
    IReadOnlyList<RefundByMethodDto> ByMethod,
    IReadOnlyList<RefundItemDto> Items)
{
    public static RefundsSummaryDto Empty { get; } = new(
        0m,
        0m,
        0m,
        0m,
        0m,
        0m,
        Array.Empty<RefundByMethodDto>(),
        Array.Empty<RefundItemDto>());
}

public sealed record RefundByMethodDto(
    int? PaymentMethodId,
    string PaymentMethodName,
    string CurrencyCode,
    bool IsPhysicalCash,
    bool IsElectronic,
    int Count,
    decimal TotalBsS,
    decimal TotalUsd);

public sealed record RefundItemDto(
    int ReturnId,
    string ReturnNumber,
    int SaleId,
    int? InvoiceNumber,
    DateTime CreatedAtUtc,
    int? PaymentMethodId,
    string PaymentMethodName,
    string CurrencyCode,
    bool IsPhysicalCash,
    string? ReferenceNumber,
    decimal AmountBsS,
    decimal AmountUsd,
    string CashierName,
    string? AuthorizedByUserName);

public sealed record DailyClosurePreviewDto(
    DateTime DateUtc,
    decimal ExchangeRate,
    List<ExpectedTotalDto> ExpectedTotals,
    IReadOnlyList<ElectronicRefundClosureDto> ElectronicRefunds,
    RefundsSummaryDto RefundsSummary,
    IReadOnlyList<RefundByMethodDto> RefundsByMethod,
    IReadOnlyList<RefundItemDto> RefundItems,
    IReadOnlyList<ElectronicChangeClosureDto> ElectronicChangeOutflows);
