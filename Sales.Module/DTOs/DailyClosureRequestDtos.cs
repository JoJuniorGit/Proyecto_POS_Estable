using System;
using System.Collections.Generic;

namespace Sales.Module.DTOs;

public class CreateClosureRequest
{
    public DateTime ClosureDate { get; set; }
    public string? UserId { get; set; } = "Admin";
    public string? Observation { get; set; }

    // Blind cashier two-step recount: explicit confirmation after a discrepancy and free-text
    // observation (preferred over legacy Observation when non-whitespace).
    public bool ConfirmDiscrepancy { get; set; }
    public string? Notes { get; set; }

    /// <summary>
    /// Residual 8.187-8.188: conteo fisico USD opcional del cierre diario. Ausente/null conserva
    /// el comportamiento previo.
    /// </summary>
    public decimal? ActualClosingBalanceUsd { get; set; }

    // Model A (S2): optional next-shift opening fund. Either value present overrides the
    // rollover opening (null side opens with zero); both null keeps the declared carry-over.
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