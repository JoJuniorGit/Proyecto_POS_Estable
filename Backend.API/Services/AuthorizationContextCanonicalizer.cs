using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Backend.API.Services;

/// <summary>
/// 8.150 (T3, design D3): payload canonico de la operacion protegida. El mismo calculo corre al
/// crear la solicitud y al consumir el token (T5), de modo que el hash liga el token al payload
/// exacto aprobado; los campos de presentacion (nombre del producto) nunca se hashean.
/// </summary>
public static class AuthorizationContextCanonicalizer
{
    public const int MaxProductNameLength = 200;

    // T3b1 (F2b, S4): el nombre del cliente tambien es presentacion en el contexto de sobregiro.
    public const int MaxCustomerNameLength = 200;

    private const string DecimalFormat = "0.############################";

    public static AuthorizationContextPayload BuildManualPriceOverridePayload(ManualPriceOverrideContext context, string? productName)
    {
        ArgumentNullException.ThrowIfNull(context);

        return new AuthorizationContextPayload(
            ComputeManualPriceOverrideHash(context),
            BuildDisplayJson(context, productName));
    }

    public static string ComputeManualPriceOverrideHash(ManualPriceOverrideContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var canonicalJson = string.Concat(
            "{\"productId\":", context.ProductId.ToString(CultureInfo.InvariantCulture),
            ",\"quantity\":", FormatDecimal(context.Quantity),
            ",\"customUnitPriceUsd\":", FormatNullableDecimal(context.CustomUnitPriceUsd),
            ",\"customUnitPriceLocal\":", FormatNullableDecimal(context.CustomUnitPriceLocal),
            "}");

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
    }

    /// <summary>
    /// T3b1 (F2b, S4): contexto del sobregiro de cupo. El payload de presentacion lleva el nombre
    /// del cliente para que el supervisor vea a quien autoriza; el hash liga cliente, venta, monto
    /// financiado y credito disponible exactos (el nombre jamas se hashea, mismo criterio que el
    /// nombre de producto del override manual).
    /// </summary>
    public static AuthorizationContextPayload BuildCreditOverLimitPayload(CreditOverLimitContext context, string? customerName)
    {
        ArgumentNullException.ThrowIfNull(context);

        return new AuthorizationContextPayload(
            ComputeCreditOverLimitHash(context),
            BuildCreditOverLimitDisplayJson(context, customerName));
    }

    public static string ComputeCreditOverLimitHash(CreditOverLimitContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var canonicalJson = string.Concat(
            "{\"customerId\":", context.CustomerId.ToString(CultureInfo.InvariantCulture),
            ",\"saleId\":", context.SaleId.ToString(CultureInfo.InvariantCulture),
            ",\"financedUsd\":", FormatDecimal(context.FinancedUSD),
            ",\"availableCreditUsd\":", FormatDecimal(context.AvailableCreditUSD),
            "}");

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
    }

    /// <summary>
    /// T2a (Paso 13, S4): contexto del egreso de caja chica. El hash liga la sesión, la moneda
    /// física, ambos montos bimonetarios y la categoría exactos; el gasto no pertenece a una venta.
    /// </summary>
    public static AuthorizationContextPayload BuildPettyCashExpensePayload(PettyCashExpenseAuthorizationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return new AuthorizationContextPayload(
            ComputePettyCashExpenseHash(context),
            BuildPettyCashExpenseDisplayJson(context));
    }

    public static string ComputePettyCashExpenseHash(PettyCashExpenseAuthorizationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Lote 10 (S7): mismo algoritmo compartido con Sales.Module para que la verificacion del
        // ContextHash en ResolveAuthorizerAsync use exactamente los valores finales.
        return Core.Security.PettyCashExpenseCanonicalizer.ComputeHash(
            context.SessionId,
            (int)context.Currency,
            context.AmountBsS,
            context.AmountUsd,
            (int)context.Category,
            context.IsCancellation,
            context.ExpenseId,
            context.Beneficiary,
            context.Concept);
    }

    public static AuthorizationContextPayload BuildCustomerAdvanceRefundPayload(
        CustomerAdvanceRefundAuthorizationContext context,
        string? customerName)
    {
        ArgumentNullException.ThrowIfNull(context);

        return new AuthorizationContextPayload(
            ComputeCustomerAdvanceRefundHash(context),
            BuildCustomerAdvanceRefundDisplayJson(context, customerName));
    }

    public static string ComputeCustomerAdvanceRefundHash(CustomerAdvanceRefundAuthorizationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string currency = (context.Currency ?? string.Empty).Trim().ToUpperInvariant();
        var canonicalJson = string.Concat(
            "{\"customerId\":", context.CustomerId.ToString(CultureInfo.InvariantCulture),
            ",\"currency\":", JsonSerializer.Serialize(currency),
            ",\"amount\":", FormatDecimal(context.Amount),
            "}");

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
    }

    private static string BuildCustomerAdvanceRefundDisplayJson(
        CustomerAdvanceRefundAuthorizationContext context,
        string? customerName)
    {
        var boundedName = customerName is { Length: > MaxCustomerNameLength }
            ? customerName[..MaxCustomerNameLength]
            : customerName;

        return JsonSerializer.Serialize(new
        {
            customerId = context.CustomerId,
            customerName = boundedName,
            currency = context.Currency,
            amount = context.Amount
        });
    }

    private static string BuildDisplayJson(ManualPriceOverrideContext context, string? productName)
    {
        var boundedName = productName is { Length: > MaxProductNameLength }
            ? productName[..MaxProductNameLength]
            : productName;

        return JsonSerializer.Serialize(new
        {
            productId = context.ProductId,
            productName = boundedName,
            quantity = context.Quantity,
            customUnitPriceUsd = context.CustomUnitPriceUsd,
            customUnitPriceLocal = context.CustomUnitPriceLocal,
            // Precio base resuelto en servidor: solo presentacion, jamas entra al hash canonico.
            basePriceUsd = context.BasePriceUsd,
            basePriceLocal = context.BasePriceLocal
        });
    }

    private static string BuildCreditOverLimitDisplayJson(CreditOverLimitContext context, string? customerName)
    {
        var boundedName = customerName is { Length: > MaxCustomerNameLength }
            ? customerName[..MaxCustomerNameLength]
            : customerName;

        return JsonSerializer.Serialize(new
        {
            customerId = context.CustomerId,
            customerName = boundedName,
            saleId = context.SaleId,
            financedUSD = context.FinancedUSD,
            availableCreditUSD = context.AvailableCreditUSD
        });
    }

    private static string BuildPettyCashExpenseDisplayJson(PettyCashExpenseAuthorizationContext context)
    {
        return Core.Security.PettyCashExpenseCanonicalizer.BuildDisplayJson(
            context.SessionId,
            (int)context.Currency,
            context.AmountBsS,
            context.AmountUsd,
            (int)context.Category,
            context.IsCancellation,
            context.ExpenseId,
            context.Beneficiary,
            context.Concept);
    }

    private static string FormatDecimal(decimal value)
        => value.ToString(DecimalFormat, CultureInfo.InvariantCulture);

    private static string FormatNullableDecimal(decimal? value)
        => value.HasValue ? FormatDecimal(value.Value) : "null";

    public static AuthorizationContextPayload BuildSalesReturnPayload(
        SalesReturnAuthorizationContext context,
        string? customerName)
    {
        ArgumentNullException.ThrowIfNull(context);

        return new AuthorizationContextPayload(
            ComputeSalesReturnHash(context),
            BuildSalesReturnDisplayJson(context, customerName));
    }

    public static string ComputeSalesReturnHash(SalesReturnAuthorizationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var sb = new StringBuilder();
        sb.Append("{\"saleId\":").Append(context.SaleId.ToString(CultureInfo.InvariantCulture))
          .Append(",\"resolutionType\":").Append(context.ResolutionType.ToString(CultureInfo.InvariantCulture))
          .Append(",\"totalReturnedBsS\":").Append(FormatDecimal(context.TotalReturnedBsS))
          .Append(",\"customerId\":").Append(context.CustomerId?.ToString(CultureInfo.InvariantCulture) ?? "null")
          .Append(",\"exchangePriceListType\":").Append(JsonSerializer.Serialize(NormalizePriceListType(context.ExchangePriceListType)));

        // Lote 10 (S1): las cantidades devueltas viajan ordenadas por linea para que el token
        // ligue exactamente que mercaderia entra (buena, merma y custodia), no solo el total.
        var lines = (context.ReturnLines ?? Array.Empty<SalesReturnLineContext>())
            .OrderBy(line => line.OriginalOrderItemId)
            .ThenBy(line => line.GoodConditionQty)
            .ThenBy(line => line.DamagedMermaQty)
            .ThenBy(line => line.CustodyReleasedQty)
            .ToList();

        sb.Append(",\"returnLines\":[");
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var line = lines[i];
            sb.Append("{\"originalOrderItemId\":").Append(line.OriginalOrderItemId.ToString(CultureInfo.InvariantCulture))
              .Append(",\"goodConditionQty\":").Append(FormatDecimal(line.GoodConditionQty))
              .Append(",\"damagedMermaQty\":").Append(FormatDecimal(line.DamagedMermaQty))
              .Append(",\"custodyReleasedQty\":").Append(FormatDecimal(line.CustodyReleasedQty))
              .Append('}');
        }
        sb.Append(']');

        if (context.ExchangeCustomPrices is { Count: > 0 })
        {
            sb.Append(",\"exchangeCustomPrices\":[");
            var ordered = context.ExchangeCustomPrices
                .OrderBy(i => i.ProductId)
                .ThenBy(i => i.Quantity)
                .ThenBy(i => i.CustomUnitPriceUsd)
                .ThenBy(i => i.CustomUnitPriceLocal)
                .ToList();

            for (int i = 0; i < ordered.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var item = ordered[i];
                sb.Append("{\"productId\":").Append(item.ProductId.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"quantity\":").Append(FormatDecimal(item.Quantity))
                  .Append(",\"customUnitPriceUsd\":").Append(FormatNullableDecimal(item.CustomUnitPriceUsd))
                  .Append(",\"customUnitPriceLocal\":").Append(FormatNullableDecimal(item.CustomUnitPriceLocal))
                  .Append('}');
            }
            sb.Append(']');
        }

        // Money Refund Wave 1: payout fields join the hash ONLY when a payout method was
        // selected (same conditional pattern as exchangeCustomPrices), so non-refund
        // resolutions and legacy refund tokens keep byte-identical hashes.
        if (context.RefundPayoutMethodId != null)
        {
            sb.Append(",\"refundPayoutMethodId\":").Append(context.RefundPayoutMethodId.Value.ToString(CultureInfo.InvariantCulture))
              .Append(",\"refundCurrencyCode\":").Append(JsonSerializer.Serialize(NormalizeRefundCurrencyCode(context.RefundCurrencyCode)))
              .Append(",\"refundReferenceNumber\":").Append(JsonSerializer.Serialize(NormalizeRefundReference(context.RefundReferenceNumber)));
        }

        sb.Append('}');

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    internal static string? NormalizeRefundCurrencyCode(string? currencyCode)
        => string.IsNullOrWhiteSpace(currencyCode) ? null : currencyCode.Trim().ToUpperInvariant();

    internal static string? NormalizeRefundReference(string? referenceNumber)
        => string.IsNullOrWhiteSpace(referenceNumber) ? null : referenceNumber.Trim();

    public static string? NormalizePriceListType(string? priceListType)
        => string.IsNullOrWhiteSpace(priceListType)
            ? null
            : string.Equals(priceListType, "Wholesale", StringComparison.OrdinalIgnoreCase)
                ? "Wholesale"
                : "Retail";

    private static string BuildSalesReturnDisplayJson(
        SalesReturnAuthorizationContext context,
        string? customerName)
    {
        var boundedName = customerName is { Length: > MaxCustomerNameLength }
            ? customerName[..MaxCustomerNameLength]
            : customerName;

        var returnLines = (context.ReturnLines ?? Array.Empty<SalesReturnLineContext>())
            .OrderBy(line => line.OriginalOrderItemId)
            .Select(line => new
            {
                originalOrderItemId = line.OriginalOrderItemId,
                goodConditionQty = line.GoodConditionQty,
                damagedMermaQty = line.DamagedMermaQty,
                custodyReleasedQty = line.CustodyReleasedQty
            })
            .ToList();

        var exchangeCustomPrices = context.ExchangeCustomPrices is { Count: > 0 }
            ? context.ExchangeCustomPrices
            : null;

        return JsonSerializer.Serialize(new
        {
            saleId = context.SaleId,
            resolutionType = context.ResolutionType,
            totalReturnedBsS = context.TotalReturnedBsS,
            customerId = context.CustomerId,
            customerName = boundedName,
            exchangePriceListType = NormalizePriceListType(context.ExchangePriceListType),
            returnLines,
            exchangeCustomPrices,
            refundPayoutMethodId = context.RefundPayoutMethodId,
            refundCurrencyCode = NormalizeRefundCurrencyCode(context.RefundCurrencyCode),
            refundReferenceNumber = NormalizeRefundReference(context.RefundReferenceNumber)
        });
    }
}

public sealed record ManualPriceOverrideContext
{
    public int ProductId { get; init; }

    public decimal Quantity { get; init; }

    public decimal? CustomUnitPriceUsd { get; init; }

    public decimal? CustomUnitPriceLocal { get; init; }

    /// <summary>
    /// Precio base USD resuelto por el servidor. Display-only: viaja en ContextJson para que el
    /// supervisor compare, pero no forma parte del hash canonico (no invalida tokens emitidos).
    /// </summary>
    public decimal BasePriceUsd { get; init; }

    /// <summary>Precio base en moneda local resuelto por el servidor. Display-only, no hasheado.</summary>
    public decimal BasePriceLocal { get; init; }
}

/// <summary>
/// T3b1 (F2b, S4): contexto canonico de la autorizacion de sobregiro CreditOverLimit. Se calcula
/// igual al crear la solicitud (hub/REST) y al consumir el token (cierre a credito), de modo que
/// el token quede ligado al cliente, la venta, el monto financiado y el credito disponible que el
/// supervisor realmente aprobo.
/// </summary>
public sealed record CreditOverLimitContext
{
    public int CustomerId { get; init; }

    public int SaleId { get; init; }

    public decimal FinancedUSD { get; init; }

    public decimal AvailableCreditUSD { get; init; }
}

/// <summary>
/// T2a (Paso 13, S4): contexto canónico de la autorización del gasto de caja chica. Se calcula
/// igual al crear la solicitud (hub/REST) y al consumir el token (registro/anulación), de modo que
/// el token quede ligado a la sesión, la moneda física, los montos bimonetarios y la categoría que
/// el supervisor realmente aprobó. El gasto no pertenece a una venta.
/// </summary>
public sealed record PettyCashExpenseAuthorizationContext
{
    public int SessionId { get; init; }

    public Sales.Module.Entities.PettyCashCurrency Currency { get; init; }

    public decimal AmountBsS { get; init; }

    public decimal AmountUsd { get; init; }

    public Sales.Module.Entities.PettyCashCategory Category { get; init; }

    public bool IsCancellation { get; init; }

    /// <summary>Lote 10 (S7): obligatorio en anulaciones; liga el token al gasto exacto.</summary>
    public int? ExpenseId { get; init; }

    /// <summary>Lote 10 (S7): beneficiario normalizado y visible (no editable por el cliente).</summary>
    public string? Beneficiary { get; init; }

    /// <summary>Lote 10 (S7): concepto normalizado y visible (no editable por el cliente).</summary>
    public string? Concept { get; init; }
}

public sealed record CustomerAdvanceRefundAuthorizationContext
{
    public int CustomerId { get; init; }

    public string Currency { get; init; } = string.Empty;

    public decimal Amount { get; init; }
}

public sealed record SalesReturnExchangeCustomPriceContext
{
    public int ProductId { get; init; }

    public decimal Quantity { get; init; }

    public decimal? CustomUnitPriceUsd { get; init; }

    public decimal? CustomUnitPriceLocal { get; init; }
}

public sealed record SalesReturnAuthorizationContext
{
    public int SaleId { get; init; }

    public int ResolutionType { get; init; }

    public decimal TotalReturnedBsS { get; init; }

    public int? CustomerId { get; init; }

    public string? ExchangePriceListType { get; init; }

    public IReadOnlyList<SalesReturnLineContext>? ReturnLines { get; init; }

    public IReadOnlyList<SalesReturnExchangeCustomPriceContext>? ExchangeCustomPrices { get; init; }

    public int? RefundPayoutMethodId { get; init; }

    public string? RefundCurrencyCode { get; init; }

    public string? RefundReferenceNumber { get; init; }
}

/// <summary>Lote 10 (S1): linea devuelta ligada al hash (incluye merma y custodia liberada).</summary>
public sealed record SalesReturnLineContext
{
    public int OriginalOrderItemId { get; init; }

    public decimal GoodConditionQty { get; init; }

    public decimal DamagedMermaQty { get; init; }

    public decimal CustodyReleasedQty { get; init; }
}

public sealed record AuthorizationContextPayload(string ContextHash, string ContextJson);
