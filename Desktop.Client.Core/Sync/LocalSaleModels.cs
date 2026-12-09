namespace Desktop.Client.Sync;

/// <summary>
/// Handoff 04-B: estados locales de una venta confirmada sin hub. No son estados fiscales: el hub
/// sigue siendo la autoridad y asigna número/día definitivo al aplicar el cambio.
/// </summary>
public static class LocalSaleStatus
{
    public const string Pending = "pending";
    public const string Confirmed = "confirmed";
    public const string Quarantined = "quarantined";
}

public sealed record OfflineSaleItemRecord(
    int ProductLocalId,
    Guid ProductSyncId,
    string ProductName,
    decimal Quantity,
    decimal UnitPrice,
    decimal Subtotal,
    decimal UnitPriceBsS,
    decimal SubtotalBsS,
    decimal? UnitCostUsd,
    decimal? UnitCostLocal,
    string? RoundingRuleCashBs,
    bool IsCustomPrice);

public sealed record OfflineSalePaymentRecord(
    string PaymentMethodName,
    decimal Amount,
    decimal AmountBsS,
    decimal ExchangeRate,
    string? ReferenceNumber,
    string? CurrencyCode,
    decimal? OriginalAmount);

public sealed record OfflineStockMovementRecord(
    Guid SyncId,
    Guid ProductSyncId,
    decimal QuantityChange,
    string Reason,
    DateTime MovementDateUtc);

/// <summary>
/// Venta confirmada pendiente de sync. <see cref="Outbox"/> viaja en el mismo registro para que el
/// store la inserte junto con la venta, los movimientos y el descuento local en una sola transacción.
/// </summary>
public sealed record OfflineSaleRecord(
    Guid SyncId,
    DateTime OccurredAtUtc,
    DateOnly BusinessDay,
    string PriceListType,
    string SaleType,
    decimal AppliedRate,
    decimal Subtotal,
    decimal TotalUsd,
    decimal TotalBsS,
    decimal SubtotalBsS,
    decimal RoundingAdjustment,
    decimal FinalPaidAmountBsS,
    string PrimaryCurrencyCode,
    string? SecondaryCurrencyCode,
    string MonetaryMode,
    string? AppliedRateSource,
    int? CashierId,
    string? CustomerName,
    string? CustomerCedula,
    Guid? CustomerSyncId,
    IReadOnlyList<OfflineSaleItemRecord> Items,
    IReadOnlyList<OfflineSalePaymentRecord> Payments,
    IReadOnlyList<OfflineStockMovementRecord> Movements,
    LocalOutboxItem Outbox);

public sealed record LocalSaleSummary(
    int LocalId,
    Guid SyncId,
    string Status,
    DateTime OccurredAtUtc,
    DateOnly BusinessDay,
    string PriceListType,
    decimal AppliedRate,
    decimal Subtotal,
    decimal TotalUsd,
    decimal TotalBsS,
    decimal SubtotalBsS,
    decimal FinalPaidAmountBsS,
    int? InvoiceNumber,
    string? ConflictReason,
    int? CashierId,
    string? CustomerName,
    string? CustomerCedula,
    Guid? CustomerSyncId,
    DateTime? ConfirmedAtUtc);

public sealed record LocalSaleDetail(
    LocalSaleSummary Summary,
    IReadOnlyList<OfflineSaleItemRecord> Items,
    IReadOnlyList<OfflineSalePaymentRecord> Payments);
