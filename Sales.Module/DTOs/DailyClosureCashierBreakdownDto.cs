using System;
using System.Collections.Generic;

namespace Sales.Module.DTOs;

/// <summary>
/// Model A (S4): Admin-only per-cashier breakdown of a persisted daily closure window.
/// Invariant: sum(<see cref="Users"/>) + <see cref="Unattributed"/> == <see cref="StoreGrandTotal"/>
/// for every aggregate, by construction (the store total is the rollup of the buckets).
/// </summary>
public sealed record DailyClosureCashierBreakdownDto
{
    public int ClosureId { get; init; }
    public DateTime ClosureDate { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Observation { get; init; }
    public DateTime WindowStartUtc { get; init; }
    public DateTime WindowEndUtc { get; init; }
    public IReadOnlyList<CashierBreakdownUserDto> Users { get; init; } = [];
    public CashierBreakdownUserDto Unattributed { get; init; } = new()
    {
        UserId = null,
        CashierName = "Sin atribuir",
        CashierCedula = null
    };
    public CashierBreakdownUserDto StoreGrandTotal { get; init; } = new()
    {
        UserId = null,
        CashierName = "Total tienda",
        CashierCedula = null
    };
}

/// <summary>
/// One cashier bucket (or the unattributed / grand-total rollup bucket, which share the shape).
/// <c>NetExpected*</c> is the signed sum of the expected-money contributions that feed
/// <see cref="MethodBreakdown"/> (sales + collections + ledger movements - petty cash), so the
/// per-method amounts always tie out to the net without double counting payouts.
/// </summary>
public sealed record CashierBreakdownUserDto
{
    public int? UserId { get; init; }
    public string CashierName { get; init; } = string.Empty;
    public string? CashierCedula { get; init; }
    public int SalesCount { get; init; }
    public decimal GrossSalesLocal { get; init; }
    public decimal GrossSalesUsd { get; init; }
    public decimal CollectionsLocal { get; init; }
    public decimal CollectionsUsd { get; init; }
    public int ReturnsCount { get; init; }
    public decimal ReturnsLocal { get; init; }
    public decimal ReturnsUsd { get; init; }
    public decimal PettyCashLocal { get; init; }
    public decimal PettyCashUsd { get; init; }
    public decimal NetExpectedLocal { get; init; }
    public decimal NetExpectedUsd { get; init; }
    // Informational nominal billing vs. cash rounding of the shift window (never feeds the
    // expected drawer totals above). Gain/Shortfall are positive magnitudes; net = gain - shortfall.
    public decimal GrossInvoiceSalesLocal { get; init; }
    public decimal GrossInvoiceSalesUsd { get; init; }
    public decimal RoundingGainLocal { get; init; }
    public decimal RoundingGainUsd { get; init; }
    public decimal RoundingShortfallLocal { get; init; }
    public decimal RoundingShortfallUsd { get; init; }
    public decimal NetRoundingAdjustmentLocal { get; init; }
    public decimal NetRoundingAdjustmentUsd { get; init; }
    public IReadOnlyList<CashierBreakdownMethodDto> MethodBreakdown { get; init; } = [];
}

public sealed record CashierBreakdownMethodDto
{
    public string PaymentMethod { get; init; } = string.Empty;
    public string CurrencyCode { get; init; } = string.Empty;

    /// <summary>Signed expected amount in the payment method's own currency.</summary>
    public decimal ExpectedAmount { get; init; }
}
