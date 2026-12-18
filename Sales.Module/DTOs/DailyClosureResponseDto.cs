using System.Text.Json.Serialization;

namespace Sales.Module.DTOs;

public sealed record DailyClosureResponseDto(
    int Id,
    DateTime ClosureDate,
    string? UserId,
    decimal ExchangeRate,
    decimal TotalExpectedBsS,
    decimal TotalActualBsS,
    decimal TotalDifferenceBsS,
    string? Observation,
    IReadOnlyList<ClosureDetailResponseDto> Details,
    // T2b (S2): bloque OPEX aditivo. Se omite del JSON cuando el caller mapea sin resumen
    // (p. ej. contratos legacy en tests); el servicio de cierre siempre lo informa.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PettyCashSummaryDto? PettyCashSummary = null,
    // Residual 8.187-8.188: arqueo USD aditivo. Null (cierre sin conteo USD o respuesta blind)
    // se omite del JSON para no alterar el contrato dorado de los cierres previos.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? ExpectedClosingBalanceUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? ActualClosingBalanceUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? DifferenceUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CustomerCreditClosureSummaryDto? CustomerCreditSummary = null,
    // Money Refund Wave 1 (2A): dedicated electronic-refunds audit surface. Null (omitted from
    // JSON) when the closure window has no electronic refund payouts.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ElectronicRefundClosureDto>? ElectronicRefunds = null,
    // #5: snapshot inmutable de identidad del cajero al cierre; null en filas legadas se omite del JSON.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CashierName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CashierCedula = null,
    // Multi-leg Change (S5): non-physical change legs are reported separately from physical
    // drawer cash. Null/omitted when the closure window has no electronic change outflows.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ElectronicChangeClosureDto>? ElectronicChangeOutflows = null,
    // Strict Payments vs Refunds separation: dedicated Devoluciones snapshot. Service responses
    // always populate the summary and top-level arrays (empty when zero); legacy direct mappings
    // omit them to preserve the historical golden JSON.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RefundsSummaryDto? RefundsSummary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<RefundByMethodDto>? RefundsByMethod = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<RefundItemDto>? RefundItems = null)
{
    // Informational billing vs. cash-rounding reconciliation. Null (omitted from JSON) keeps
    // legacy direct mappings byte-identical; the closure service always populates them.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? GrossInvoiceSalesBsS { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? GrossInvoiceSalesUsd { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RoundingGainBsS { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RoundingGainUsd { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RoundingShortfallBsS { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RoundingShortfallUsd { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? NetRoundingAdjustmentBsS { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? NetRoundingAdjustmentUsd { get; init; }
}

/// <summary>
/// Money Refund Wave 1 (2A): one electronic (non-physical-cash) refund payout of the closure
/// window. The <c>PaymentMethodName</c>/<c>ReferenceNumber</c>/<c>Amount</c> aliases mirror the
/// names the Wave 2 clients bind, so both contract spellings resolve to the same snapshot.
/// </summary>
public sealed record ElectronicRefundClosureDto(
    string ReturnNumber,
    int SaleId,
    int? InvoiceNumber,
    DateTime CreatedAt,
    string? RefundPayoutMethodName,
    string? RefundCurrencyCode,
    string? RefundReferenceNumber,
    decimal RefundedUsd,
    decimal RefundedLocal,
    string CashierName,
    string? AuthorizedByUserName)
{
    public DateTime CreatedAtUtc => CreatedAt;

    public string? PaymentMethodName => RefundPayoutMethodName;

    public string? CurrencyCode => RefundCurrencyCode;

    public string? ReferenceNumber => RefundReferenceNumber;

    public decimal AmountUsd => RefundedUsd;

    public decimal AmountBsS => RefundedLocal;

    public decimal Amount => string.Equals(RefundCurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
        ? RefundedUsd
        : RefundedLocal;
}

public sealed record ElectronicChangeClosureDto(
    int SaleId,
    int? InvoiceNumber,
    DateTime CreatedAt,
    string PaymentMethodName,
    string CurrencyCode,
    string? ReferenceNumber,
    decimal AmountUsd,
    decimal AmountBsS,
    string CashierName)
{
    public DateTime CreatedAtUtc => CreatedAt;

    public string MethodName => PaymentMethodName;

    public decimal AmountLocal => AmountBsS;

    public decimal Amount => string.Equals(CurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
        ? AmountUsd
        : AmountBsS;
}

public sealed record CustomerCreditClosureSummaryDto(
    decimal AdvancesLocal,
    decimal AdvancesUsd,
    decimal PosConsumedLocal,
    decimal PosConsumedUsd,
    decimal CxcConsumedLocal,
    decimal CxcConsumedUsd,
    decimal VoidsAndRefundsLocal,
    decimal VoidsAndRefundsUsd,
    decimal ReturnCreditNotesLocal = 0m,
    decimal ReturnMerchandiseAppliedLocal = 0m,
    decimal ReturnCxcReducedUsd = 0m);
