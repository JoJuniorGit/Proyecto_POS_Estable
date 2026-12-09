using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Sales.Module.Entities;

namespace Backend.API.Services.Sync;

internal sealed record OfflineSaleItem(
    Guid ProductSyncId,
    string? ProductName,
    decimal Quantity,
    decimal UnitPrice,
    decimal Subtotal,
    decimal UnitPriceBsS,
    decimal SubtotalBsS,
    decimal? UnitCostUsd,
    decimal? UnitCostLocal,
    RoundingRuleType? RoundingRuleCashBs,
    bool IsCustomPrice,
    Guid? PriceVersionSyncId);

internal sealed record OfflineSalePayment(
    string PaymentMethodName,
    decimal Amount,
    decimal AmountBsS,
    decimal ExchangeRate,
    string? ReferenceNumber,
    string? CurrencyCode,
    decimal? OriginalAmount);

internal sealed record OfflineSaleMovement(
    Guid SyncId,
    Guid ProductSyncId,
    decimal QuantityChange,
    string Reason,
    DateTime? MovementDateUtc);

/// <summary>
/// Handoff 03: lectura defensiva del payload de una venta offline. El hub no confía en IDs
/// locales ni en el reloj del dispositivo: valida la aritmética interna (precio × cantidad,
/// totales y cobertura de pagos), exige identidades de sync y normaliza el payload a un JSON
/// canónico cuyo hash distingue el replay idéntico del mismo SyncId con contenido distinto.
/// Los snapshots de precio/tasa se conservan como históricos (no se reprecian contra el catálogo
/// actual); el producto y el método de pago se resuelven por identidad del hub.
/// Handoff 06-B (A): cada línea no manual viaja con <c>priceVersionSyncId</c>; el handler valida
/// que la versión pertenezca al producto y que el precio coincida con ella.
/// </summary>
internal sealed class OfflineSalePayload
{
    private const int MaxItems = 200;
    private const int MaxPayments = 20;
    private const int MaxMovements = 500;
    private const decimal MaxMoney = 1_000_000m;
    private const decimal MaxQuantity = 1_000_000m;
    private const decimal UsdTolerance = 0.05m;
    private const decimal LineTolerance = 0.01m;
    private static readonly DateTime MinOccurredAt = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public DateTime OccurredAtUtc { get; private init; }

    public DateOnly? DeclaredBusinessDay { get; private init; }

    public Guid? CustomerSyncId { get; private init; }

    public string? CustomerName { get; private init; }

    public string? CustomerCedula { get; private init; }

    public string PriceListType { get; private init; } = "Retail";

    public SaleType SaleType { get; private init; } = SaleType.Merchandise;

    public decimal AppliedRate { get; private init; }

    public decimal Subtotal { get; private init; }

    public decimal TotalUsd { get; private init; }

    public decimal TotalBsS { get; private init; }

    public decimal SubtotalBsS { get; private init; }

    public decimal RoundingAdjustment { get; private init; }

    public decimal FinalPaidAmountBsS { get; private init; }

    public string PrimaryCurrencyCode { get; private init; } = "USD";

    public string? SecondaryCurrencyCode { get; private init; } = "VES";

    public string MonetaryMode { get; private init; } = "Dual";

    public string? AppliedRateSource { get; private init; }

    public List<OfflineSaleItem> Items { get; private init; } = new();

    public List<OfflineSalePayment> Payments { get; private init; } = new();

    public List<OfflineSaleMovement> Movements { get; private init; } = new();

    /// <summary>JSON canónico validado; se persiste en el journal como payload del cambio.</summary>
    public string CanonicalJson { get; private init; } = "{}";

    public string Hash { get; private init; } = string.Empty;

    public static bool TryRead(
        JsonElement payload,
        DateTime nowUtc,
        out OfflineSalePayload result,
        out string error)
    {
        result = null!;
        error = string.Empty;
        var p = payload;

        var occurredAt = CatalogSyncPayload.GetDateTimeUtc(p, "occurredAt");
        if (occurredAt is null)
        {
            error = "occurredAt es obligatorio (ISO 8601 UTC).";
            return false;
        }

        if (occurredAt.Value < MinOccurredAt)
        {
            error = "occurredAt no es una fecha válida.";
            return false;
        }

        // El reloj del dispositivo nunca manda sobre el del hub: una venta futura se acota a la
        // hora del servidor (mismo criterio del cierre con cutoff). El día de negocio se recalcula.
        var effectiveOccurredAt = occurredAt.Value > nowUtc ? nowUtc : occurredAt.Value;

        var businessDayRaw = CatalogSyncPayload.GetString(p, "businessDay");
        if (string.IsNullOrWhiteSpace(businessDayRaw)
            || !DateOnly.TryParseExact(
                businessDayRaw.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var declaredBusinessDay))
        {
            error = "businessDay es obligatorio con formato yyyy-MM-dd.";
            return false;
        }

        var priceListType = NormalizePriceListType(CatalogSyncPayload.GetString(p, "priceListType"));
        if (priceListType is null)
        {
            error = "priceListType debe ser Retail o Wholesale.";
            return false;
        }

        if (!TryParseSaleType(CatalogSyncPayload.GetString(p, "saleType"), out var saleType, out error))
        {
            return false;
        }

        var appliedRate = CatalogSyncPayload.GetDecimal(p, "appliedRate");
        if (appliedRate is null or <= 0m or > MaxMoney)
        {
            error = "appliedRate es obligatorio y debe ser mayor a 0.";
            return false;
        }

        if (!TryReadItems(p, out var items, out error))
        {
            return false;
        }

        if (!TryReadPayments(p, appliedRate.Value, out var payments, out error))
        {
            return false;
        }

        if (!TryReadMovements(p, out var movements, out error))
        {
            return false;
        }

        var computedSubtotal = Math.Round(items.Sum(item => item.Subtotal), 4, MidpointRounding.AwayFromZero);
        var subtotal = CatalogSyncPayload.GetDecimal(p, "subtotal") ?? computedSubtotal;
        if (subtotal < 0m || subtotal > MaxMoney || Math.Abs(subtotal - computedSubtotal) > LineTolerance)
        {
            error = "subtotal no coincide con la suma de las líneas.";
            return false;
        }

        var computedSubtotalBsS = PricingCalculator.RoundToDigital(items.Sum(item => item.SubtotalBsS));
        var subtotalBsS = CatalogSyncPayload.GetDecimal(p, "subtotalBsS") ?? computedSubtotalBsS;
        if (subtotalBsS < 0m || subtotalBsS > MaxMoney * appliedRate.Value
            || Math.Abs(subtotalBsS - computedSubtotalBsS) > UsdTolerance)
        {
            error = "subtotalBsS no coincide con la suma de las líneas.";
            return false;
        }

        var totalUsd = CatalogSyncPayload.GetDecimal(p, "totalUsd") ?? subtotal;
        var expectedTotalUsd = Math.Round(subtotal, 2, MidpointRounding.AwayFromZero);
        if (totalUsd < 0m || Math.Abs(totalUsd - expectedTotalUsd) > LineTolerance)
        {
            error = "totalUsd no coincide con el subtotal.";
            return false;
        }

        var totalBsS = CatalogSyncPayload.GetDecimal(p, "totalBsS") ?? subtotalBsS;
        var expectedTotalBsS = PricingCalculator.RoundToDigital(subtotalBsS);
        if (totalBsS < 0m || Math.Abs(totalBsS - expectedTotalBsS) > UsdTolerance)
        {
            error = "totalBsS no coincide con el subtotal en Bs.S.";
            return false;
        }

        var roundingAdjustment = CatalogSyncPayload.GetDecimal(p, "roundingAdjustment") ?? 0m;
        if (Math.Abs(roundingAdjustment) > MaxMoney)
        {
            error = "roundingAdjustment no es válido.";
            return false;
        }

        if (!HasPaymentCoverage(payments, totalUsd, totalBsS, appliedRate.Value))
        {
            error = "Los pagos no cubren el total de la venta (USD y Bs.S).";
            return false;
        }

        var paidBsS = PricingCalculator.RoundToDigital(payments.Sum(payment =>
            payment.AmountBsS > 0m ? payment.AmountBsS : PricingCalculator.ToBsS(payment.Amount, appliedRate.Value)));
        var finalPaidAmountBsS = CatalogSyncPayload.GetDecimal(p, "finalPaidAmountBsS") ?? paidBsS;
        if (finalPaidAmountBsS < 0m || Math.Abs(finalPaidAmountBsS - paidBsS) > UsdTolerance)
        {
            error = "finalPaidAmountBsS no coincide con la suma de los pagos.";
            return false;
        }

        if (!ValidateMovementsAgainstItems(items, movements, out error))
        {
            return false;
        }

        var customerName = TrimToLength(CatalogSyncPayload.GetString(p, "customerName"), 150);
        var customerCedula = TrimToLength(CatalogSyncPayload.GetString(p, "customerCedula"), 20);

        var data = new OfflineSalePayload
        {
            OccurredAtUtc = effectiveOccurredAt,
            DeclaredBusinessDay = declaredBusinessDay,
            CustomerSyncId = CatalogSyncPayload.GetGuid(p, "customerSyncId"),
            CustomerName = customerName,
            CustomerCedula = customerCedula,
            PriceListType = priceListType,
            SaleType = saleType,
            AppliedRate = Math.Round(appliedRate.Value, 4, MidpointRounding.AwayFromZero),
            Subtotal = subtotal,
            TotalUsd = totalUsd,
            TotalBsS = totalBsS,
            SubtotalBsS = subtotalBsS,
            RoundingAdjustment = roundingAdjustment,
            FinalPaidAmountBsS = finalPaidAmountBsS,
            PrimaryCurrencyCode = NormalizeCurrencyCode(CatalogSyncPayload.GetString(p, "primaryCurrencyCode"), "USD"),
            SecondaryCurrencyCode = NormalizeCurrencyCode(CatalogSyncPayload.GetString(p, "secondaryCurrencyCode"), "VES"),
            MonetaryMode = NormalizeMonetaryMode(CatalogSyncPayload.GetString(p, "monetaryMode")),
            AppliedRateSource = TrimToLength(CatalogSyncPayload.GetString(p, "appliedRateSource"), 16),
            Items = items,
            Payments = payments,
            Movements = movements
        };

        var canonicalJson = BuildCanonicalJson(data);
        result = new OfflineSalePayload
        {
            OccurredAtUtc = data.OccurredAtUtc,
            DeclaredBusinessDay = data.DeclaredBusinessDay,
            CustomerSyncId = data.CustomerSyncId,
            CustomerName = data.CustomerName,
            CustomerCedula = data.CustomerCedula,
            PriceListType = data.PriceListType,
            SaleType = data.SaleType,
            AppliedRate = data.AppliedRate,
            Subtotal = data.Subtotal,
            TotalUsd = data.TotalUsd,
            TotalBsS = data.TotalBsS,
            SubtotalBsS = data.SubtotalBsS,
            RoundingAdjustment = data.RoundingAdjustment,
            FinalPaidAmountBsS = data.FinalPaidAmountBsS,
            PrimaryCurrencyCode = data.PrimaryCurrencyCode,
            SecondaryCurrencyCode = data.SecondaryCurrencyCode,
            MonetaryMode = data.MonetaryMode,
            AppliedRateSource = data.AppliedRateSource,
            Items = data.Items,
            Payments = data.Payments,
            Movements = data.Movements,
            CanonicalJson = canonicalJson,
            Hash = ComputeHash(canonicalJson)
        };
        return true;
    }

    private static bool TryReadItems(JsonElement payload, out List<OfflineSaleItem> items, out string error)
    {
        items = new List<OfflineSaleItem>();
        error = string.Empty;

        if (!CatalogSyncPayload.TryGetProperty(payload, "items", out var itemsElement)
            || itemsElement.ValueKind != JsonValueKind.Array)
        {
            error = "items es obligatorio.";
            return false;
        }

        foreach (var itemElement in itemsElement.EnumerateArray())
        {
            if (itemElement.ValueKind != JsonValueKind.Object)
            {
                error = "Cada línea de items debe ser un objeto.";
                return false;
            }

            var productSyncId = CatalogSyncPayload.GetGuid(itemElement, "productSyncId");
            if (productSyncId is null)
            {
                error = "items[].productSyncId es obligatorio.";
                return false;
            }

            var quantity = CatalogSyncPayload.GetDecimal(itemElement, "quantity");
            if (quantity is null or <= 0m or > MaxQuantity)
            {
                error = $"items[].quantity debe estar entre 0 y {MaxQuantity.ToString(CultureInfo.InvariantCulture)}.";
                return false;
            }

            var unitPrice = CatalogSyncPayload.GetDecimal(itemElement, "unitPrice");
            if (unitPrice is null or < 0m or > MaxMoney)
            {
                error = $"items[].unitPrice debe estar entre 0 y {MaxMoney.ToString(CultureInfo.InvariantCulture)}.";
                return false;
            }

            var computedSubtotal = Math.Round(quantity.Value * unitPrice.Value, 4, MidpointRounding.AwayFromZero);
            var subtotal = CatalogSyncPayload.GetDecimal(itemElement, "subtotal") ?? computedSubtotal;
            if (subtotal < 0m || Math.Abs(subtotal - computedSubtotal) > LineTolerance)
            {
                error = $"items[].subtotal no coincide con cantidad × unitPrice ({productSyncId}).";
                return false;
            }

            var unitPriceBsS = CatalogSyncPayload.GetDecimal(itemElement, "unitPriceBsS");
            if (unitPriceBsS is < 0m or > MaxMoney)
            {
                error = "items[].unitPriceBsS no es válido.";
                return false;
            }

            var effectiveUnitPriceBsS = unitPriceBsS ?? 0m;
            var computedSubtotalBsS = PricingCalculator.RoundToDigital(quantity.Value * effectiveUnitPriceBsS);
            var subtotalBsS = CatalogSyncPayload.GetDecimal(itemElement, "subtotalBsS") ?? computedSubtotalBsS;
            if (subtotalBsS < 0m || Math.Abs(subtotalBsS - computedSubtotalBsS) > UsdTolerance)
            {
                error = $"items[].subtotalBsS no coincide con cantidad × unitPriceBsS ({productSyncId}).";
                return false;
            }

            var unitCostUsd = CatalogSyncPayload.GetDecimal(itemElement, "unitCostUsd");
            var unitCostLocal = CatalogSyncPayload.GetDecimal(itemElement, "unitCostLocal");
            if (unitCostUsd is < 0m or > MaxMoney || unitCostLocal is < 0m or > MaxMoney * MaxMoney)
            {
                error = "items[].unitCost no es válido.";
                return false;
            }

            RoundingRuleType? cashRule = null;
            var roundingRuleName = CatalogSyncPayload.GetString(itemElement, "roundingRuleCashBs");
            if (!string.IsNullOrWhiteSpace(roundingRuleName))
            {
                if (!Enum.TryParse<RoundingRuleType>(roundingRuleName, ignoreCase: true, out var parsedRule)
                    || !Enum.IsDefined(typeof(RoundingRuleType), parsedRule))
                {
                    error = "items[].roundingRuleCashBs no es un RoundingRuleType válido.";
                    return false;
                }

                cashRule = parsedRule;
            }

            items.Add(new OfflineSaleItem(
                productSyncId.Value,
                TrimToLength(CatalogSyncPayload.GetString(itemElement, "productName"), 100),
                quantity.Value,
                unitPrice.Value,
                subtotal,
                effectiveUnitPriceBsS,
                subtotalBsS,
                unitCostUsd,
                unitCostLocal,
                cashRule,
                CatalogSyncPayload.GetBool(itemElement, "isCustomPrice"),
                CatalogSyncPayload.GetGuid(itemElement, "priceVersionSyncId")));
        }

        if (items.Count == 0 || items.Count > MaxItems)
        {
            error = $"items debe tener entre 1 y {MaxItems} líneas.";
            return false;
        }

        return true;
    }

    private static bool TryReadPayments(
        JsonElement payload,
        decimal appliedRate,
        out List<OfflineSalePayment> payments,
        out string error)
    {
        payments = new List<OfflineSalePayment>();
        error = string.Empty;

        if (!CatalogSyncPayload.TryGetProperty(payload, "payments", out var paymentsElement)
            || paymentsElement.ValueKind != JsonValueKind.Array)
        {
            error = "payments es obligatorio.";
            return false;
        }

        foreach (var paymentElement in paymentsElement.EnumerateArray())
        {
            if (paymentElement.ValueKind != JsonValueKind.Object)
            {
                error = "Cada pago debe ser un objeto.";
                return false;
            }

            var methodName = TrimToLength(CatalogSyncPayload.GetString(paymentElement, "paymentMethodName"), 150);
            if (string.IsNullOrWhiteSpace(methodName))
            {
                error = "payments[].paymentMethodName es obligatorio.";
                return false;
            }

            var amount = CatalogSyncPayload.GetDecimal(paymentElement, "amount");
            if (amount is null or < 0m or > MaxMoney)
            {
                error = "payments[].amount no es válido.";
                return false;
            }

            var amountBsS = CatalogSyncPayload.GetDecimal(paymentElement, "amountBsS");
            if (amountBsS is < 0m or > MaxMoney * MaxMoney)
            {
                error = "payments[].amountBsS no es válido.";
                return false;
            }

            var rate = CatalogSyncPayload.GetDecimal(paymentElement, "exchangeRate") ?? appliedRate;
            if (rate <= 0m || rate > MaxMoney)
            {
                error = "payments[].exchangeRate no es válido.";
                return false;
            }

            payments.Add(new OfflineSalePayment(
                methodName!,
                amount.Value,
                amountBsS ?? PricingCalculator.ToBsS(amount.Value, rate),
                rate,
                TrimToLength(CatalogSyncPayload.GetString(paymentElement, "referenceNumber"), 100),
                TrimToLength(CatalogSyncPayload.GetString(paymentElement, "currencyCode"), 10),
                CatalogSyncPayload.GetDecimal(paymentElement, "originalAmount")));
        }

        if (payments.Count == 0 || payments.Count > MaxPayments)
        {
            error = $"payments debe tener entre 1 y {MaxPayments} pagos.";
            return false;
        }

        return true;
    }

    private static bool TryReadMovements(JsonElement payload, out List<OfflineSaleMovement> movements, out string error)
    {
        movements = new List<OfflineSaleMovement>();
        error = string.Empty;

        if (!CatalogSyncPayload.TryGetProperty(payload, "movements", out var movementsElement)
            || movementsElement.ValueKind != JsonValueKind.Array)
        {
            // Los dispositivos pueden omitirlos: el hub deriva un movimiento por línea vendida.
            return true;
        }

        foreach (var movementElement in movementsElement.EnumerateArray())
        {
            if (movementElement.ValueKind != JsonValueKind.Object)
            {
                error = "Cada movimiento debe ser un objeto.";
                return false;
            }

            var syncId = CatalogSyncPayload.GetGuid(movementElement, "syncId");
            if (syncId is null)
            {
                error = "movements[].syncId es obligatorio.";
                return false;
            }

            var productSyncId = CatalogSyncPayload.GetGuid(movementElement, "productSyncId");
            if (productSyncId is null)
            {
                error = "movements[].productSyncId es obligatorio.";
                return false;
            }

            var quantityChange = CatalogSyncPayload.GetDecimal(movementElement, "quantityChange");
            if (quantityChange is null or 0m || Math.Abs(quantityChange.Value) > MaxQuantity)
            {
                error = "movements[].quantityChange debe ser distinto de 0.";
                return false;
            }

            movements.Add(new OfflineSaleMovement(
                syncId.Value,
                productSyncId.Value,
                quantityChange.Value,
                TrimToLength(CatalogSyncPayload.GetString(movementElement, "reason"), 200) ?? string.Empty,
                CatalogSyncPayload.GetDateTimeUtc(movementElement, "movementDate")));
        }

        if (movements.Count > MaxMovements)
        {
            error = $"movements no puede exceder {MaxMovements} registros.";
            return false;
        }

        var duplicateSyncId = movements
            .GroupBy(movement => movement.SyncId)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateSyncId is not null)
        {
            error = $"movements[].syncId repetido: {duplicateSyncId.Key}.";
            return false;
        }

        return true;
    }

    private static bool ValidateMovementsAgainstItems(
        IReadOnlyCollection<OfflineSaleItem> items,
        IReadOnlyCollection<OfflineSaleMovement> movements,
        out string error)
    {
        error = string.Empty;
        if (movements.Count == 0)
        {
            return true;
        }

        var soldByProduct = items
            .GroupBy(item => item.ProductSyncId)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Quantity));

        var movedByProduct = movements
            .GroupBy(movement => movement.ProductSyncId)
            .ToDictionary(group => group.Key, group => group.Sum(movement => movement.QuantityChange));

        if (movedByProduct.Keys.Any(productSyncId => !soldByProduct.ContainsKey(productSyncId)))
        {
            error = "movements incluye un productSyncId que no pertenece a la venta.";
            return false;
        }

        foreach (var (productSyncId, soldQuantity) in soldByProduct)
        {
            var moved = movedByProduct.TryGetValue(productSyncId, out var quantity) ? quantity : 0m;
            if (Math.Abs(moved + soldQuantity) > 0.0001m)
            {
                error = $"movements no descuenta la cantidad vendida del producto {productSyncId}.";
                return false;
            }
        }

        return true;
    }

    private static bool HasPaymentCoverage(
        IReadOnlyCollection<OfflineSalePayment> payments,
        decimal totalUsd,
        decimal totalBsS,
        decimal appliedRate)
    {
        if (totalUsd == 0m && totalBsS == 0m)
        {
            return true;
        }

        var paidUsd = Math.Round(payments.Sum(payment => payment.Amount), 2, MidpointRounding.AwayFromZero);
        var paidBsS = PricingCalculator.RoundToDigital(payments.Sum(payment =>
            payment.AmountBsS > 0m ? payment.AmountBsS : PricingCalculator.ToBsS(payment.Amount, appliedRate)));

        var remainingUsd = Math.Round(totalUsd - paidUsd, 2, MidpointRounding.AwayFromZero);
        var remainingBsS = PricingCalculator.RoundToDigital(totalBsS - paidBsS);

        // Mismo contrato dual del checkout: falta cobertura solo si no alcanza en AMBOS dominios.
        return remainingUsd <= UsdTolerance || remainingBsS <= UsdTolerance * appliedRate;
    }

    private static bool TryParseSaleType(string? value, out SaleType saleType, out string error)
    {
        saleType = SaleType.Merchandise;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!Enum.TryParse<SaleType>(value, ignoreCase: true, out saleType)
            || !Enum.IsDefined(saleType))
        {
            error = "saleType debe ser Merchandise o Service.";
            return false;
        }

        // D12/v1: el adelanto de efectivo exige caja, comisión y productos de servicio locales;
        // queda fuera del alcance offline hasta que un handoff lo defina.
        if (saleType == SaleType.CashAdvance)
        {
            error = "saleType CashAdvance no está soportado por sync en v1.";
            return false;
        }

        return true;
    }

    private static string? NormalizePriceListType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Retail";
        }

        if (string.Equals(value.Trim(), "Retail", StringComparison.OrdinalIgnoreCase))
        {
            return "Retail";
        }

        if (string.Equals(value.Trim(), "Wholesale", StringComparison.OrdinalIgnoreCase))
        {
            return "Wholesale";
        }

        return null;
    }

    private static string NormalizeCurrencyCode(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var normalized = value.Trim().ToUpperInvariant();
        return normalized.Length <= 3 ? normalized : fallback;
    }

    private static string NormalizeMonetaryMode(string? value)
        => string.Equals(value?.Trim(), "Single", StringComparison.OrdinalIgnoreCase) ? "Single" : "Dual";

    private static string? TrimToLength(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : null;
    }

    private static string BuildCanonicalJson(OfflineSalePayload data)
    {
        var canonical = new
        {
            occurredAt = data.OccurredAtUtc.ToString("O", CultureInfo.InvariantCulture),
            businessDay = data.DeclaredBusinessDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            customerSyncId = data.CustomerSyncId,
            customerName = data.CustomerName,
            customerCedula = data.CustomerCedula,
            priceListType = data.PriceListType,
            saleType = data.SaleType.ToString(),
            appliedRate = Normalize(data.AppliedRate),
            subtotal = Normalize(data.Subtotal),
            totalUsd = Normalize(data.TotalUsd),
            totalBsS = Normalize(data.TotalBsS),
            subtotalBsS = Normalize(data.SubtotalBsS),
            roundingAdjustment = Normalize(data.RoundingAdjustment),
            finalPaidAmountBsS = Normalize(data.FinalPaidAmountBsS),
            primaryCurrencyCode = data.PrimaryCurrencyCode,
            secondaryCurrencyCode = data.SecondaryCurrencyCode,
            monetaryMode = data.MonetaryMode,
            appliedRateSource = data.AppliedRateSource,
            items = data.Items.Select(item => new
            {
                productSyncId = item.ProductSyncId,
                productName = item.ProductName,
                quantity = Normalize(item.Quantity),
                unitPrice = Normalize(item.UnitPrice),
                subtotal = Normalize(item.Subtotal),
                unitPriceBsS = Normalize(item.UnitPriceBsS),
                subtotalBsS = Normalize(item.SubtotalBsS),
                unitCostUsd = item.UnitCostUsd is null ? (decimal?)null : Normalize(item.UnitCostUsd.Value),
                unitCostLocal = item.UnitCostLocal is null ? (decimal?)null : Normalize(item.UnitCostLocal.Value),
                roundingRuleCashBs = item.RoundingRuleCashBs?.ToString(),
                isCustomPrice = item.IsCustomPrice,
                priceVersionSyncId = item.PriceVersionSyncId
            }),
            payments = data.Payments.Select(payment => new
            {
                paymentMethodName = payment.PaymentMethodName,
                amount = Normalize(payment.Amount),
                amountBsS = Normalize(payment.AmountBsS),
                exchangeRate = Normalize(payment.ExchangeRate),
                referenceNumber = payment.ReferenceNumber,
                currencyCode = payment.CurrencyCode,
                originalAmount = payment.OriginalAmount is null ? (decimal?)null : Normalize(payment.OriginalAmount.Value)
            }),
            movements = data.Movements
                .OrderBy(movement => movement.SyncId)
                .Select(movement => new
                {
                    syncId = movement.SyncId,
                    productSyncId = movement.ProductSyncId,
                    quantityChange = Normalize(movement.QuantityChange),
                    reason = movement.Reason,
                    movementDate = movement.MovementDateUtc?.ToString("O", CultureInfo.InvariantCulture)
                })
        };

        return JsonSerializer.Serialize(canonical);
    }

    /// <summary>Normaliza la escala decimal (10.00 y 10.0 producen el mismo hash).</summary>
    private static decimal Normalize(decimal value) => value / 1.000000000000000000000000000000000m;

    private static string ComputeHash(string canonicalJson)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson))).ToLowerInvariant();
}
