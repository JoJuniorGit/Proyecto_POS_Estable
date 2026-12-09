using System.Globalization;
using System.Text.Json;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace Desktop.Client.Sync;

/// <summary>
/// Handoff 04-B: checkout local del POS. Mantiene el carrito en memoria con los precios del
/// snapshot y, al confirmar, persiste la venta + movimientos + outbox en una sola transacción
/// SQLite. No asigna número de factura ni imprime: eso queda en el hub (D7).
/// </summary>
public sealed class OfflineSalesService
{
    /// <summary>Los borradores locales usan ids altos para no confundirse con ids del hub.</summary>
    public const int LocalSaleIdFloor = 1_500_000_000;

    private const string DefaultCustomerName = "Cliente General";
    private const string DefaultCustomerCedula = "V-00000000";
    private const decimal UnderpaymentToleranceUsd = 0.05m;

    private static readonly JsonSerializerOptions PayloadJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ILocalStore _store;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, DraftSale> _drafts = new();
    private int _nextDraftId = LocalSaleIdFloor;

    public OfflineSalesService(ILocalStore store, Func<DateTime>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static bool IsLocalSaleId(int saleId) => saleId >= LocalSaleIdFloor;

    public async Task<SaleDto> StartSaleAsync(int? cashierId, CancellationToken cancellationToken = default)
    {
        var state = await _store.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
        if (!state.HasSnapshot)
        {
            throw new InvalidOperationException(
                "Este equipo no tiene catálogo local. Vincule el dispositivo con el hub y complete la primera sincronización.");
        }

        var rate = await _store.GetCurrentRateAsync(cancellationToken).ConfigureAwait(false) ?? 0m;
        if (rate <= 0m)
        {
            throw new InvalidOperationException("No hay una tasa de cambio local. Sincronice el equipo con el hub antes de vender offline.");
        }

        var neverRoundDown = await ResolveNeverRoundDownAsync(cancellationToken).ConfigureAwait(false);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var draft = new DraftSale(++_nextDraftId, cashierId, rate, neverRoundDown);
            _drafts[draft.Id] = draft;
            return MapSale(draft);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SaleDto> AddItemAsync(
        int saleId,
        int productId,
        decimal quantity,
        decimal exchangeRate,
        decimal? customUnitPriceUsd = null,
        decimal? customUnitPriceBsS = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await _store.GetProductSaleSnapshotAsync(productId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"El producto #{productId} no existe en el catálogo local.");
        var product = snapshot.Product;
        if (product.IsDeleted || !product.IsActive)
        {
            throw new InvalidOperationException($"El producto '{product.Name}' no está disponible para la venta.");
        }

        if (product.IsCashAdvance)
        {
            throw new InvalidOperationException("El adelanto de efectivo requiere conexión con el hub.");
        }

        if (product.IsGroupHeader)
        {
            throw new InvalidOperationException($"El producto '{product.Name}' es un grupo de variantes. Seleccione una variante específica.");
        }

        var productSyncId = await _store.GetProductSyncIdAsync(productId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"El producto #{productId} no tiene identidad de sync.");
        quantity = NormalizeQuantity(product, quantity);
        var cashRule = product.RoundingRuleCashBs ?? await ResolveDefaultCashRuleAsync(cancellationToken).ConfigureAwait(false);
        var isCustomPrice = customUnitPriceUsd.HasValue || customUnitPriceBsS.HasValue;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var draft = GetDraft(saleId);
            if (exchangeRate > 0m)
            {
                draft.AppliedRate = exchangeRate;
            }

            var existing = draft.Lines.FirstOrDefault(line =>
                line.ProductLocalId == productId && line.IsCustomPrice == isCustomPrice);
            if (existing is null)
            {
                existing = new DraftLine(
                    draft.NextLineId++,
                    productId,
                    productSyncId,
                    product,
                    cashRule,
                    isCustomPrice);
                draft.Lines.Add(existing);
            }

            existing.Quantity += quantity;
            ApplyLinePrice(existing, draft, product, customUnitPriceUsd, snapshot.ActivePriceVersionSyncId);
            RecalculateTotals(draft);
            return MapSale(draft);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SaleDto> GetSaleAsync(int saleId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return MapSale(GetDraft(saleId));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SaleDto> UpdateItemQuantityAsync(int saleId, int itemId, decimal quantity, decimal exchangeRate)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var draft = GetDraft(saleId);
            var line = draft.Lines.FirstOrDefault(candidate => candidate.Id == itemId)
                ?? throw new KeyNotFoundException($"Línea #{itemId} no encontrada en la venta local.");
            if (exchangeRate > 0m)
            {
                draft.AppliedRate = exchangeRate;
            }

            var snapshot = await _store.GetProductSaleSnapshotAsync(line.ProductLocalId).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"El producto #{line.ProductLocalId} ya no está en el catálogo local.");
            var product = snapshot.Product;
            line.Quantity = NormalizeQuantity(product, quantity);
            ApplyLinePrice(line, draft, product, customUsd: null, snapshot.ActivePriceVersionSyncId);
            RecalculateTotals(draft);
            return MapSale(draft);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SaleDto> RemoveItemAsync(int saleId, int itemId, decimal exchangeRate)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var draft = GetDraft(saleId);
            if (exchangeRate > 0m)
            {
                draft.AppliedRate = exchangeRate;
            }

            draft.Lines.RemoveAll(line => line.Id == itemId);
            RecalculateTotals(draft);
            return MapSale(draft);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SaleDto> UpdatePriceListAsync(int saleId, string priceListType)
    {
        if (priceListType is not ("Retail" or "Wholesale"))
        {
            throw new ArgumentException("Tipo de lista de precios no válido. Debe ser 'Retail' o 'Wholesale'.");
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var draft = GetDraft(saleId);
            draft.PriceListType = priceListType;
            foreach (var line in draft.Lines)
            {
                var snapshot = await _store.GetProductSaleSnapshotAsync(line.ProductLocalId).ConfigureAwait(false);
                if (snapshot is not null)
                {
                    ApplyLinePrice(line, draft, snapshot.Product, customUsd: null, snapshot.ActivePriceVersionSyncId);
                }
            }

            RecalculateTotals(draft);
            return MapSale(draft);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CheckoutPreviewClientDto> GetCheckoutPreviewAsync(
        int saleId,
        decimal exchangeRate,
        IEnumerable<SalePaymentDto> payments)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var draft = GetDraft(saleId);
            if (exchangeRate > 0m)
            {
                draft.AppliedRate = exchangeRate;
                foreach (var line in draft.Lines)
                {
                    var snapshot = await _store.GetProductSaleSnapshotAsync(line.ProductLocalId).ConfigureAwait(false);
                    if (snapshot is not null)
                    {
                        ApplyLinePrice(line, draft, snapshot.Product, customUsd: null, snapshot.ActivePriceVersionSyncId);
                    }
                }

                RecalculateTotals(draft);
            }

            return BuildPreview(draft, payments?.ToList() ?? new List<SalePaymentDto>());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> CompleteSaleAsync(
        int saleId,
        decimal exchangeRate,
        IEnumerable<SalePaymentDto> payments,
        int? cashierId,
        bool isPendingPickup,
        CancellationToken cancellationToken = default)
    {
        if (isPendingPickup)
        {
            throw new InvalidOperationException("La mercancía en custodia requiere conexión con el hub.");
        }

        var paymentList = payments?.ToList() ?? new List<SalePaymentDto>();
        if (paymentList.Count == 0)
        {
            throw new ArgumentException("Agregue al menos un método de pago antes de continuar.");
        }

        var methodsById = (await _store.GetCachedPaymentMethodsAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(method => method.Id);

        OfflineSaleRecord saleRecord;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var draft = GetDraft(saleId);
            if (exchangeRate > 0m)
            {
                draft.AppliedRate = exchangeRate;
                foreach (var line in draft.Lines)
                {
                    var snapshot = await _store.GetProductSaleSnapshotAsync(line.ProductLocalId, cancellationToken).ConfigureAwait(false);
                    if (snapshot is not null)
                    {
                        ApplyLinePrice(line, draft, snapshot.Product, customUsd: null, snapshot.ActivePriceVersionSyncId);
                    }
                }

                RecalculateTotals(draft);
            }

            if (draft.Lines.Count == 0)
            {
                throw new InvalidOperationException("El carrito está vacío.");
            }

            var preview = BuildPreview(draft, paymentList);
            if (!preview.IsFullyPaid)
            {
                throw new ArgumentException(
                    "El monto ingresado no cubre la totalidad de la venta. El flujo de cobro requiere liquidación al 100%.");
            }

            var paymentRecords = new List<OfflineSalePaymentRecord>();
            foreach (var payment in paymentList)
            {
                if (!methodsById.TryGetValue(payment.PaymentMethodId, out var method))
                {
                    throw new InvalidOperationException(
                        $"El método de pago #{payment.PaymentMethodId} no está disponible offline. Sincronice el equipo y reintente.");
                }

                var currencyCode = NormalizeCurrencyCode(method.Currency) ?? (method.IsCash ? "VES" : "USD");
                paymentRecords.Add(new OfflineSalePaymentRecord(
                    method.Name,
                    Math.Round(payment.Amount, 2, MidpointRounding.AwayFromZero),
                    Math.Round(payment.AmountBsS, 2, MidpointRounding.AwayFromZero),
                    draft.AppliedRate,
                    payment.ReferenceNumber,
                    currencyCode,
                    string.Equals(currencyCode, "USD", StringComparison.Ordinal)
                        ? Math.Round(payment.Amount, 2, MidpointRounding.AwayFromZero)
                        : Math.Round(payment.AmountBsS, 2, MidpointRounding.AwayFromZero)));
            }

            saleRecord = await BuildSaleRecordAsync(draft, cashierId, paymentRecords, preview, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        await _store.SaveOfflineSaleAsync(saleRecord, cancellationToken).ConfigureAwait(false);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _drafts.Remove(saleId);
        }
        finally
        {
            _gate.Release();
        }

        // 04-B: la venta pendiente no expone número de factura (D7); el hub lo asigna al aplicar.
        return 0;
    }

    public async Task<bool> RetryLocalSaleAsync(Guid saleSyncId, CancellationToken cancellationToken = default)
        => await _store.RetryLocalSaleAsync(saleSyncId, _utcNow(), cancellationToken).ConfigureAwait(false);

    public async Task<List<SaleHistoryDto>> GetLocalHistoryAsync(
        DateTime? startDate,
        DateTime? endDate,
        string? search,
        bool includeConfirmed,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var rows = await _store.GetLocalSalesAsync(startDate, endDate, search, limit, cancellationToken).ConfigureAwait(false);
        var result = new List<SaleHistoryDto>();
        foreach (var row in rows)
        {
            if (!includeConfirmed && string.Equals(row.Status, LocalSaleStatus.Confirmed, StringComparison.Ordinal))
            {
                continue;
            }

            var detail = await _store.GetLocalSaleByLocalIdAsync(row.LocalId, cancellationToken).ConfigureAwait(false);
            if (detail is not null)
            {
                result.Add(MapHistory(detail));
            }
        }

        return result;
    }

    public async Task<SaleHistoryDto?> GetLocalHistoryDetailAsync(
        int localHistoryId,
        CancellationToken cancellationToken = default)
    {
        if (localHistoryId >= 0)
        {
            return null;
        }

        var detail = await _store.GetLocalSaleByLocalIdAsync(-localHistoryId, cancellationToken).ConfigureAwait(false);
        return detail is null ? null : MapHistory(detail);
    }

    private static SaleHistoryDto MapHistory(LocalSaleDetail detail)
    {
        var summary = detail.Summary;
        return new SaleHistoryDto
        {
            Id = -summary.LocalId,
            InvoiceNumber = summary.InvoiceNumber,
            Date = summary.OccurredAtUtc,
            BusinessDay = summary.BusinessDay,
            SyncId = summary.SyncId,
            TotalUSD = summary.TotalUsd,
            AppliedRate = summary.AppliedRate,
            TotalBsS = summary.TotalBsS,
            Status = summary.Status switch
            {
                LocalSaleStatus.Confirmed => "Completed",
                LocalSaleStatus.Quarantined => "Quarantine",
                _ => "Pending"
            },
            FinalPaidAmountBsS = summary.FinalPaidAmountBsS,
            CashierId = summary.CashierId,
            CashierName = "Caja local",
            CustomerName = summary.CustomerName,
            CustomerCedula = summary.CustomerCedula,
            Items = detail.Items.Select((item, index) => new SaleItemHistoryDto
            {
                Id = index + 1,
                ProductName = item.ProductName,
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
                UnitPriceBsS = item.UnitPriceBsS,
                SubtotalBsS = item.SubtotalBsS
            }).ToList(),
            Payments = detail.Payments.Select(payment => new PaymentDetailDto
            {
                MethodName = payment.PaymentMethodName,
                AmountBsS = payment.AmountBsS,
                Reference = payment.ReferenceNumber
            }).ToList()
        };
    }

    // ── Payload ─────────────────────────────────────────────────────────────────────────────────

    private async Task<OfflineSaleRecord> BuildSaleRecordAsync(
        DraftSale draft,
        int? cashierId,
        IReadOnlyList<OfflineSalePaymentRecord> payments,
        CheckoutPreviewClientDto preview,
        CancellationToken cancellationToken)
    {
        var occurredAtUtc = _utcNow();
        if (occurredAtUtc.Kind != DateTimeKind.Utc)
        {
            occurredAtUtc = occurredAtUtc.ToUniversalTime();
        }

        var businessDay = await _store.GetLastKnownBusinessDayAsync(cancellationToken).ConfigureAwait(false)
            ?? TimeZoneHelper.GetVenezuelaDate(occurredAtUtc);

        var items = draft.Lines.Select(MapItemRecord).ToList();
        var movements = items
            .GroupBy(item => item.ProductSyncId)
            .Select(group => new OfflineStockMovementRecord(
                Guid.CreateVersion7(),
                group.Key,
                -group.Sum(item => item.Quantity),
                "Venta sync",
                occurredAtUtc))
            .ToList();

        var finalPaidBsS = PricingCalculator.RoundToDigital(payments.Sum(payment => payment.AmountBsS));
        var payload = new
        {
            saleSyncId = draft.SyncId,
            occurredAt = occurredAtUtc.ToString("O", CultureInfo.InvariantCulture),
            businessDay = businessDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            customerSyncId = (Guid?)null,
            customerName = (string?)null,
            customerCedula = (string?)null,
            priceListType = draft.PriceListType,
            saleType = "Merchandise",
            appliedRate = draft.AppliedRate,
            subtotal = draft.Subtotal,
            totalUsd = draft.TotalUsd,
            totalBsS = draft.TotalBsS,
            subtotalBsS = draft.SubtotalBsS,
            roundingAdjustment = preview.RoundingAdjustment,
            finalPaidAmountBsS = finalPaidBsS,
            primaryCurrencyCode = "USD",
            secondaryCurrencyCode = "VES",
            monetaryMode = "Dual",
            appliedRateSource = "Bcv",
            items = draft.Lines.Select(line => new
            {
                productSyncId = line.ProductSyncId,
                productName = line.ProductName,
                quantity = line.Quantity,
                unitPrice = line.UnitPrice,
                subtotal = line.Subtotal,
                unitPriceBsS = line.UnitPriceBsS,
                subtotalBsS = line.SubtotalBsS,
                unitCostUsd = (decimal?)null,
                unitCostLocal = (decimal?)null,
                roundingRuleCashBs = line.CashRule.ToString(),
                isCustomPrice = line.IsCustomPrice,
                priceVersionSyncId = line.PriceVersionSyncId
            }),
            payments = payments.Select(payment => new
            {
                paymentMethodName = payment.PaymentMethodName,
                amount = payment.Amount,
                amountBsS = payment.AmountBsS,
                exchangeRate = payment.ExchangeRate,
                referenceNumber = payment.ReferenceNumber,
                currencyCode = payment.CurrencyCode,
                originalAmount = payment.OriginalAmount
            }),
            movements = movements.Select(movement => new
            {
                syncId = movement.SyncId,
                productSyncId = movement.ProductSyncId,
                quantityChange = movement.QuantityChange,
                reason = movement.Reason,
                movementDate = movement.MovementDateUtc.ToString("O", CultureInfo.InvariantCulture)
            })
        };

        var outbox = new LocalOutboxItem(
            Guid.CreateVersion7(),
            SyncEntityTypes.Sale,
            draft.SyncId,
            "Append",
            JsonSerializer.Serialize(payload, PayloadJsonOptions),
            null,
            occurredAtUtc,
            LocalOutboxStatus.Pending,
            0,
            null,
            null);

        return new OfflineSaleRecord(
            draft.SyncId,
            occurredAtUtc,
            businessDay,
            draft.PriceListType,
            "Merchandise",
            draft.AppliedRate,
            draft.Subtotal,
            draft.TotalUsd,
            draft.TotalBsS,
            draft.SubtotalBsS,
            preview.RoundingAdjustment,
            finalPaidBsS,
            "USD",
            "VES",
            "Dual",
            "Bcv",
            cashierId ?? draft.CashierId,
            DefaultCustomerName,
            DefaultCustomerCedula,
            null,
            items,
            payments,
            movements,
            outbox);
    }

    private static CheckoutPreviewClientDto BuildPreview(DraftSale draft, IReadOnlyList<SalePaymentDto> payments)
    {
        decimal rate = draft.AppliedRate;
        decimal totalUsd = draft.TotalUsd;
        decimal totalBsS = draft.TotalBsS;
        decimal paidUsd = 0m;
        decimal paidBsS = 0m;

        foreach (var payment in payments)
        {
            decimal paymentUsd = payment.Amount;
            decimal paymentBsS = payment.AmountBsS > 0m ? payment.AmountBsS : payment.AmountLocal;
            if (paymentUsd <= 0m && paymentBsS > 0m && rate > 0m)
            {
                paymentUsd = PricingCalculator.ToUSD(paymentBsS, rate, decimals: 4);
            }
            else if (paymentBsS <= 0m && paymentUsd > 0m && rate > 0m)
            {
                paymentBsS = PricingCalculator.ToBsS(paymentUsd, rate);
            }

            paidUsd += PricingCalculator.RoundToDigital(paymentUsd);
            paidBsS += PricingCalculator.RoundToDigital(paymentBsS);
        }

        decimal remainingUsd = Math.Max(0m, Math.Round(totalUsd - paidUsd, 2, MidpointRounding.AwayFromZero));
        decimal remainingBsS = Math.Max(0m, PricingCalculator.RoundToDigital(totalBsS - paidBsS));
        bool isFullyPaid = !(remainingUsd > UnderpaymentToleranceUsd && remainingBsS > UnderpaymentToleranceUsd * rate);
        decimal roundingAdjustment = remainingUsd <= 0.01m
            ? PricingCalculator.RoundToDigital(paidBsS - totalBsS)
            : 0m;

        decimal changeBsS = 0m;
        decimal changeUsd = 0m;
        decimal paidExcess = PricingCalculator.RoundToDigital(paidBsS - totalBsS);
        if (paidExcess > UnderpaymentToleranceUsd * rate)
        {
            changeBsS = paidExcess;
            changeUsd = PricingCalculator.ToUSD(changeBsS, rate);
        }

        return new CheckoutPreviewClientDto
        {
            TotalUSD = totalUsd,
            TotalBsS = totalBsS,
            TotalPaidUSD = paidUsd,
            TotalPaidBsS = paidBsS,
            RemainingBalanceUSD = remainingUsd,
            RemainingBalanceBsS = remainingBsS,
            RoundingAdjustment = roundingAdjustment,
            ChangeDueUSD = changeUsd,
            ChangeDueBsS = changeBsS,
            IsFullyPaid = isFullyPaid
        };
    }

    // ── Líneas y totales ────────────────────────────────────────────────────────────────────────

    private static decimal NormalizeQuantity(ProductDto product, decimal quantity)
    {
        if (quantity <= 0m)
        {
            throw new ArgumentException("La cantidad debe ser mayor a cero.", nameof(quantity));
        }

        return product.IsFractional
            ? Math.Round(quantity, 3, MidpointRounding.AwayFromZero)
            : Math.Max(1m, Math.Truncate(quantity));
    }

    private async Task<RoundingRuleType> ResolveDefaultCashRuleAsync(CancellationToken cancellationToken)
    {
        var value = await _store.GetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultCashBsRoundingRule, cancellationToken)
            .ConfigureAwait(false);
        return Enum.TryParse<RoundingRuleType>(value, ignoreCase: true, out var rule) && Enum.IsDefined(rule)
            ? rule
            : RoundingRuleType.ExactMath;
    }

    private async Task<bool> ResolveNeverRoundDownAsync(CancellationToken cancellationToken)
    {
        var value = await _store.GetSettingAsync(
            Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor,
            cancellationToken).ConfigureAwait(false);
        return !bool.TryParse(value, out var enforceFloor) || enforceFloor;
    }

    private static void ApplyLinePrice(
        DraftLine line,
        DraftSale draft,
        ProductDto product,
        decimal? customUsd,
        Guid? priceVersionSyncId)
    {
        var retailPrice = product.PriceRetailUSD > 0m ? product.PriceRetailUSD : product.PriceUSD;
        var wholesalePrice = product.PriceWholesaleUSD > 0m ? product.PriceWholesaleUSD : retailPrice;
        var minWholesale = product.MinWholesaleQuantity > 0m ? product.MinWholesaleQuantity : 6m;

        decimal unitPrice;
        if (line.IsCustomPrice)
        {
            unitPrice = customUsd ?? retailPrice;
            line.IsWholesaleApplied = false;
        }
        else if (string.Equals(draft.PriceListType, "Wholesale", StringComparison.OrdinalIgnoreCase)
                 && product.HasWholesale
                 && line.Quantity >= minWholesale)
        {
            unitPrice = wholesalePrice;
            line.IsWholesaleApplied = true;
        }
        else
        {
            unitPrice = retailPrice;
            line.IsWholesaleApplied = false;
        }

        // 06-B (A): la versión que produjo este precio viaja al hub. La línea manual no la necesita:
        // su gate es Admin/Manager y el hub no la compara contra el catálogo.
        line.PriceVersionSyncId = line.IsCustomPrice ? null : priceVersionSyncId;

        // El Bs.S del precio manual se recalcula con el techo canónico, igual que el backend; la
        // pata local que tipea el cajero es solo una ayuda de entrada.
        line.UnitPrice = Math.Round(unitPrice, 4, MidpointRounding.AwayFromZero);
        line.UnitPriceBsS = EffectivePriceVesHelper.EffectiveBsS(
            line.UnitPrice,
            draft.AppliedRate,
            line.IsCustomPrice ? null : line.CashRule,
            draft.NeverRoundDown);
        line.Subtotal = Math.Round(line.Quantity * line.UnitPrice, 4, MidpointRounding.AwayFromZero);
        line.SubtotalBsS = PricingCalculator.RoundToDigital(line.Quantity * line.UnitPriceBsS);
    }

    private static void RecalculateTotals(DraftSale draft)
    {
        draft.Subtotal = Math.Round(draft.Lines.Sum(line => line.Subtotal), 4, MidpointRounding.AwayFromZero);
        draft.SubtotalBsS = PricingCalculator.RoundToDigital(draft.Lines.Sum(line => line.SubtotalBsS));
        draft.TotalUsd = Math.Round(draft.Subtotal, 2, MidpointRounding.AwayFromZero);
        draft.TotalBsS = PricingCalculator.RoundToDigital(draft.SubtotalBsS);
    }

    private DraftSale GetDraft(int saleId)
        => _drafts.TryGetValue(saleId, out var draft)
            ? draft
            : throw new KeyNotFoundException($"Venta local #{saleId} no encontrada.");

    // ── Mapeo a DTO del carrito ────────────────────────────────────────────────────────────────

    private static SaleDto MapSale(DraftSale draft) => new()
    {
        Id = draft.Id,
        Date = DateTime.UtcNow,
        Status = "Pending",
        Subtotal = draft.Subtotal,
        TotalUSD = draft.TotalUsd,
        EffectiveTotalUSD = draft.TotalUsd,
        AppliedRate = draft.AppliedRate,
        TotalBsS = draft.TotalBsS,
        SubtotalBsS = draft.SubtotalBsS,
        CashierId = draft.CashierId,
        CustomerName = DefaultCustomerName,
        CustomerCedula = DefaultCustomerCedula,
        DeliveryStatus = "PendingPickup",
        PriceListType = draft.PriceListType,
        Items = draft.Lines.Select(MapSaleItem).ToList(),
        Payments = new List<Core.DTOs.SalePaymentDto>()
    };

    private static SaleItemDto MapSaleItem(DraftLine line) => new()
    {
        Id = line.Id,
        ProductId = line.ProductLocalId,
        ProductName = line.ProductName,
        Quantity = line.Quantity,
        IsFractional = line.IsFractional,
        UnitOfMeasure = line.UnitOfMeasure,
        UnitPrice = line.UnitPrice,
        Subtotal = line.Subtotal,
        UnitPriceBsS = line.UnitPriceBsS,
        SubtotalBsS = line.SubtotalBsS,
        IsWholesaleApplied = line.IsWholesaleApplied,
        IsCustomPrice = line.IsCustomPrice,
        RoundingRuleCashBs = line.CashRule
    };

    private static OfflineSaleItemRecord MapItemRecord(DraftLine line) => new(
        line.ProductLocalId,
        line.ProductSyncId,
        line.ProductName,
        line.Quantity,
        line.UnitPrice,
        line.Subtotal,
        line.UnitPriceBsS,
        line.SubtotalBsS,
        // El snapshot local no expone costo (04-A). Enviar null deja que el hub use el costo
        // canónico del producto (`SaleSyncHandler` hace `item.UnitCostUsd ?? product.CostPriceUSD`);
        // mandar el 0 local corrompería la rentabilidad de la venta.
        null,
        null,
        line.CashRule.ToString(),
        line.IsCustomPrice);

    private static string? NormalizeCurrencyCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToUpperInvariant();
        return normalized switch
        {
            "BS" or "BS.S" or "BSS" => "VES",
            _ => normalized.Length <= 3 ? normalized : null
        };
    }

    private sealed class DraftSale
    {
        public DraftSale(int id, int? cashierId, decimal appliedRate, bool neverRoundDown)
        {
            Id = id;
            CashierId = cashierId;
            AppliedRate = appliedRate;
            NeverRoundDown = neverRoundDown;
        }

        public int Id { get; }
        public Guid SyncId { get; } = Guid.CreateVersion7();
        public int? CashierId { get; }
        public decimal AppliedRate { get; set; }
        public bool NeverRoundDown { get; }
        public string PriceListType { get; set; } = "Retail";
        public List<DraftLine> Lines { get; } = new();
        public int NextLineId { get; set; } = 1;
        public decimal Subtotal { get; set; }
        public decimal SubtotalBsS { get; set; }
        public decimal TotalUsd { get; set; }
        public decimal TotalBsS { get; set; }
    }

    private sealed class DraftLine
    {
        public DraftLine(
            int id,
            int productLocalId,
            Guid productSyncId,
            ProductDto product,
            RoundingRuleType cashRule,
            bool isCustomPrice)
        {
            Id = id;
            ProductLocalId = productLocalId;
            ProductSyncId = productSyncId;
            ProductName = product.Name;
            IsFractional = product.IsFractional;
            UnitOfMeasure = product.UnitOfMeasure;
            CashRule = cashRule;
            IsCustomPrice = isCustomPrice;
        }

        public int Id { get; }
        public int ProductLocalId { get; }
        public Guid ProductSyncId { get; }
        public string ProductName { get; }
        public bool IsFractional { get; }
        public UnitOfMeasureType UnitOfMeasure { get; }
        public RoundingRuleType CashRule { get; }
        public bool IsCustomPrice { get; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal UnitPriceBsS { get; set; }
        public decimal Subtotal { get; set; }
        public decimal SubtotalBsS { get; set; }
        public bool IsWholesaleApplied { get; set; }
        /// <summary>06-B (A): versión de precio usada por la línea no manual.</summary>
        public Guid? PriceVersionSyncId { get; set; }
    }
}
