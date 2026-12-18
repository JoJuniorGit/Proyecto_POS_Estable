using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public class ExpectedTotalDto
{
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public decimal ExpectedAmountBsS { get; set; }

    /// <summary>Saldo esperado nativo USD de métodos denominados en USD (contrato de cierre).</summary>
    public decimal? ExpectedAmountUsd { get; set; }

    /// <summary>Moneda persistida del método; permite distinguir la actividad USD del cierre.</summary>
    public string? PaymentMethodCurrency { get; set; }

    /// <summary>True for physical cash methods; false for electronic methods. Defaults to legacy physical cash.</summary>
    public bool IsCash { get; set; } = true;
}

/// <summary>
/// S2/S3: blind shift metadata from GET /api/shifts/current/payment-methods. The server sends
/// only methods with opening float or shift activity and never publishes expected amounts.
/// </summary>
public class ShiftPaymentMethodClientDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public bool IsCash { get; set; } = true;
    public bool HasActivity { get; set; }
    public decimal ExchangeRate { get; set; }
    public decimal UsdTolerance { get; set; }
    public decimal BsSTolerance { get; set; }
}

/// <summary>
/// S4/S7: one electronic change payout from the shift ("electronicChangeOutflows"). Backend
/// serializes both record names and computed aliases; both spellings bind to this shape.
/// </summary>
public class ElectronicChangeOutflowClientDto
{
    public int SaleId { get; set; }
    public int? InvoiceNumber { get; set; }

    public DateTime? CreatedAt { get; set; }
    public DateTime? CreatedAtUtc
    {
        get => CreatedAt;
        set
        {
            if (value.HasValue)
            {
                CreatedAt = value;
            }
        }
    }

    public string PaymentMethodName { get; set; } = string.Empty;
    public string? MethodName
    {
        get => PaymentMethodName;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                PaymentMethodName = value;
            }
        }
    }

    public string? CurrencyCode { get; set; }
    public string? ReferenceNumber { get; set; }
    public decimal AmountUsd { get; set; }
    public decimal AmountBsS { get; set; }
    public string? CashierName { get; set; }

    public decimal AmountLocal => AmountBsS;

    public decimal Amount => string.Equals(CurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
        ? AmountUsd
        : AmountBsS;
}

/// <summary>
/// S5 (3.2b): one payment-method slice of the separated refunds summary
/// ("refundsSummary.byMethod" on preview/closure responses).
/// </summary>
public class DailyClosureRefundByMethodClientDto
{
    public int? PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public string? CurrencyCode { get; set; }
    public bool IsPhysicalCash { get; set; }
    public bool IsElectronic { get; set; }
    public int Count { get; set; }
    public decimal TotalBsS { get; set; }
    public decimal TotalUsd { get; set; }
}

/// <summary>S5 (3.2b): one itemized refund row ("refundsSummary.items" / "refundItems").</summary>
public class DailyClosureRefundItemClientDto
{
    public int ReturnId { get; set; }
    public string ReturnNumber { get; set; } = string.Empty;
    public int SaleId { get; set; }
    public int? InvoiceNumber { get; set; }
    public DateTime? CreatedAtUtc { get; set; }
    public int? PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public string? CurrencyCode { get; set; }
    public bool IsPhysicalCash { get; set; }
    public string? ReferenceNumber { get; set; }
    public decimal AmountBsS { get; set; }
    public decimal AmountUsd { get; set; }
    public string? CashierName { get; set; }
    public string? AuthorizedByUserName { get; set; }
}

/// <summary>S5 (3.2b): separated refunds totals by class plus grouped/itemized rows.</summary>
public class DailyClosureRefundsSummaryClientDto
{
    public decimal TotalRefundsBsS { get; set; }
    public decimal TotalRefundsUsd { get; set; }
    public decimal PhysicalRefundsBsS { get; set; }
    public decimal PhysicalRefundsUsd { get; set; }
    public decimal ElectronicRefundsBsS { get; set; }
    public decimal ElectronicRefundsUsd { get; set; }
    public List<DailyClosureRefundByMethodClientDto> ByMethod { get; set; } = new();
    public List<DailyClosureRefundItemClientDto> Items { get; set; } = new();
}

/// <summary>
/// S4/S5: preview response of GET /api/dailyclosure/preview. Returns expected incoming totals,
/// the exchange rate used by the closure and the dedicated refunds snapshot (legacy
/// electronicRefunds kept alongside refundsSummary/refundsByMethod/refundItems).
/// </summary>
public class DailyClosurePreviewClientDto
{
    public DateTime DateUtc { get; set; }
    public decimal ExchangeRate { get; set; }
    public List<ExpectedTotalDto> ExpectedTotals { get; set; } = new();
    public List<ElectronicRefundClientDto> ElectronicRefunds { get; set; } = new();
    public DailyClosureRefundsSummaryClientDto? RefundsSummary { get; set; }
    public List<DailyClosureRefundByMethodClientDto> RefundsByMethod { get; set; } = new();
    public List<DailyClosureRefundItemClientDto> RefundItems { get; set; } = new();
}

public class DailyClosureDto
{
    public int Id { get; set; }
    /// <summary>POST /api/dailyclosure returns CloseShiftResult with closureId instead of id.</summary>
    public int ClosureId { get; set; }
    public DateTime ClosureDate { get; set; }
    public string? UserId { get; set; }
    public decimal TotalExpectedBsS { get; set; }
    public decimal TotalActualBsS { get; set; }
    public decimal TotalDifferenceBsS { get; set; }
    public string? Observation { get; set; }

    /// <summary>
    /// Residual 8.187-8.188: arqueo USD del cierre tal como lo devuelve el servidor. Esperado y
    /// diferencia llegan null para roles no supervisores (blind 8.153).
    /// </summary>
    public decimal? ExpectedClosingBalanceUsd { get; set; }

    public decimal? ActualClosingBalanceUsd { get; set; }

    public decimal? DifferenceUsd { get; set; }

    public string? CashierName { get; set; }

    public string? CashierCedula { get; set; }

    /// <summary>
    /// #2: true si el servidor guardó los comprobantes; false si todos los intentos fallaron;
    /// null = desconocido (replay idempotente de un cierre ya registrado).
    /// </summary>
    public bool? ReceiptSaved { get; set; }

    public List<ClosureDetailDto> Details { get; set; } = new();

    /// <summary>
    /// S4/S5: dedicated refunds snapshot (POST CloseShiftResult and GET by-date both publish it).
    /// Null on historical payloads; the legacy ElectronicRefunds list still renders.
    /// </summary>
    public DailyClosureRefundsSummaryClientDto? RefundsSummary { get; set; }

    public List<DailyClosureRefundByMethodClientDto> RefundsByMethod { get; set; } = new();

    public List<DailyClosureRefundItemClientDto> RefundItems { get; set; } = new();

    /// <summary>Tasa anclada del cierre; fallback de conversión USD→Bs.S en el cliente.</summary>
    public decimal ExchangeRate { get; set; }

    /// <summary>
    /// Wave 2 Money Refund: electronic refunds of the shift (assumed Wave 1 JSON property
    /// "electronicRefunds"). Null/empty on today's backend keeps the audit section hidden.
    /// </summary>
    public List<ElectronicRefundClientDto> ElectronicRefunds { get; set; } = new();

    /// <summary>S4/S7: non-physical change payouts ("electronicChangeOutflows") of the shift.</summary>
    public List<ElectronicChangeOutflowClientDto> ElectronicChangeOutflows { get; set; } = new();

    // Informational billing vs. cash-rounding summary (null on legacy payloads).
    public decimal? GrossInvoiceSalesBsS { get; set; }
    public decimal? GrossInvoiceSalesUsd { get; set; }
    public decimal? RoundingGainBsS { get; set; }
    public decimal? RoundingGainUsd { get; set; }
    public decimal? RoundingShortfallBsS { get; set; }
    public decimal? RoundingShortfallUsd { get; set; }
    public decimal? NetRoundingAdjustmentBsS { get; set; }
    public decimal? NetRoundingAdjustmentUsd { get; set; }
}

public class ClosureDetailDto
{
    public int Id { get; set; }
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public decimal ExpectedAmountBsS { get; set; }
    public decimal ActualAmountBsS { get; set; }
    public decimal DifferenceBsS { get; set; }

    /// <summary>Native report rows returned by POST CloseShiftResult (S7 Reporte Z).</summary>
    public string? Currency { get; set; }
    public decimal DeclaredAmount { get; set; }
    public decimal SystemAmount { get; set; }
    public decimal Difference { get; set; }
    public string? Status { get; set; }

    /// <summary>Persisted method currency echoed by by-date detail rows (legacy Bs.S amounts).</summary>
    public string? PaymentMethodCurrency { get; set; }
}

public class CreateClosureRequest
{
    public DateTime ClosureDate { get; set; }
    public string? UserId { get; set; } = "Admin";
    public string? Observation { get; set; }

    /// <summary>
    /// Residual 8.187-8.188: conteo fisico USD opcional. Null conserva el contrato previo.
    /// </summary>
    public decimal? ActualClosingBalanceUsd { get; set; }

    /// <summary>Model A (S2): next-shift opening fund; null = legacy behavior, 0 = zero open.</summary>
    public decimal? NextOpeningFundLocal { get; set; }

    public decimal? NextOpeningFundUsd { get; set; }

    /// <summary>S5: blind cashier's second confirmation after a recount-required 409.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConfirmDiscrepancy { get; set; }

    /// <summary>S5: mandatory discrepancy observation when the difference persists outside tolerance.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Notes { get; set; }

    public List<CreateClosureDetailRequest> Details { get; set; } = new();
}

public class CreateClosureDetailRequest
{
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public decimal ExpectedAmountBsS { get; set; }
    public decimal ActualAmountBsS { get; set; }
}

/// <summary>409: the closure date is already registered; the caller hydrates and reloads totals.</summary>
public sealed class DailyClosureConflictException : InvalidOperationException
{
    public DailyClosureConflictException(string message) : base(message) { }
}

/// <summary>
/// S5: blind cashier count is outside tolerance. The form must stay editable and re-confirm
/// (never revealing expected amounts or deltas before the recount).
/// </summary>
public sealed class BlindRecountRequiredException : InvalidOperationException
{
    public const string DefaultMessage =
        "Se detectó una diferencia en el conteo de efectivo. Verifica tus billetes y vuelve a confirmar.";

    public BlindRecountRequiredException(string? message = null, bool requiresRecount = true)
        : base(string.IsNullOrWhiteSpace(message) ? DefaultMessage : message)
    {
        RequiresRecount = requiresRecount;
    }

    public bool RequiresRecount { get; }
}

/// <summary>Model A (S4): one payment-method slice of a cashier breakdown row.</summary>
public class CashierBreakdownMethodClientDto
{
    public string PaymentMethod { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = string.Empty;
    public decimal ExpectedAmount { get; set; }
}

/// <summary>Model A (S4): per-user expected-cash breakdown (Admin-only endpoint).</summary>
public class DailyClosureCashierBreakdownUserClientDto
{
    public int? UserId { get; set; }
    public string CashierName { get; set; } = string.Empty;
    public string? CashierCedula { get; set; }
    public int SalesCount { get; set; }
    public decimal GrossSalesLocal { get; set; }
    public decimal GrossSalesUsd { get; set; }
    public decimal CollectionsLocal { get; set; }
    public decimal CollectionsUsd { get; set; }
    public int ReturnsCount { get; set; }
    public decimal ReturnsLocal { get; set; }
    public decimal ReturnsUsd { get; set; }
    public decimal PettyCashLocal { get; set; }
    public decimal PettyCashUsd { get; set; }
    public decimal NetExpectedLocal { get; set; }
    public decimal NetExpectedUsd { get; set; }
    public decimal GrossInvoiceSalesLocal { get; set; }
    public decimal GrossInvoiceSalesUsd { get; set; }
    public decimal RoundingGainLocal { get; set; }
    public decimal RoundingGainUsd { get; set; }
    public decimal RoundingShortfallLocal { get; set; }
    public decimal RoundingShortfallUsd { get; set; }
    public decimal NetRoundingAdjustmentLocal { get; set; }
    public decimal NetRoundingAdjustmentUsd { get; set; }
    public List<CashierBreakdownMethodClientDto> MethodBreakdown { get; set; } = new();
}

/// <summary>Model A (S4): store-wide totals; invariant sum(users) + unattributed === storeGrandTotal.</summary>
public class DailyClosureCashierBreakdownTotalsClientDto
{
    public int SalesCount { get; set; }
    public decimal GrossSalesLocal { get; set; }
    public decimal GrossSalesUsd { get; set; }
    public decimal CollectionsLocal { get; set; }
    public decimal CollectionsUsd { get; set; }
    public int ReturnsCount { get; set; }
    public decimal ReturnsLocal { get; set; }
    public decimal ReturnsUsd { get; set; }
    public decimal PettyCashLocal { get; set; }
    public decimal PettyCashUsd { get; set; }
    public decimal NetExpectedLocal { get; set; }
    public decimal NetExpectedUsd { get; set; }
    public decimal GrossInvoiceSalesLocal { get; set; }
    public decimal GrossInvoiceSalesUsd { get; set; }
    public decimal RoundingGainLocal { get; set; }
    public decimal RoundingGainUsd { get; set; }
    public decimal RoundingShortfallLocal { get; set; }
    public decimal RoundingShortfallUsd { get; set; }
    public decimal NetRoundingAdjustmentLocal { get; set; }
    public decimal NetRoundingAdjustmentUsd { get; set; }
    public List<CashierBreakdownMethodClientDto> MethodBreakdown { get; set; } = new();
}

/// <summary>Model A (S4): Admin-only per-user breakdown window for one daily closure.</summary>
public class DailyClosureCashierBreakdownClientDto
{
    public int ClosureId { get; set; }
    public DateTime ClosureDate { get; set; }
    public DateTime WindowStartUtc { get; set; }
    public DateTime WindowEndUtc { get; set; }
    public string? Observation { get; set; }
    public List<DailyClosureCashierBreakdownUserClientDto> Users { get; set; } = new();
    public DailyClosureCashierBreakdownUserClientDto? Unattributed { get; set; }
    public DailyClosureCashierBreakdownTotalsClientDto? StoreGrandTotal { get; set; }
}

public interface IDailyClosureClientService
{
    /// <summary>
    /// S2/S3: blind shift metadata (methods with opening float or activity, never expected amounts).
    /// Cashier Daily Closure uses this endpoint exclusively.
    /// </summary>
    Task<List<ShiftPaymentMethodClientDto>> GetCurrentShiftPaymentMethodsAsync(CancellationToken cancellationToken = default);

    Task<List<ExpectedTotalDto>> GetExpectedTotalsAsync(DateTime dateUtc);

    /// <summary>
    /// S4/S5: preview with exchange rate, expected incoming totals and refunds snapshot.
    /// Null only for legacy servers without the preview endpoint (callers fall back to expected-totals).
    /// </summary>
    Task<DailyClosurePreviewClientDto?> GetPreviewAsync(DateTime dateUtc, CancellationToken cancellationToken = default);

    Task<DailyClosureDto?> GetClosureByDateAsync(DateTime date, CancellationToken cancellationToken = default);
    Task<DailyClosureDto> CreateClosureAsync(CreateClosureRequest request, string? idempotencyKey = null);

    /// <summary>Model A (S4): Admin-only breakdown by closure id; null when the closure does not exist.</summary>
    Task<DailyClosureCashierBreakdownClientDto?> GetCashierBreakdownAsync(int closureId, CancellationToken cancellationToken = default);

    /// <summary>Model A (S4): Admin-only breakdown by closure date; null when no closure exists that day.</summary>
    Task<DailyClosureCashierBreakdownClientDto?> GetCashierBreakdownByDateAsync(DateTime date, CancellationToken cancellationToken = default);

    /// <summary>
    /// S9/S10: shift-scoped operational locks snapshot. Without an active session the server
    /// returns sessionId null and both flags false.
    /// </summary>
    Task<ShiftOperationalLocksClientDto> GetCurrentOperationalLocksAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// S9/S10: lock or unlock sales/cash operations for the active shift. Unlocking requires an
    /// Admin session and a non-empty reason; server ProblemDetails messages are surfaced verbatim.
    /// </summary>
    Task<ShiftOperationalLocksClientDto> SetOperationalLockAsync(
        string lockType,
        bool locked,
        string? reason = null,
        CancellationToken cancellationToken = default);
}
