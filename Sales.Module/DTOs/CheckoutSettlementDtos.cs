using System.Collections.Generic;

namespace Sales.Module.DTOs;

/// <summary>One checkout tender already resolved to USD and local amounts.</summary>
public sealed record CheckoutSettlementTender(
    decimal AmountUsd,
    decimal AmountBsS,
    bool IsCash,
    bool IsWallet,
    bool IsPhysicalBsSCash,
    bool IsUsdNative);

/// <summary>Input for the shared method-aware settlement validator.</summary>
public sealed class CheckoutSettlementRequest
{
    public decimal TotalUsd { get; set; }
    public decimal TotalBsS { get; set; }
    public decimal ExchangeRate { get; set; }
    public decimal CashBsSSettlementToleranceBsS { get; set; } = 1.00m;
    public decimal? SaleUnderpaymentToleranceBsS { get; set; }
    public decimal? SaleOverpaymentToleranceBsS { get; set; }
    public bool ApplySaleTolerancesToElectronicMethods { get; set; }

    /// <summary>
    /// When true (exchange differences priced in local currency) coverage is always evaluated
    /// in the local Bs.S domain instead of the pure-USD shortcut.
    /// </summary>
    public bool ForceLocalCurrencyDomain { get; set; }

    public IReadOnlyList<CheckoutSettlementTender> Payments { get; set; } = new List<CheckoutSettlementTender>();
}

/// <summary>Result of the shared method-aware settlement validator.</summary>
public sealed class CheckoutSettlementResult
{
    public decimal TotalPaidUsd { get; set; }
    public decimal TotalPaidBsS { get; set; }
    public decimal CashPaidBsS { get; set; }
    public decimal NonCashPaidBsS { get; set; }
    public decimal WalletPaidBsS { get; set; }
    public decimal PhysicalBsSCashPaidBsS { get; set; }
    public decimal RemainingBalanceUsd { get; set; }
    public decimal RemainingBalanceBsS { get; set; }
    public decimal AllowedShortfallBsS { get; set; }
    public bool IsFullyPaid { get; set; }
    public bool HasPhysicalBsSCash { get; set; }
    public bool UsedUsdSettlement { get; set; }
}
