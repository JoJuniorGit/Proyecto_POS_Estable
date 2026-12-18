using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;

namespace Desktop.Client.Presentation;

/// <summary>Tone used by the shared slide-over status pill.</summary>
public enum OrderDetailStatusTone
{
    Info = 0,
    Success = 1,
    Warning = 2,
    Danger = 3
}

/// <summary>One product line projected for the shared order-detail drawer.</summary>
public sealed class OrderDetailLineItemModel
{
    public string ProductName { get; init; } = string.Empty;
    public string QuantityFormatted { get; init; } = string.Empty;
    public string UnitPriceFormatted { get; init; } = string.Empty;
    public string SubtotalFormatted { get; init; } = string.Empty;
    public string? UnitLabel { get; init; }
}

/// <summary>One payment line projected for the shared order-detail drawer.</summary>
public sealed class OrderDetailPaymentItemModel
{
    public string MethodName { get; init; } = string.Empty;
    public string AmountFormatted { get; init; } = string.Empty;
    public string? Reference { get; init; }
}

/// <summary>One change (vuelto) leg projected for the shared order-detail drawer.</summary>
public sealed class OrderDetailChangeLegItemModel
{
    public string MethodName { get; init; } = string.Empty;
    public string AmountFormatted { get; init; } = string.Empty;
    public string? Reference { get; init; }
    public bool IsCash { get; init; }
    public string MethodTypeLabel => IsCash ? "Efectivo" : "Electrónico";
}

/// <summary>Resumen de una nota de devolución vinculada a la factura en el slide-over compartido.</summary>
public sealed class OrderDetailReturnItemModel
{
    public int ReturnId { get; init; }
    public string ReturnNumber { get; init; } = string.Empty;
    public string ResolutionLabel { get; init; } = string.Empty;
    public string TotalReturnedFormatted { get; init; } = string.Empty;
    public string DateFormatted { get; init; } = string.Empty;
    public string? ExchangeBadge { get; init; }
    public bool HasExchangeBadge => !string.IsNullOrWhiteSpace(ExchangeBadge);
}

/// <summary>
/// Presentation-only contract consumed by <c>OrderDetailSlideOverControl</c>. It carries already
/// formatted strings so the control stays free of financial arithmetic and currency knowledge.
/// </summary>
public sealed class OrderDetailDrawerModel
{
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string StatusLabel { get; init; } = string.Empty;
    public OrderDetailStatusTone StatusTone { get; init; } = OrderDetailStatusTone.Info;
    public string? ReturnBadgeLabel { get; init; }
    public bool HasReturnBadge => !string.IsNullOrWhiteSpace(ReturnBadgeLabel);

    /// <summary>Marca de condición de venta a crédito (sobrevive al pago de la deuda).</summary>
    public string? CreditBadgeLabel { get; init; }
    public bool HasCreditBadge => !string.IsNullOrWhiteSpace(CreditBadgeLabel);

    /// <summary>Estado resumido de la obligación con saldo congelado (Single/Dual).</summary>
    public string? CreditSummaryLabel { get; init; }
    public bool HasCreditSummary => !string.IsNullOrWhiteSpace(CreditSummaryLabel);

    public string CustomerName { get; init; } = "Consumidor Final";
    public string? CustomerDocument { get; init; }
    public string? CustomerPhone { get; init; }
    public string OperatorLabel { get; init; } = "Cajero";
    public string OperatorName { get; init; } = "Usuario Desconocido";

    public IReadOnlyList<OrderDetailLineItemModel> Items { get; init; } = Array.Empty<OrderDetailLineItemModel>();
    public IReadOnlyList<OrderDetailPaymentItemModel> Payments { get; init; } = Array.Empty<OrderDetailPaymentItemModel>();
    public bool ShowPaymentsSection { get; init; }
    public IReadOnlyList<OrderDetailChangeLegItemModel> ChangeLegs { get; init; } = Array.Empty<OrderDetailChangeLegItemModel>();
    public decimal TotalChangeBsS { get; init; }
    public decimal TotalChangeUSD { get; init; }
    public string ChangeTotalFormatted { get; init; } = string.Empty;
    public string ChangeTotalUsdFormatted { get; init; } = string.Empty;
    public string PaymentsSectionTitle => HasChangeBreakdown ? "Recibido" : "Desglose de pagos";
    public bool HasChangeLegs => ChangeLegs.Count > 0;
    public bool HasChangeBreakdown => HasChangeLegs || TotalChangeBsS > 0m || TotalChangeUSD > 0m;

    public bool IsDualCurrency { get; init; }
    public bool ShowRateRow { get; init; } = true;
    public string? SummaryLabel { get; init; }
    public string? SummaryValue { get; init; }
    public string RateLabel { get; init; } = "Tasa aplicada";
    public string RateFormatted { get; init; } = string.Empty;
    public string SecondaryTotalLabel { get; init; } = "Total equivalente";
    public string SecondaryTotalFormatted { get; init; } = string.Empty;
    public string PrimaryTotalLabel { get; init; } = "Total Factura";
    public string PrimaryTotalFormatted { get; init; } = string.Empty;

    /// <summary>Ajuste de redondeo firmado; se muestra en el detalle solo cuando no es cero.</summary>
    public decimal RoundingAdjustment { get; init; }
    public bool HasRoundingAdjustment => RoundingAdjustment != 0m;
    public string RoundingAdjustmentLabel => "Ajuste de redondeo";
    public string RoundingAdjustmentFormatted { get; init; } = string.Empty;
    public decimal FinalPaidAmountBsS { get; init; }
    public string FinalPaidAmountFormatted { get; init; } = string.Empty;
    public string FinalPaidLabel => "Pago final";

    public string? Notes { get; init; }

    // Loading/error slots keep the previous Historial feedback inside the shared body.
    public bool IsLoading { get; init; }
    public string? LoadingMessage { get; init; }
    public string? ErrorMessage { get; init; }

    public IReadOnlyList<OrderDetailReturnItemModel> Returns { get; init; } = Array.Empty<OrderDetailReturnItemModel>();
    public bool HasReturns => Returns.Count > 0;
    public bool HasItems => Items.Count > 0;
    public bool HasPayments => Payments.Count > 0;
    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);
    public bool HasSummary => !string.IsNullOrWhiteSpace(SummaryLabel);
    public string ItemsCountLabel => Items.Count == 1 ? "1 ítem" : $"{Items.Count} ítems";

    /// <summary>Resumen y tasa en una sola línea discreta del pie (sin filas extra).</summary>
    public string SummaryMetadataLabel => HasSummary ? $"{SummaryLabel}: {SummaryValue}" : string.Empty;

    public string RateMetadataLabel => IsDualCurrency && ShowRateRow && !string.IsNullOrWhiteSpace(RateFormatted)
        ? $"{RateLabel}: {RateFormatted}"
        : string.Empty;

    public string FooterMetadataLabel => string.Join(
        " · ",
        new[] { SummaryMetadataLabel, RateMetadataLabel }.Where(part => !string.IsNullOrWhiteSpace(part)));

    public bool HasFooterMetadata => !string.IsNullOrWhiteSpace(FooterMetadataLabel);
}

/// <summary>
/// Single source of truth for building <see cref="OrderDetailDrawerModel"/> instances from the
/// two sale shapes already present in the client (history detail and held-order list rows).
/// </summary>
public static class OrderDetailProjection
{
    private const string CompletedStatus = "Completed";
    private const string PaidStatus = "Pagado";
    private const string CancelledStatus = "Cancelled";
    private const string CancelledStatusLocalized = "Anulada";
    private const string PendingStatus = "Pending";
    private const string OnHoldStatus = "OnHold";

    public static OrderDetailDrawerModel FromCompletedSale(
        SaleHistoryDto sale,
        IReadOnlyList<SaleItemHistoryDto>? items = null,
        IReadOnlyList<PaymentDetailDto>? payments = null,
        decimal? appliedRate = null,
        decimal? primaryTotal = null,
        decimal? localTotal = null,
        bool isLoading = false,
        string? loadingMessage = null,
        string? errorMessage = null)
    {
        ArgumentNullException.ThrowIfNull(sale);

        var (statusLabel, statusTone) = MapStatus(sale.Status);
        var effectiveItems = items ?? sale.Items;
        var effectivePayments = payments ?? sale.Payments;
        var effectiveRate = appliedRate ?? sale.AppliedRate;
        var effectivePrimaryTotal = primaryTotal ?? sale.EffectiveTotalUSD;
        var effectiveLocalTotal = localTotal ?? sale.TotalBsS;
        var changeLegs = (sale.ChangeLegs ?? new List<SaleChangeLegDto>())
            .Where(leg => leg is not null)
            .Select(MapHistoryChangeLeg)
            .ToList();

        return new OrderDetailDrawerModel
        {
            Title = $"Factura N° {FormatInvoiceNumber(sale.InvoiceNumber)}",
            Subtitle = $"Emitida: {sale.DateLocal.ToString("dd/MM/yyyy · hh:mm tt", CultureInfo.CurrentCulture)}",
            StatusLabel = statusLabel,
            StatusTone = statusTone,
            ReturnBadgeLabel = sale.ReturnStatusBadgeText,
            CreditBadgeLabel = sale.IsCredit ? "Crédito" : null,
            CreditSummaryLabel = BuildCreditSummary(sale),
            CustomerName = FirstNonEmpty(sale.CustomerName, "Consumidor Final"),
            CustomerDocument = sale.CustomerCedula,
            OperatorLabel = "Cajero",
            OperatorName = FirstNonEmpty(sale.CashierName, "Usuario Desconocido"),
            Items = effectiveItems.Select(MapHistoryItem).ToList(),
            Payments = effectivePayments.Select(MapHistoryPayment).ToList(),
            ChangeLegs = changeLegs,
            TotalChangeBsS = sale.TotalChangeBsS,
            TotalChangeUSD = sale.TotalChangeUSD,
            ChangeTotalFormatted = CurrencyDisplay.FormatSecondary(sale.TotalChangeBsS),
            ChangeTotalUsdFormatted = CurrencyDisplay.FormatPrimary(sale.TotalChangeUSD),
            Returns = (sale.SalesReturns ?? new List<SalesReturnSummaryDto>()).Select(MapReturnSummary).ToList(),
            ShowPaymentsSection = true,
            IsDualCurrency = !CurrencyDisplay.IsSingle,
            RateLabel = "Tasa aplicada",
            RateFormatted = FormatRate(effectiveRate),
            SecondaryTotalLabel = "Total equivalente",
            SecondaryTotalFormatted = CurrencyDisplay.FormatPrimary(effectivePrimaryTotal),
            PrimaryTotalLabel = "Total Factura",
            PrimaryTotalFormatted = CurrencyDisplay.FormatSecondary(effectiveLocalTotal),
            RoundingAdjustment = sale.IsCredit ? 0m : sale.RoundingAdjustment,
            RoundingAdjustmentFormatted = sale.IsCredit ? string.Empty : FormatSignedSecondary(sale.RoundingAdjustment),
            FinalPaidAmountBsS = sale.FinalPaidAmountBsS,
            FinalPaidAmountFormatted = CurrencyDisplay.FormatSecondary(sale.FinalPaidAmountBsS),
            IsLoading = isLoading,
            LoadingMessage = loadingMessage,
            ErrorMessage = errorMessage
        };
    }

    public static OrderDetailDrawerModel FromPendingSale(SaleDto sale, decimal currentExchangeRate)
    {
        ArgumentNullException.ThrowIfNull(sale);

        var items = sale.Items.Select(MapPendingItem).ToList();
        var payments = sale.Payments
            .Where(payment => payment.AmountBsS > 0m)
            .Select(MapPendingPayment)
            .ToList();

        return new OrderDetailDrawerModel
        {
            Title = $"Pedido #{sale.Id}",
            Subtitle = $"Guardado: {sale.Date.ToString("dd/MM/yyyy · hh:mm tt", CultureInfo.CurrentCulture)}",
            StatusLabel = "En espera",
            StatusTone = OrderDetailStatusTone.Info,
            CustomerName = FirstNonEmpty(sale.CustomerName, "Consumidor Final"),
            CustomerDocument = sale.CustomerCedula,
            CustomerPhone = string.IsNullOrWhiteSpace(sale.Customer?.Phone) ? null : sale.Customer.Phone.Trim(),
            OperatorLabel = "Atendido por",
            OperatorName = FirstNonEmpty(sale.CashierName, "Usuario Desconocido"),
            Items = items,
            Payments = payments,
            ShowPaymentsSection = payments.Count > 0,
            IsDualCurrency = !CurrencyDisplay.IsSingle,
            RateLabel = "Tasa vigente",
            RateFormatted = FormatRate(currentExchangeRate),
            SecondaryTotalLabel = "Total equivalente",
            SecondaryTotalFormatted = CurrencyDisplay.FormatPrimary(sale.EffectiveTotalUSD),
            PrimaryTotalLabel = "Total",
            PrimaryTotalFormatted = CurrencyDisplay.FormatSecondary(sale.TotalBsS)
        };
    }

    public static OrderDetailDrawerModel FromPendingPickup(PendingPickupClientDto pickup)
    {
        ArgumentNullException.ThrowIfNull(pickup);

        return new OrderDetailDrawerModel
        {
            Title = pickup.InvoiceNumber.HasValue
                ? $"Factura N° {FormatInvoiceNumber(pickup.InvoiceNumber)}"
                : $"Pedido #{pickup.SaleId}",
            Subtitle = $"Pagado: {pickup.DateLocal.ToString("dd/MM/yyyy · hh:mm tt", CultureInfo.CurrentCulture)}",
            StatusLabel = pickup.DetailStatusLabel,
            StatusTone = pickup.IsPartiallyDelivered
                ? OrderDetailStatusTone.Info
                : OrderDetailStatusTone.Warning,
            CustomerName = FirstNonEmpty(pickup.CustomerName, "Consumidor Final"),
            CustomerDocument = string.IsNullOrWhiteSpace(pickup.CustomerCedula)
                ? null
                : pickup.CustomerCedula.Trim(),
            OperatorLabel = "TELÉFONO",
            OperatorName = pickup.CustomerPhoneDisplay,
            ShowPaymentsSection = false,
            IsDualCurrency = !CurrencyDisplay.IsSingle,
            ShowRateRow = false,
            SummaryLabel = "Pendiente por entregar",
            SummaryValue = pickup.PendingItemsCompactLabel,
            RateFormatted = string.Empty,
            SecondaryTotalLabel = "Total equivalente",
            SecondaryTotalFormatted = CurrencyDisplay.FormatPrimary(pickup.PendingValueUSD),
            PrimaryTotalLabel = "Valor en Custodia",
            PrimaryTotalFormatted = CurrencyDisplay.FormatSecondary(pickup.PendingValueBsS)
        };
    }

    private static OrderDetailLineItemModel MapHistoryItem(SaleItemHistoryDto item) => new()
    {
        ProductName = item.ProductName,
        QuantityFormatted = item.Quantity.ToString("0.###", CultureInfo.CurrentCulture),
        UnitPriceFormatted = CurrencyDisplay.FormatSecondary(item.UnitPriceBsS),
        SubtotalFormatted = CurrencyDisplay.FormatSecondary(item.SubtotalBsS)
    };

    private static OrderDetailLineItemModel MapPendingItem(SaleItemDto item) => new()
    {
        ProductName = item.ProductName,
        QuantityFormatted = item.Quantity.ToString("0.###", CultureInfo.CurrentCulture),
        UnitPriceFormatted = CurrencyDisplay.FormatSecondary(item.UnitPriceBsS),
        SubtotalFormatted = CurrencyDisplay.FormatSecondary(item.SubtotalBsS),
        UnitLabel = item.UnitOfMeasure == UnitOfMeasureType.Und
            ? null
            : item.UnitOfMeasure.ToString()
    };

    private static OrderDetailPaymentItemModel MapHistoryPayment(PaymentDetailDto payment) => new()
    {
        MethodName = payment.MethodName,
        AmountFormatted = CurrencyDisplay.FormatSecondary(payment.AmountBsS),
        Reference = payment.Reference
    };

    private static OrderDetailChangeLegItemModel MapHistoryChangeLeg(SaleChangeLegDto leg)
    {
        bool isUsd = string.Equals(leg.CurrencyCode?.Trim(), "USD", StringComparison.OrdinalIgnoreCase);
        return new OrderDetailChangeLegItemModel
        {
            MethodName = FirstNonEmpty(leg.MethodName, "Método de pago"),
            AmountFormatted = isUsd
                ? CurrencyDisplay.FormatPrimary(leg.AmountUSD)
                : CurrencyDisplay.FormatSecondary(leg.AmountBsS),
            Reference = string.IsNullOrWhiteSpace(leg.Reference) ? null : leg.Reference!.Trim(),
            IsCash = leg.IsCash
        };
    }

    private static OrderDetailPaymentItemModel MapPendingPayment(Core.DTOs.SalePaymentDto payment) => new()
    {
        MethodName = FirstNonEmpty(payment.PaymentMethodName, "Método de pago"),
        AmountFormatted = CurrencyDisplay.FormatSecondary(payment.AmountBsS),
        Reference = payment.ReferenceNumber
    };

    private static (string Label, OrderDetailStatusTone Tone) MapStatus(string? status) => status switch
    {
        CompletedStatus or PaidStatus => ("Completada", OrderDetailStatusTone.Success),
        CancelledStatus or CancelledStatusLocalized => ("Anulada", OrderDetailStatusTone.Danger),
        PendingStatus => ("Pendiente", OrderDetailStatusTone.Warning),
        OnHoldStatus => ("En Espera", OrderDetailStatusTone.Warning),
        null or "" => ("—", OrderDetailStatusTone.Info),
        _ => (status, OrderDetailStatusTone.Info)
    };

    private static OrderDetailReturnItemModel MapReturnSummary(SalesReturnSummaryDto summary) => new()
    {
        ReturnId = summary.Id,
        ReturnNumber = summary.ReturnNumber,
        ResolutionLabel = summary.ResolutionLabel,
        TotalReturnedFormatted = CurrencyDisplay.FormatSecondary(summary.TotalReturnedBsS),
        DateFormatted = Core.Helpers.TimeZoneHelper.ToVenezuelaTime(summary.CreatedAtUtc)
            .ToString("dd/MM/yyyy · hh:mm tt", CultureInfo.CurrentCulture),
        ExchangeBadge = summary.ExchangeInvoiceNumber.HasValue
            ? $"Cambio Fac. N° {summary.ExchangeInvoiceNumber.Value:D6}"
            : null
    };

    private static string FormatInvoiceNumber(int? invoiceNumber)
        => invoiceNumber.HasValue
            ? invoiceNumber.Value.ToString("D6", CultureInfo.InvariantCulture)
            : "—";

    /// <summary>
    /// Estado de la obligación CxC con saldo congelado a la tasa histórica. En Single se presenta
    /// la moneda primaria; en Dual, el Bs.S local de la obligación (misma convención del modal).
    /// </summary>
    private static string? BuildCreditSummary(SaleHistoryDto sale)
    {
        if (!sale.IsCredit) return null;

        string status = string.IsNullOrWhiteSpace(sale.CreditStatus) ? "Pendiente" : sale.CreditStatus;

        if (sale.CreditBalanceUSD <= 0m && sale.CreditBalanceBsS <= 0m)
        {
            return status;
        }

        string balance = CurrencyDisplay.IsSingle
            ? CurrencyDisplay.FormatPrimary(sale.CreditBalanceUSD)
            : CurrencyDisplay.FormatSecondary(sale.CreditBalanceBsS);

        return $"{status} · Saldo {balance}";
    }

    private static string FormatRate(decimal rate)
    {
        var presenter = MonetaryProfilePresenter.Instance;
        return $"1 {presenter.PrimaryCurrencyDisplayCode} = {CurrencyDisplay.Number(rate)} {presenter.LocalCurrencyDisplayCode}";
    }

    private static string FormatSignedSecondary(decimal value)
    {
        if (value == 0m)
        {
            return CurrencyDisplay.FormatSecondary(0m);
        }

        string amount = CurrencyDisplay.FormatSecondary(Math.Abs(value));
        return value < 0m ? $"-{amount}" : $"+{amount}";
    }

    private static string FirstNonEmpty(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value;
}
