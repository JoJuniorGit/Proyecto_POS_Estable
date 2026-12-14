using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Core.DTOs;

public class SaleDto
{
    public int Id { get; set; }
    public int? InvoiceNumber { get; set; }
    public DateTime Date { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Subtotal { get; set; }
    public decimal TotalUSD { get; set; }

    // Sincronización USD efectivo (ANEXO XII): inverso del TotalBsS EFECTIVO a la tasa anclada
    // (monto real transado, incluye la sobre-ganancia del redondeo). El TotalUSD canónico se
    // conserva como referencia de precios/gates.
    public decimal EffectiveTotalUSD { get; set; }

    public decimal AppliedRate { get; set; }
    public decimal TotalBsS { get; set; }
    public decimal SubtotalBsS { get; set; }
    public decimal RoundingAdjustment { get; set; }
    public decimal FinalPaidAmountBsS { get; set; }

    // 8.211-T3a (S6): snapshot monetario aditivo capturado al completar la venta.
    public string PrimaryCurrencyCode { get; set; } = "USD";
    public string? SecondaryCurrencyCode { get; set; } = "VES";
    public string MonetaryMode { get; set; } = "Dual";

    // 8.211-T3c2 (S6): snapshots aditivos de importes y fuente de tasa.
    public decimal? PrimaryAmount { get; set; }
    public decimal? SecondaryAmount { get; set; }
    public string? AppliedRateSource { get; set; }

    public int? CashierId { get; set; }
    public string CashierName { get; set; } = "Usuario Desconocido";

    public int? CustomerId { get; set; }
    public CustomerDto? Customer { get; set; }
    public string? CustomerName { get; set; }
    public string? CustomerCedula { get; set; }
    public string DeliveryStatus { get; set; } = "Delivered";
    public DateTime? PickupDate { get; set; }
    public string PriceListType { get; set; } = "Retail";

    public int? ClaimedByUserId { get; set; }
    public string? ClaimedByUserName { get; set; }
    public string ClaimAction { get; set; } = "None";
    public DateTime? ClaimedAtUtc { get; set; }

    public decimal TotalPaidUSD { get; set; }
    public decimal RemainingBalanceUSD { get; set; }

    public List<SaleItemDto> Items { get; set; } = new();
    public List<SalePaymentDto> Payments { get; set; } = new();
}

public class SaleItemDto
{
    public int Id { get; set; }
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public bool IsFractional { get; set; }
    public Core.Entities.UnitOfMeasureType UnitOfMeasure { get; set; } = Core.Entities.UnitOfMeasureType.Und;
    public decimal UnitPrice { get; set; }
    public decimal Subtotal { get; set; }
    public decimal UnitPriceBsS { get; set; }
    public decimal SubtotalBsS { get; set; }
    public bool IsWholesaleApplied { get; set; }
    public bool IsCustomPrice { get; set; }

    // Referencias de catálogo de la línea (0/false = servidor previo a este contrato). Permiten
    // que los editores de pedido recalculen en vivo la misma regla de mayor que aplica el
    // servidor sin enviar precios de confianza al guardar.
    public decimal RetailUnitPrice { get; set; }
    public decimal WholesaleUnitPrice { get; set; }
    public decimal MinWholesaleQuantity { get; set; }
    public bool HasWholesale { get; set; }

    // Tarifa realmente aplicada: "Retail", "Wholesale" o "Manual".
    public string PriceSource { get; set; } = "Retail";

    // Indicador explícito para los clientes: la cantidad y el precio de esta línea están
    // bloqueados en la edición del pedido; solo se permite eliminarla.
    public bool IsManualPrice => IsCustomPrice || string.Equals(PriceSource, "Manual", StringComparison.OrdinalIgnoreCase);

    // 8.185-T2 (S8): regla de efectivo resuelta al agregar la línea (null = línea previa a 8.185).
    public RoundingRuleType? RoundingRuleCashBs { get; set; }

    public string DisplayProductName => UnitOfMeasure != Core.Entities.UnitOfMeasureType.Und
        ? $"{ProductName} ({UnitOfMeasure})"
        : ProductName;
}

public class UpdatePriceListRequestDto
{
    public string PriceListType { get; set; } = "Retail";
}

public class SalePaymentDto
{
    public int Id { get; set; }
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;

    // 8.7-B2: los montos NEGATIVOS se rechazan en el contrato (binding). Los ceros se permiten:
    // la sanitización pre-persistencia los purga (checkout con método no utilizado).
    [Range(0, 999_999_999_999.99, ErrorMessage = "El monto USD del pago no puede ser negativo.")]
    public decimal Amount { get; set; } // Amount in USD

    private decimal _amountBsS;
    private bool _amountBsSExplicitlySet;

    [Range(0, 999_999_999_999.99, ErrorMessage = "El monto en Bs.S del pago no puede ser negativo.")]
    public decimal AmountBsS
    {
        get => _amountBsS;
        set
        {
            _amountBsS = value;
            if (value > 0) _amountBsSExplicitlySet = true;
        }
    }

    [Range(0, 999_999_999_999.99, ErrorMessage = "El monto en Bs.S del pago no puede ser negativo.")]
    public decimal AmountLocal
    {
        get => _amountBsS;
        set
        {
            if (!_amountBsSExplicitlySet || _amountBsS == 0)
            {
                _amountBsS = value;
            }
        }
    }

    public decimal ExchangeRate { get; set; }
    public string? ReferenceNumber { get; set; }
    public DateTime CreatedAt { get; set; }

    // 8.211-T3b1 (S6): moneda snapshot al momento del pago (null solo en filas previas al backfill).
    public string? CurrencyCode { get; set; }

    // 8.211-T3c2 (S6): importe original en la moneda del medio de pago.
    public decimal? OriginalAmount { get; set; }

    // Fase 1 (Anticipos): cuando el cobro proviene del bolsillo del cliente, PaymentMethodId es 0
    // y estas propiedades identifican el bolsillo virtual y su asiento del libro mayor.
    public string? CustomerCreditCurrency { get; set; }
    public int? CustomerCreditMovementId { get; set; }

    // Audit Round 2 (#1): persisted payment backed by a merchandise return (exchange sale).
    // Wallet-like for tender segregation in checkout preview; only populated server-side
    // from the entity mapping, never trusted from request payloads.
    public int? SalesReturnId { get; set; }
}

public class HoldSaleRequestDto
{
    public int CustomerId { get; set; }
    public decimal ExchangeRate { get; set; }
    public bool IsProductDelivered { get; set; } = true;
    public AddPaymentRequestDto? InitialPayment { get; set; }
    public List<AddPaymentRequestDto>? InitialPayments { get; set; }
}

public class AddPaymentRequestDto
{
    public int PaymentMethodId { get; set; }

    // Fase 1 (Anticipos): si se indica VES/Bs.S o USD, debita el bolsillo virtual en lugar de un PaymentMethod.
    public string? CustomerCreditCurrency { get; set; }

    // 8.7-B2: montos negativos rechazados en el contrato (el servicio valida el total > 0).
    [Range(0, 999_999_999_999.99, ErrorMessage = "El monto en Bs.S del abono no puede ser negativo.")]
    public decimal AmountBsS { get; set; }

    [Range(0, 999_999_999_999.99, ErrorMessage = "El monto en USD del abono no puede ser negativo.")]
    public decimal AmountUSD { get; set; }

    public decimal ExchangeRate { get; set; }
    public string? ReferenceNumber { get; set; }
}
