using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

/// <summary>
/// Money Refund payout flag mirroring the server <c>AllowsRefundPayout</c> field on the
/// active payment-methods payload; bound by property name during deserialization.
/// Partial view of <see cref="PaymentMethodDto"/> (declared in IPaymentService.cs) — same assembly.
/// </summary>
public partial class PaymentMethodDto
{
    private bool _allowsRefundPayout;

    public bool AllowsRefundPayout
    {
        get => _allowsRefundPayout;
        set => SetProperty(ref _allowsRefundPayout, value);
    }

    // S6/S17: both flags default to true (the entity/DB default) so a payload without the field
    // keeps the method enabled; an explicit false always excludes it. AllowForRefund composes
    // with the pre-existing AllowsRefundPayout guard (AND) instead of replacing it.
    private bool _allowForChange = true;

    public bool AllowForChange
    {
        get => _allowForChange;
        set => SetProperty(ref _allowForChange, value);
    }

    private bool _allowForRefund = true;

    public bool AllowForRefund
    {
        get => _allowForRefund;
        set => SetProperty(ref _allowForRefund, value);
    }
}

/// <summary>Services that can load the active payment methods used as refund payout targets.</summary>
public interface IRefundPayoutMethodsProvider
{
    Task<IReadOnlyList<PaymentMethodDto>> GetRefundPayoutMethodsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Money Refund: one electronic-refund audit record from the closure response
/// ("electronicRefunds" on DailyClosureResponseDto; fields bind case-insensitively).
/// </summary>
public sealed class ElectronicRefundClientDto
{
    public string ReturnNumber { get; set; } = string.Empty;
    public int? InvoiceNumber { get; set; }
    public DateTime? CreatedAtUtc { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public string? ReferenceNumber { get; set; }
    public decimal Amount { get; set; }
    public decimal? AmountBsS { get; set; }
    public decimal? AmountUsd { get; set; }
    public string? CurrencyCode { get; set; }
    public string CashierName { get; set; } = string.Empty;
    public string? AuthorizedByUserName { get; set; }
}
