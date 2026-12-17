using System;
using System.Collections.Generic;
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
}

public class ClosureDetailDto
{
    public int Id { get; set; }
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public decimal ExpectedAmountBsS { get; set; }
    public decimal ActualAmountBsS { get; set; }
    public decimal DifferenceBsS { get; set; }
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
    public List<CashierBreakdownMethodClientDto> MethodBreakdown { get; set; } = new();
}

/// <summary>Model A (S4): Admin-only per-user breakdown window for one daily closure.</summary>
public class DailyClosureCashierBreakdownClientDto
{
    public int ClosureId { get; set; }
    public DateTime ClosureDate { get; set; }
    public DateTime WindowStartUtc { get; set; }
    public DateTime WindowEndUtc { get; set; }
    public List<DailyClosureCashierBreakdownUserClientDto> Users { get; set; } = new();
    public DailyClosureCashierBreakdownUserClientDto? Unattributed { get; set; }
    public DailyClosureCashierBreakdownTotalsClientDto? StoreGrandTotal { get; set; }
}

public interface IDailyClosureClientService
{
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
}
