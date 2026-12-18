using System;
using System.Collections.Generic;
using Sales.Module.Services;

namespace Sales.Module.DTOs;

public class CloseShiftRequest
{
    public List<DeclaredAmountDto> DeclaredAmounts { get; set; } = new();

    /// <summary>
    /// Residual 8.187-8.188: conteo fisico USD opcional del cierre. Ausente/null conserva el
    /// comportamiento previo (el cierre no persiste arqueo USD).
    /// </summary>
    public decimal? ActualClosingBalanceUsd { get; set; }

    // Model A (S2): optional next-shift opening fund (see CreateClosureRequest).
    public decimal? NextOpeningFundLocal { get; set; }
    public decimal? NextOpeningFundUsd { get; set; }

    // Blind cashier recount confirmation and mandatory discrepancy note.
    public bool ConfirmDiscrepancy { get; set; }
    public string? Notes { get; set; }
}

public class DeclaredAmountDto
{
    public int PaymentMethodId { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>
/// Método de pago con movimientos en el turno actual. Deliberadamente sin montos: el formulario
/// previo al cierre es ciego y el servidor no debe publicar esperados antes de registrar la caja.
/// </summary>
public class ShiftPaymentMethodDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public bool IsCash { get; set; }
    public bool HasActivity { get; set; }
    public decimal ExchangeRate { get; set; }
    public decimal UsdTolerance { get; set; }
    public decimal BsSTolerance { get; set; }
}

public class ShiftReportDto
{
    public int ShiftId { get; set; }
    public string CashierName { get; set; } = string.Empty;
    public string CashierCedula { get; set; } = string.Empty;
    public DateTime ClosedAt { get; set; }
    public decimal ExchangeRate { get; set; }

    /// <summary>
    /// Residual 8.187-8.188: arqueo USD del turno. Tras registrar el cierre, esperado y
    /// diferencia viajan a cualquier rol; el cierre ciego aplica solo al formulario previo.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExpectedClosingBalanceUsd { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ActualClosingBalanceUsd { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? DifferenceUsd { get; set; }

    // Strict Payments vs Refunds separation: identical Devoluciones snapshot as Daily Closure.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ElectronicRefundClosureDto>? ElectronicRefunds { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RefundsSummaryDto? RefundsSummary { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RefundByMethodDto>? RefundsByMethod { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RefundItemDto>? RefundItems { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Observation { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ElectronicChangeClosureDto>? ElectronicChangeOutflows { get; set; }

    public List<ShiftReportDetailDto> Details { get; set; } = new();

    // Informational billing vs. cash-rounding reconciliation. Null (omitted from JSON) keeps
    // legacy payloads unchanged; closure endpoints populate them from persisted Sales.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? GrossInvoiceSalesBsS { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? GrossInvoiceSalesUsd { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RoundingGainBsS { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RoundingGainUsd { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RoundingShortfallBsS { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RoundingShortfallUsd { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? NetRoundingAdjustmentBsS { get; set; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? NetRoundingAdjustmentUsd { get; set; }
}