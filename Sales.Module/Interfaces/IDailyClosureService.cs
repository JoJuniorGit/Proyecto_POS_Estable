using Core.Entities;
using Sales.Module.DTOs;
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Interfaces;

public class ExpectedTotalDto
{
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public decimal ExpectedAmountBsS { get; set; }

    /// <summary>
    /// Saldo esperado acumulado en su moneda nativa USD para métodos denominados en USD
    /// (cuando todas las transacciones del método registran su monto nativo en USD).
    /// </summary>
    public decimal? ExpectedAmountUsd { get; set; }

    /// <summary>
    /// 8.211-T3b2 (S8): moneda persistida del método de pago, ya normalizada por
    /// <see cref="Sales.Module.PaymentMethodCurrencyResolver"/>. El servicio de cierre siempre la
    /// informa (persistida o fallback por nombre); vacía solo si un llamador construye el DTO por
    /// fuera del servicio.
    /// </summary>
    public string PaymentMethodCurrency { get; set; } = string.Empty;

    /// <summary>True when the payment method is a physical cash drawer method.</summary>
    public bool IsCash { get; set; }

    /// <summary>
    /// True when the shift window has actual movement rows for the method (even if they net to
    /// zero) or the active session has an opening float for it.
    /// </summary>
    public bool HasActivity { get; set; }
}

public sealed record CloseShiftResult(
    int ClosureId,
    string CashierName,
    string CashierCedula,
    DateTime ClosedAt,
    decimal ExchangeRate,
    IReadOnlyList<ShiftReportDetailResult> Details,
    // Residual 8.187-8.188: arqueo USD del cierre. El resultado publicado tras registrar el
    // cierre conserva esperado y diferencia para todos los roles; el cierre ciego aplica solo
    // al formulario previo.
    decimal? ExpectedClosingBalanceUsd = null,
    decimal? ActualClosingBalanceUsd = null,
    decimal? DifferenceUsd = null,
    // Strict Payments vs Refunds separation: Devoluciones snapshot populated by the service so
    // both the live response and its idempotent replay carry the same separated refunds data.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ElectronicRefundClosureDto>? ElectronicRefunds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RefundsSummaryDto? RefundsSummary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<RefundByMethodDto>? RefundsByMethod = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<RefundItemDto>? RefundItems = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Observation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ElectronicChangeClosureDto>? ElectronicChangeOutflows = null,
    // Informational billing vs. cash-rounding reconciliation from persisted Sales in the shift
    // window. Null keeps legacy direct constructions/JSON unchanged.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? GrossInvoiceSalesBsS = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? GrossInvoiceSalesUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? RoundingGainBsS = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? RoundingGainUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? RoundingShortfallBsS = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? RoundingShortfallUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? NetRoundingAdjustmentBsS = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? NetRoundingAdjustmentUsd = null)
{
    /// <summary>
    /// #2: resultado de la escritura best-effort de comprobantes. true = al menos un directorio
    /// recibió los archivos; false = todos los intentos fallaron; null = desconocido (replay
    /// idempotente, donde la escritura original no se repite).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReceiptSaved { get; init; }
}

public sealed record ShiftReportDetailResult(
    int PaymentMethodId,
    string PaymentMethodName,
    string Currency,
    decimal DeclaredAmount,
    decimal SystemAmount,
    decimal Difference,
    string Status);

/// <summary>
/// 8.207 (SRE-02a): capacidad opcional para que el cierre registre su idempotencia dentro de la
/// misma transacción Serializable que la mutación de negocio.
/// </summary>
public interface IAtomicIdempotentClosureService
{
    Task<CloseShiftResult> CreateClosureFromCommandAtomicAsync(
        CreateClosureCommand command,
        string? idempotencyKey,
        byte[]? payloadHash,
        string? requestPath,
        Func<CloseShiftResult, string>? responseBodyFactory,
        CancellationToken cancellationToken);
}

public interface IDailyClosureService
{
    Task<List<ExpectedTotalDto>> GetExpectedTotalsByPaymentMethodAsync(DateTime dateUtc, CancellationToken cancellationToken = default);
    /// <summary>
    /// Blind metadata for the shift form: only methods with shift activity or opening float,
    /// never expected amounts.
    /// </summary>
    Task<List<ShiftPaymentMethodDto>> GetBlindPaymentMethodsAsync(DateTime dateUtc, CancellationToken cancellationToken = default);
    Task<DailyClosurePreviewDto> GetPreviewAsync(DateTime dateUtc, CancellationToken cancellationToken = default);
    Task<CloseShiftResult> CreateClosureFromCommandAsync(CreateClosureCommand command, CancellationToken cancellationToken);
    Task<DailyClosureResponseDto?> GetClosureAsync(int id, CancellationToken cancellationToken = default);
    Task<DailyClosureResponseDto?> GetClosureByDateAsync(DateOnly localDate, CancellationToken cancellationToken = default);

    // Model A (S4): Admin-only per-cashier breakdown of the persisted closure window.
    Task<DailyClosureCashierBreakdownDto?> GetCashierBreakdownByClosureIdAsync(int closureId, CancellationToken cancellationToken = default);
    Task<DailyClosureCashierBreakdownDto?> GetCashierBreakdownByDateAsync(DateOnly localDate, CancellationToken cancellationToken = default);
    Task<DailyClosureResponseDto?> GetLatestClosureAsync(CancellationToken cancellationToken = default);
    Task<string?> GetCashierDisplayNameAsync(int userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resuelve nombre visible y cédula (o usuario como fallback) del cajero en <c>Users</c>,
    /// ignorando filtros globales para preservar identidad en cierres históricos.
    /// </summary>
    Task<(string Name, string? Cedula)?> GetCashierIdentityAsync(int userId, CancellationToken cancellationToken = default)
        => Task.FromResult<(string Name, string? Cedula)?>(null);

    // 8.7-B5: los comprobantes se escriben DESPUÉS del commit de la transacción Serializable,
    // nunca dentro de ella (evita I/O de disco bloqueando aislamiento Serializable).
    Task<bool> WriteClosedClosureReceiptsAsync(
        DailyClosureResponseDto closure,
        UserRole? closingUserRole = null,
        CancellationToken cancellationToken = default);
}
