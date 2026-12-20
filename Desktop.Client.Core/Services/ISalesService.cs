using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

// ── Retiros Pendientes (Mercancía en Custodia) ──
public class PendingPickupClientDto
{
    public int SaleId { get; set; }
    public int? InvoiceNumber { get; set; }
    public DateTime Date { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerCedula { get; set; } = string.Empty;
    public string CustomerPhone { get; set; } = string.Empty;
    public decimal TotalUSD { get; set; }
    public decimal TotalBsS { get; set; }
    public decimal AppliedRate { get; set; }

    /// <summary>
    /// Sincronizacion USD efectivo (ANEXO XV): inverso del Bs.S EFECTIVO a la tasa anclada —
    /// el $ de los retiros/cuentas abiertas es el monto realmente transado. Derivacion local
    /// (misma formula de Sale.EffectiveTotalUSD) sobre los campos deserializados.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal EffectiveTotalUSD => TotalBsS <= 0m || AppliedRate <= 0m
        ? TotalUSD
        : System.Math.Round(TotalBsS / AppliedRate, 4, System.MidpointRounding.AwayFromZero);

    public decimal TotalUnits { get; set; }
    public decimal DeliveredUnits { get; set; }
    public string DeliveryStatus { get; set; } = "PendingPickup";
    public ResourceClaimClientDto? ActiveClaim { get; set; }
    public List<PendingPickupItemDto> Items { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLockedByOther => ActiveClaim?.HasForeignLock == true;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLockedByMe => ActiveClaim?.HasOwnLock == true;

    [System.Text.Json.Serialization.JsonIgnore]
    public string LockBadgeText => ActiveClaim?.LockBadgeText ?? string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public string LockTooltipText => ActiveClaim?.LockTooltipText ?? string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public PartialDeliveryDialogResult? PendingDraft { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPartiallyDelivered => string.Equals(DeliveryStatus, "PartiallyDelivered", StringComparison.Ordinal);

    [System.Text.Json.Serialization.JsonIgnore]
    public string DeliveryStatusLabel => IsPartiallyDelivered ? "Entrega Parcial" : "Pendiente de Retiro";

    [System.Text.Json.Serialization.JsonIgnore]
    public string ProgressText => $"Retirado: {DeliveredUnits:0.###}/{TotalUnits:0.###}";

    [System.Text.Json.Serialization.JsonIgnore]
    public double ProgressPercent => TotalUnits <= 0m
        ? 0d
        : decimal.ToDouble(Math.Clamp(DeliveredUnits / TotalUnits * 100m, 0m, 100m));

    [System.Text.Json.Serialization.JsonIgnore]
    public decimal PendingUnits => Math.Max(0m, TotalUnits - DeliveredUnits);

    [System.Text.Json.Serialization.JsonIgnore]
    public int PendingLineCount => Items?.Count(item => item is not null && item.PendingQuantity > 0m) ?? 0;

    /// <summary>
    /// A1: proportional pending merchandise value. Per line it uses UnitPriceBsS x PendingQuantity,
    /// falling back to SubtotalBsS x PendingQuantity / Quantity, and finally to the invoice total
    /// scaled by the pending-unit fraction when line pricing is unavailable. Never exceeds TotalBsS.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal PendingValueBsS
    {
        get
        {
            var items = Items;
            decimal pendingValue = 0m;

            if (items is { Count: > 0 })
            {
                foreach (var item in items)
                {
                    if (item is null) continue;
                    decimal unitPrice = item.UnitPriceBsS > 0m
                        ? item.UnitPriceBsS
                        : item.Quantity > 0m
                            ? item.SubtotalBsS / item.Quantity
                            : 0m;
                    pendingValue += unitPrice * item.PendingQuantity;
                }
            }

            if ((items is null || items.Count == 0 || pendingValue == 0m) && TotalUnits > 0m)
            {
                pendingValue = TotalBsS * PendingUnits / TotalUnits;
            }

            decimal rounded = Math.Round(pendingValue, 2, MidpointRounding.AwayFromZero);
            return rounded > TotalBsS ? TotalBsS : rounded;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public decimal PendingValueUSD => AppliedRate > 0m
        ? Math.Round(PendingValueBsS / AppliedRate, 4, MidpointRounding.AwayFromZero)
        : TotalUnits > 0m
            ? Math.Round(EffectiveTotalUSD * PendingUnits / TotalUnits, 4, MidpointRounding.AwayFromZero)
            : 0m;

    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime DateLocal => Date.Kind == DateTimeKind.Utc
        ? Core.Helpers.TimeZoneHelper.ToVenezuelaTime(Date)
        : Date;

    [System.Text.Json.Serialization.JsonIgnore]
    public string InvoiceDisplay => InvoiceNumber.HasValue
        ? $"Factura N° {InvoiceNumber.Value.ToString("D5", CultureInfo.InvariantCulture)}"
        : $"Pedido #{SaleId}";

    [System.Text.Json.Serialization.JsonIgnore]
    public string InvoiceBadge => InvoiceNumber.HasValue
        ? $"Factura #{InvoiceNumber.Value.ToString("D5", CultureInfo.InvariantCulture)}"
        : $"Pedido #{SaleId}";

    [System.Text.Json.Serialization.JsonIgnore]
    public string ShortStatusLabel => IsPartiallyDelivered ? "Parcial" : "Sin retirar";

    [System.Text.Json.Serialization.JsonIgnore]
    public string DetailStatusLabel => IsPartiallyDelivered ? "Retiro Parcial" : "Pendiente de Retiro";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasCustomerPhone => !string.IsNullOrWhiteSpace(CustomerPhone);

    [System.Text.Json.Serialization.JsonIgnore]
    public string CustomerPhoneDisplay => HasCustomerPhone ? CustomerPhone.Trim() : "Sin teléfono";

    [System.Text.Json.Serialization.JsonIgnore]
    public string PendingUnitsLabel =>
        $"{PendingUnits.ToString("0.###", Core.Helpers.MoneyFormat.Culture)} uds. pendientes";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasLargePendingVolume => PendingUnits >= 50m;

    [System.Text.Json.Serialization.JsonIgnore]
    public string DateDisplay => DateLocal.ToString("dd/MM/yy", CultureInfo.InvariantCulture);

    [System.Text.Json.Serialization.JsonIgnore]
    public int DaysInCustody => Math.Max(
        0,
        Core.Helpers.TimeZoneHelper.GetVenezuelaDate().DayNumber
        - DateOnly.FromDateTime(DateLocal).DayNumber);

    [System.Text.Json.Serialization.JsonIgnore]
    public string AgeLabel => DaysInCustody switch
    {
        0 => "Hoy",
        1 => "Hace 1 día",
        var days => $"Hace {days} días"
    };

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsStale => PendingUnits > 0m && DaysInCustody > 7;

    [System.Text.Json.Serialization.JsonIgnore]
    public string PaymentDateDisplay => DateLocal.ToString("dd/MM/yy HH:mm", CultureInfo.InvariantCulture);

    [System.Text.Json.Serialization.JsonIgnore]
    public string DeliveryProgressLabel =>
        $"{DeliveredUnits.ToString("0.###", Core.Helpers.MoneyFormat.Culture)} de " +
        $"{TotalUnits.ToString("0.###", Core.Helpers.MoneyFormat.Culture)} unidades entregadas " +
        $"({ProgressPercent.ToString("0", CultureInfo.InvariantCulture)}%)";

    [System.Text.Json.Serialization.JsonIgnore]
    public string DispatchSummaryLabel
    {
        get
        {
            int pendingLines = PendingLineCount;
            string productLabel = pendingLines == 1 ? "producto" : "productos";
            decimal pendingUnits = PendingUnits;
            string unitLabel = pendingUnits == 1m
                ? "unidad pendiente por entregar"
                : "unidades pendientes por entregar";
            return $"{pendingLines} {productLabel} · " +
                   $"{pendingUnits.ToString("0.###", Core.Helpers.MoneyFormat.Culture)} {unitLabel}";
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string PendingItemsCompactLabel
    {
        get
        {
            int pendingLines = PendingLineCount;
            string productLabel = pendingLines == 1 ? "producto" : "productos";
            decimal pendingUnits = PendingUnits;
            string unitLabel = pendingUnits == 1m ? "unidad" : "unidades";
            return $"{pendingLines} {productLabel} · " +
                   $"{pendingUnits.ToString("0.###", Core.Helpers.MoneyFormat.Culture)} {unitLabel}";
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string ShortInvoiceLabel => InvoiceNumber.HasValue
        ? $"N° {InvoiceNumber.Value.ToString("D6", CultureInfo.InvariantCulture)}"
        : $"#{SaleId}";

    [System.Text.Json.Serialization.JsonIgnore]
    public string DateShortDisplay => DateLocal.ToString("dd/MM/yyyy", CultureInfo.CurrentCulture);

    [System.Text.Json.Serialization.JsonIgnore]
    public string TimeShortDisplay => DateLocal.ToString("hh:mm tt", CultureInfo.CurrentCulture);

    [System.Text.Json.Serialization.JsonIgnore]
    public string CustomerMetaLabel
    {
        get
        {
            var doc = string.IsNullOrWhiteSpace(CustomerCedula) ? null : CustomerCedula.Trim();
            var phone = string.IsNullOrWhiteSpace(CustomerPhone) ? null : CustomerPhone.Trim();
            return (doc, phone) switch
            {
                (not null, not null) => $"{doc} · {phone}",
                (not null, null) => doc,
                (null, not null) => phone,
                _ => "Sin documento ni teléfono"
            };
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string PendingRatioLabel =>
        $"{PendingUnits.ToString("0.###", Core.Helpers.MoneyFormat.Culture)} / " +
        $"{TotalUnits.ToString("0.###", Core.Helpers.MoneyFormat.Culture)} uds.";
}

public class PendingPickupItemDto
{
    public int SaleItemId { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal DeliveredQuantity { get; set; }
    public decimal PendingQuantity { get; set; }
    public decimal UnitPriceBsS { get; set; }
    public decimal SubtotalBsS { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string QuantityFormatted => Quantity.ToString("0.###", CultureInfo.CurrentCulture);

    [System.Text.Json.Serialization.JsonIgnore]
    public string DeliveredQuantityFormatted => DeliveredQuantity.ToString("0.###", CultureInfo.CurrentCulture);

    [System.Text.Json.Serialization.JsonIgnore]
    public string PendingQuantityFormatted => PendingQuantity.ToString("0.###", CultureInfo.CurrentCulture);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasDeliveredQuantity => DeliveredQuantity > 0m;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPendingQuantity => PendingQuantity > 0m;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool ShowUnitPriceHint => Quantity > 1m && EffectiveUnitPriceBsS > 0m;

    [System.Text.Json.Serialization.JsonIgnore]
    public decimal EffectiveUnitPriceBsS => UnitPriceBsS > 0m
        ? UnitPriceBsS
        : Quantity > 0m
            ? Math.Round(SubtotalBsS / Quantity, 2, MidpointRounding.AwayFromZero)
            : 0m;

    [System.Text.Json.Serialization.JsonIgnore]
    public string UnitPriceHintFormatted =>
        $"P. Unit. {CurrencyDisplay.FormatSecondary(EffectiveUnitPriceBsS)}";

    [System.Text.Json.Serialization.JsonIgnore]
    public string SubtotalFormatted => CurrencyDisplay.FormatSecondary(SubtotalBsS);
}

public class DeliveryReceiptClientDto
{
    public int DeliveryId { get; set; }
    public int SaleId { get; set; }
    public int? InvoiceNumber { get; set; }
    public DateTime DeliveredAt { get; set; }
    public string DeliveredByName { get; set; } = string.Empty;
    public string? CustomerName { get; set; }
    public string? CustomerCedula { get; set; }
    public string DeliveryStatus { get; set; } = string.Empty;
    public decimal TotalUnits { get; set; }
    public decimal DeliveredUnits { get; set; }
    public decimal PendingUnits { get; set; }
    public List<DeliveryReceiptItemClientDto> Items { get; set; } = new();
}

public class DeliveryReceiptItemClientDto
{
    public int SaleItemId { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal QuantityDelivered { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal UnitPriceBsS { get; set; }
    public decimal SubtotalBsS { get; set; }
}

public class PartialDeliveryItemRequestDto
{
    public int SaleItemId { get; set; }
    public decimal Quantity { get; set; }
}

public class SalePaymentDto
{
    public int PaymentMethodId { get; set; }
    public string? CustomerCreditCurrency { get; set; }
    public decimal Amount { get; set; }
    public decimal AmountBsS { get; set; }
    public decimal AmountLocal { get; set; }
    public string? ReferenceNumber { get; set; }

    public SalePaymentDto() { }
    public SalePaymentDto(int paymentMethodId, decimal amount, decimal amountBsS, string? referenceNumber, string? customerCreditCurrency = null)
    {
        PaymentMethodId = paymentMethodId;
        CustomerCreditCurrency = customerCreditCurrency;
        Amount = amount;
        AmountBsS = amountBsS;
        AmountLocal = amountBsS;
        ReferenceNumber = referenceNumber;
    }
}

/// <summary>
/// S2/S7: pata de vuelto (multi-leg) enviada al completar la venta. <see cref="Amount"/> viaja en
/// la moneda del método (USD para métodos USD, Bs.S para métodos locales/VES).
/// </summary>
public class ChangeLegRequestDto
{
    public int PaymentMethodId { get; set; }
    public decimal Amount { get; set; }
    public string? ReferenceNumber { get; set; }
}

/// <summary>8.156 (CLEAN-05): respuesta canónica de /api/sales/{id}/checkout-preview — redondeo
/// fiscal, saldo, vuelto y estado de pago total calculados por el servidor (espejo del web).</summary>
public class CheckoutPreviewClientDto
{
    public decimal TotalUSD { get; set; }
    public decimal TotalBsS { get; set; }
    public decimal AppliedRate { get; set; }
    public decimal TotalPaidUSD { get; set; }
    public decimal TotalPaidBsS { get; set; }
    public decimal RemainingBalanceUSD { get; set; }
    public decimal RemainingBalanceBsS { get; set; }
    public decimal RoundingAdjustment { get; set; }
    public decimal ChangeDueUSD { get; set; }
    public decimal ChangeDueBsS { get; set; }
    public bool IsFullyPaid { get; set; }
    public bool AutoBsSChangeEnabled { get; set; } = true;
    public decimal CashBsSSettlementToleranceBsS { get; set; } = 1.00m;
    public decimal SaleUnderpaymentToleranceBsS { get; set; } = 1.00m;
    public decimal SaleOverpaymentToleranceBsS { get; set; } = 1.00m;
    public decimal ChangeShortfallToleranceBsS { get; set; } = 1.00m;
    public decimal ChangeOverpaymentToleranceBsS { get; set; } = 1.00m;
    public bool ApplySaleTolerancesToElectronicMethods { get; set; }
    public int CurrentPaymentCount { get; set; }
    public int MaxPaymentsPerOrder { get; set; } = Core.Constants.PaymentLimits.MaxPaymentsPerOrder;
    public int RemainingPaymentSlots { get; set; } = Core.Constants.PaymentLimits.MaxPaymentsPerOrder;
}

public class SaleHistoryDto
{
    public int Id { get; set; }
    public int? InvoiceNumber { get; set; }
    public DateTime Date { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime DateLocal => Date.Kind == DateTimeKind.Utc
        ? Core.Helpers.TimeZoneHelper.ToVenezuelaTime(Date)
        : Date;
    public decimal TotalUSD { get; set; }
    public decimal AppliedRate { get; set; }
    public decimal TotalBsS { get; set; }

    /// <summary>Ajuste de redondeo de caja firmado; solo se muestra cuando es distinto de cero.</summary>
    public decimal RoundingAdjustment { get; set; }

    /// <summary>
    /// Sincronizacion USD efectivo (ANEXO XIII): inverso del Bs.S EFECTIVO a la tasa anclada —
    /// el $ del historial es el monto realmente transado, no la suma canonica de precios base.
    /// Derivacion local (misma formula de Sale.EffectiveTotalUSD) sobre los campos deserializados.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal EffectiveTotalUSD => TotalBsS <= 0m || AppliedRate <= 0m
        ? TotalUSD
        : System.Math.Round(TotalBsS / AppliedRate, 4, System.MidpointRounding.AwayFromZero);
    public string Status { get; set; } = string.Empty;
    public decimal FinalPaidAmountBsS { get; set; }
    public int? CashierId { get; set; }
    public string CashierName { get; set; } = "Usuario Desconocido";
    public string? CustomerName { get; set; }
    public string? CustomerCedula { get; set; }
    public int SalesReturnsCount { get; set; }
    public decimal TotalReturnedBsS { get; set; }
    public bool IsFullyReturned { get; set; }

    /// <summary>
    /// Venta originada a crédito (obligación CxC no anulada). La marca sobrevive al pago.
    /// </summary>
    public bool IsCredit { get; set; }

    /// <summary>`Pendiente` | `Parcial` | `Saldada`; null cuando no es a crédito.</summary>
    public string? CreditStatus { get; set; }

    public decimal CreditBalanceUSD { get; set; }

    /// <summary>Saldo congelado a la tasa histórica de la obligación (nunca tasa del día).</summary>
    public decimal CreditBalanceBsS { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasCredit => IsCredit;
    public List<SalesReturnSummaryDto> SalesReturns { get; set; } = new();
    public List<SaleItemHistoryDto> Items { get; set; } = new();
    public List<PaymentDetailDto> Payments { get; set; } = new();
    public List<SaleChangeLegDto> ChangeLegs { get; set; } = new();
    public decimal TotalChangeBsS { get; set; }
    public decimal TotalChangeUSD { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasReturns => SalesReturnsCount > 0;

    [System.Text.Json.Serialization.JsonIgnore]
    public string ReturnStatusBadgeText => IsFullyReturned
        ? "Devuelta"
        : HasReturns
            ? $"Con Devolución ({SalesReturnsCount})"
            : string.Empty;
}

public class PaymentDetailDto
{
    public string MethodName { get; set; } = string.Empty;
    public decimal AmountBsS { get; set; }
    public string? Reference { get; set; }
}

public class SaleChangeLegDto
{
    public string MethodName { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = string.Empty;
    public decimal AmountBsS { get; set; }
    public decimal AmountUSD { get; set; }
    public string? Reference { get; set; }
    public bool IsCash { get; set; }
}

public class SaleItemHistoryDto
{
    public int Id { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal UnitPriceBsS { get; set; }
    public decimal SubtotalBsS { get; set; }
}

/// <summary>
/// Shared user-facing message for uncertain network outcomes: the key is preserved so a retry
/// replays instead of duplicating the financial operation.
/// </summary>
public static class RecoverableOperationMessage
{
    public const string ConnectionInterrupted =
        "Conexión interrumpida. Puede reintentar con seguridad sin duplicar la operación.";
}

/// <summary>400/422 business rejection on a money mutation; callers reconcile before retrying.</summary>
public sealed class SaleCheckoutUnprocessableException : InvalidOperationException
{
    public SaleCheckoutUnprocessableException(string message) : base(message) { }
}

/// <summary>400/422 business validation error returned by checkout-preview.</summary>
public sealed class CheckoutPreviewValidationException : InvalidOperationException
{
    public CheckoutPreviewValidationException(string message) : base(message) { }
}

public interface ISalesService
{
    SaleDto? CurrentSale { get; }
    Task<SaleDto> GetSaleAsync(int saleId);
    Task<SaleDto> StartSaleAsync(int? cashierId = null);
    Task<SaleDto> AddItemAsync(int saleId, int productId, decimal quantity, decimal exchangeRate, decimal? customUnitPriceUsd = null, decimal? customUnitPriceBsS = null, string? authorizationToken = null, string? idempotencyKey = null, int? replaceSaleItemId = null);
    Task<SaleDto> RemoveItemAsync(int saleId, int itemId, decimal exchangeRate);
    Task<SaleDto> UpdateItemQuantityAsync(int saleId, int itemId, decimal quantity, decimal exchangeRate);
    Task<SaleDto> UpdateExchangeRateAsync(int saleId, decimal exchangeRate);
    Task<SaleDto> UpdatePriceListAsync(int saleId, string priceListType);
    Task<int> CompleteSaleAsync(int saleId, decimal exchangeRate, IEnumerable<SalePaymentDto> payments, decimal roundingAdjustment = 0, int? cashierId = null, bool isPendingPickup = false, string? idempotencyKey = null, System.Threading.CancellationToken cancellationToken = default, IReadOnlyList<ChangeLegRequestDto>? changeLegs = null);
    Task<CheckoutPreviewClientDto> GetCheckoutPreviewAsync(int saleId, decimal exchangeRate, IEnumerable<SalePaymentDto> payments);
    Task<(IEnumerable<SaleHistoryDto> Items, int TotalCount)> GetSalesHistoryAsync(int page, int pageSize, System.DateTime? startDate = null, System.DateTime? endDate = null, string? search = null, string? saleCondition = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleHistoryDto> GetSaleHistoryDetailAsync(int saleId, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> HoldSaleAsync(int saleId, HoldSaleRequestDto request, string? idempotencyKey = null);
    Task<SaleDto> AddPaymentsBatchToHoldSaleAsync(int saleId, IReadOnlyList<AddPaymentRequestDto> payments, string? idempotencyKey = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> ClaimSaleAsync(int saleId, string action, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> ReleaseSaleAsync(int saleId, bool force = false, System.Threading.CancellationToken cancellationToken = default);
    Task CancelSaleAsync(int saleId, System.Threading.CancellationToken cancellationToken = default);
    Task<(IEnumerable<SaleDto> Items, int TotalCount)> GetPendingSalesPagedAsync(
        int limit = 200,
        int offset = 0,
        string? search = null);
    Task<SaleDto> UpdateSaleCustomerAsync(int saleId, int customerId);
    Task<(IEnumerable<CustomerDto> Items, int TotalCount)> GetCustomersAsync(string? query = null, int page = 1, int pageSize = 20, bool recentOnly = false, bool? isActive = null);

    Task<CustomerDto> GetDefaultCustomerAsync();
    Task<CustomerDto> CreateCustomerAsync(CreateCustomerDto request);
    Task<CustomerDto> UpdateCustomerAsync(int id, UpdateCustomerDto request);
    Task DeleteCustomerAsync(int id);

    Task<(IEnumerable<PendingPickupClientDto> Items, int TotalCount, int NotPickedUpCount, int PartialCount)> GetPendingPickupsPagedAsync(
        int limit = 200,
        int offset = 0,
        string? search = null,
        string? status = null,
        string? sort = null);
    Task ConfirmPickupAsync(int saleId);
    Task ConfirmPickupAsync(int saleId, Guid? claimToken, CancellationToken cancellationToken = default)
        => ConfirmPickupAsync(saleId);
    Task<DeliveryReceiptClientDto> DeliverPartialAsync(
        int saleId,
        IReadOnlyList<PartialDeliveryItemRequestDto> items,
        string? notes,
        string idempotencyKey,
        CancellationToken cancellationToken = default);
    Task<DeliveryReceiptClientDto> DeliverPartialAsync(
        int saleId,
        IReadOnlyList<PartialDeliveryItemRequestDto> items,
        string? notes,
        string idempotencyKey,
        Guid? claimToken,
        CancellationToken cancellationToken = default)
        => DeliverPartialAsync(saleId, items, notes, idempotencyKey, cancellationToken);
    Task<ResourceClaimClientDto?> ClaimPendingPickupAsync(int saleId, string? action = null, bool takeover = false, CancellationToken cancellationToken = default)
        => Task.FromResult<ResourceClaimClientDto?>(null);
    Task<ResourceClaimClientDto?> HeartbeatPendingPickupAsync(int saleId, Guid? claimToken, CancellationToken cancellationToken = default)
        => Task.FromResult<ResourceClaimClientDto?>(null);
    Task ReleasePendingPickupAsync(int saleId, Guid? claimToken = null, bool force = false, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
    Task<byte[]> GetDeliveryNoteAsync(int saleId, int deliveryId, CancellationToken cancellationToken = default);
    Task UpdateSaleItemsAsync(int saleId, IEnumerable<UpdateSaleItemDto> items, decimal exchangeRate);
    Task<byte[]?> GetReceiptAsync(int saleId);

    // ── Paso 11/12 (F3): crédito CxC ──

    /// <summary>Perfil crediticio del cliente (cupo, deuda, disponible, utilización, plazo, mora).</summary>
    Task<CreditProfileClientDto> GetCreditProfileAsync(int customerId, CancellationToken cancellationToken = default);

    /// <summary>Escritura administrativa del perfil crediticio (Admin/Manager en el backend).</summary>
    Task<CreditProfileClientDto> UpdateCreditProfileAsync(
        int customerId,
        CreditProfileUpdateClientDto request,
        CancellationToken cancellationToken = default);

    /// <summary>Estado de cuenta dual: perfil + cartera + historial de abonos con FX realizado.</summary>
    Task<CreditStatementClientDto> GetCreditStatementAsync(int customerId, CancellationToken cancellationToken = default);

    /// <summary>Cartera global CxC con filtros por cliente, estado, mora y búsqueda.</summary>
    Task<CreditReceivablesClientDto> GetCreditReceivablesAsync(
        CreditReceivablesFilterClientDto filter,
        CancellationToken cancellationToken = default);

    /// <summary>Historial realizado de deudas 100% pagadas (facturas liquidadas y KPIs).</summary>
    Task<PaidReceivablesClientDto> GetPaidReceivablesAsync(
        PaidReceivablesFilterClientDto filter,
        CancellationToken cancellationToken = default);

    /// <summary>Cronología de abonos de una obligación, con tasas históricas congeladas.</summary>
    Task<ReceivablePaymentTimelineClientDto> GetReceivablePaymentTimelineAsync(
        int obligationId,
        CancellationToken cancellationToken = default);

    /// <summary>Bitácora plana de abonos que pertenecen a deudas pagadas.</summary>
    Task<PaidReceivablePaymentsClientDto> GetPaidReceivablePaymentsAsync(
        PaidReceivablesFilterClientDto filter,
        CancellationToken cancellationToken = default);

    /// <summary>Exportación server-side del historial realizado (csv, xlsx o pdf).</summary>
    Task<ExportFileClientDto> GetPaidReceivablesExportAsync(
        PaidReceivablesFilterClientDto filter,
        string mode,
        string format,
        CancellationToken cancellationToken = default);

    /// <summary>Constancia de cancelación PDF de una obligación.</summary>
    Task<ExportFileClientDto> GetReceivableStatementPdfAsync(
        int obligationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cierra la venta a crédito (total o mixta). Un 403 de sobregiro se traduce a
    /// <see cref="CreditOverLimitAuthorizationException"/> con el contexto exacto del hub; el
    /// reintento autorizado viaja con el token en X-Authorization-Token.
    /// </summary>
    Task<int> CompleteCreditSaleAsync(
        int saleId,
        decimal exchangeRate,
        IEnumerable<SalePaymentDto> payments,
        int? cashierId = null,
        string? authorizationToken = null,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default);

    /// <summary>Registra un abono CxC (FIFO o facturas explícitas); la tasa la resuelve el servidor.</summary>
    Task<CreditPaymentResultClientDto> RegisterCreditPaymentAsync(
        CreditPaymentRequestClientDto request,
        CancellationToken cancellationToken = default);
    Task<CreditPaymentResultClientDto> RegisterCreditPaymentAsync(
        CreditPaymentRequestClientDto request,
        Guid? claimToken,
        CancellationToken cancellationToken = default)
        => RegisterCreditPaymentAsync(request, cancellationToken);

    Task<CreditPaymentResultClientDto> VoidCreditPaymentAsync(
        int paymentId,
        string reason,
        CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    /// <summary>Anula una venta a crédito sin abonos (restituye stock y cupo; sin movimiento de caja).</summary>
    Task<CreditCancelClientResultDto> CancelCreditSaleAsync(
        int saleId,
        string? reason,
        CancellationToken cancellationToken = default);
    Task<CreditCancelClientResultDto> CancelCreditSaleAsync(
        int saleId,
        string? reason,
        Guid? claimToken,
        CancellationToken cancellationToken = default)
        => CancelCreditSaleAsync(saleId, reason, cancellationToken);

    Task<ResourceClaimClientDto?> ClaimCustomerCreditAsync(int customerId, string? action = null, bool takeover = false, CancellationToken cancellationToken = default)
        => Task.FromResult<ResourceClaimClientDto?>(null);
    Task<ResourceClaimClientDto?> HeartbeatCustomerCreditAsync(int customerId, Guid? claimToken, CancellationToken cancellationToken = default)
        => Task.FromResult<ResourceClaimClientDto?>(null);
    Task ReleaseCustomerCreditAsync(int customerId, Guid? claimToken = null, bool force = false, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>Comprobante PDF de venta a crédito; null cuando la venta no existe (404).</summary>
    Task<byte[]?> GetCreditSaleReceiptAsync(int saleId, CancellationToken cancellationToken = default);

    /// <summary>Comprobante PDF de abono; null cuando el abono no existe (404).</summary>
    Task<byte[]?> GetCreditPaymentReceiptAsync(int paymentId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Capability for flows that own the idempotency key (for example the POS retry after supervisor
/// authorization). Test doubles that only implement <see cref="ISalesService"/> keep the legacy
/// contract; production calls forward the frozen key to the optional service parameters.
/// </summary>
public interface IIdempotentSalesAttempts
{
    Task<SaleDto> AddItemWithIdempotencyKeyAsync(
        int saleId,
        int productId,
        decimal quantity,
        decimal exchangeRate,
        decimal? customUnitPriceUsd,
        decimal? customUnitPriceBsS,
        string? authorizationToken,
        string idempotencyKey,
        CancellationToken cancellationToken = default,
        int? replaceSaleItemId = null);

    Task<SaleDto> HoldSaleWithIdempotencyKeyAsync(
        int saleId,
        HoldSaleRequestDto request,
        string idempotencyKey,
        CancellationToken cancellationToken = default);
}

/// <summary>DTO for updating an item quantity in a pending/OnHold sale.</summary>
public class UpdateSaleItemDto
{
    public int SaleItemId { get; set; }
    public int ProductId { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}



