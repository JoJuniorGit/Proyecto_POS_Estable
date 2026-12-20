using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Core.DTOs;

namespace Sales.Module.DTOs;

public class AddItemRequest
{
    public int ProductId { get; set; }
    public decimal Quantity { get; set; }
    public decimal ExchangeRate { get; set; }
    public decimal? CustomUnitPriceUsd { get; set; }
    public decimal? CustomUnitPriceLocal { get; set; }

    /// <summary>
    /// Precio manual sobre una línea existente: la reemplaza en vez de agregar otra. Null conserva
    /// el alta/merge histórico (compatible con Web.Frontend y llamadores previos).
    /// </summary>
    public int? ReplaceSaleItemId { get; set; }
}

public class UpdateQuantityRequest
{
    public decimal Quantity { get; set; }
    public decimal ExchangeRate { get; set; }
}

public class CompleteSaleRequest
{
    public decimal ExchangeRate { get; set; }
    // 8.7-B2: El ajuste de redondeo debe acotarse; la validación en el servicio refuerza el límite.
    [Range(-1000, 1000, ErrorMessage = "El ajuste de redondeo está fuera de los límites operacionales (-1000 a 1000).")]
    public decimal RoundingAdjustment { get; set; }
    public int? CashierId { get; set; }
    public bool IsPendingPickup { get; set; } = false;
    public IEnumerable<SalePaymentDto> Payments { get; set; } = new List<SalePaymentDto>();
    public List<CheckoutChangeLegRequest>? ChangeLegs { get; set; }
}

/// <summary>
/// One explicit change (vuelto) leg. <see cref="Amount"/> is expressed in the leg method's
/// own currency (USD for a USD method, local for VES/other local methods); the optional
/// cross-currency fields are only accepted when consistent with the closing rate.
/// </summary>
public class CheckoutChangeLegRequest
{
    public int PaymentMethodId { get; set; }
    public decimal Amount { get; set; }
    public decimal? AmountBsS { get; set; }
    public decimal? AmountUSD { get; set; }
    public string? ReferenceNumber { get; set; }
}

public class UpdateSaleCustomerRequest
{
    public int CustomerId { get; set; }
}

public class CheckoutPreviewRequest
{
    public decimal ExchangeRate { get; set; }
    public IEnumerable<SalePaymentDto> Payments { get; set; } = new List<SalePaymentDto>();
}

public class CheckoutPreviewResponse
{
    public decimal TotalUSD { get; set; }
    public decimal TotalBsS { get; set; }

    /// <summary>
    /// 8.186-T3 (S2): Gran Total USD EFECTIVO — inverso del TotalBsS efectivo (ya redondeado) a
    /// la tasa del preview, 4 decimales (ANEXO XII B1). Superficie del carrito/checkout web para
    /// el Gran Total $ con cero desfase; el TotalUSD canónico se conserva para gates internos.
    /// </summary>
    public decimal EffectiveTotalUSD { get; set; }

    /// <summary>
    /// Tasa anclada exacta (sin truncar) usada por el preview y que el cierre aplicará a los
    /// ChangeLegs USD; los clientes deben convertir tramos y Restante con esta misma tasa.
    /// </summary>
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

    /// <summary>Configured physical Bs.S cash settlement forgiveness (fixed Bs.S amount). Compatibility alias for SaleUnderpaymentToleranceBsS.</summary>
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

public class ClaimSaleRequest
{
    public string Action { get; set; } = "Editing";
}
