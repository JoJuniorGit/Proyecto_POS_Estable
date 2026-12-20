using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class SalesService
{
    public async Task<SaleDto> UpdateExchangeRateAsync(int saleId, decimal exchangeRate, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        int retryAttempt = 0;
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (retryAttempt++ > 0)
            {
                _context.ChangeTracker.Clear();
            }

            // Lote 14A (S4): an OnHold sale updates rate and recalculates under the same (2, saleId)
            // advisory lock as the payment flows; the sale read happens after the lock.
            await using var transaction = await TryBeginOnHoldEditTransactionAsync(saleId, cancellationToken);

            var sale = await GetSaleEntityAsync(saleId);
            EnsureHoldClaimAccess(sale, actingUserId);
            if (sale.Status != SaleStatus.Pending && sale.Status != SaleStatus.OnHold)
                throw new InvalidOperationException("No se puede modificar una venta ya finalizada.");

            // 8.211-T3c3d (S4/S5): manual pair snapshots at 4dp but calculates with the 8dp rate.
            var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
            decimal anchoredRate = await ResolveAnchoredRateAsync(exchangeRate, contextLabel: "UpdateExchangeRate", referenceId: sale.Id);
            sale.AppliedRate = RoundSnapshotRate(anchoredRate, monetaryProfile);
            await RecalculateTotalAsync(
                sale,
                cancellationToken: cancellationToken,
                calculationRate: ResolveCalculationRate(anchoredRate, monetaryProfile));
            ValidateHoldSaleTotal(sale);
            await _context.SaveChangesAsync(cancellationToken);

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return MapToDto(sale);
        });
    }

    /// <inheritdoc />
    public async Task<int> RecalculateOnHoldSalesAsync(decimal newExchangeRate, System.Threading.CancellationToken cancellationToken = default)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        if (newExchangeRate <= 0)
            return 0;

        // 8.9-B5: procesamiento por lotes (paginado) para no cargar todo el conjunto OnHold en
        // memoria; cada página se graba al terminar. El recálculo unitario (RecalculateTotalAsync)
        // ya usa batch fetch de productos, de modo que el costo por página se mantiene acotado.
        // 8.16-H14: paginación por KEYSET (WHERE Id > último) en lugar de Skip/Take: la fila
        // filtrada no cambia su Id durante el recalculo (solo AppliedRate/totales), de modo que
        // el keyset es estable y evita el re-escaneo Offset del Skip en cada página.
        const int batchSize = 200;
        int totalUpdated = 0;
        int lastId = 0;
        // 8.211-T3c3d (S4/S5): the bulk rate update freezes the schema snapshot (4dp manual /
        // 2dp BCV) but keeps the 8dp manual input as the calculation rate for every page.
        var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
        decimal snapshotRate = RoundSnapshotRate(newExchangeRate, monetaryProfile);
        decimal? calculationRate = ResolveCalculationRate(newExchangeRate, monetaryProfile);

        while (true)
        {
            List<Sale> batch;
            int batchCount;

            try
            {
                batch = await _context.Sales
                    .AsSplitQuery()
                    .Include(s => s.Items)
                    .Where(s => s.Status == SaleStatus.OnHold && s.Id > lastId)
                    .OrderBy(s => s.Id)
                    .Take(batchSize)
                    .ToListAsync(cancellationToken);

                if (batch.Count == 0)
                    break;

                Dictionary<int, SaleProductInfoDto>? batchProducts = null;
                if (_inventoryService != null)
                {
                    var batchProductIds = batch
                        .Where(s => s.Items != null)
                        .SelectMany(s => s.Items)
                        .Select(i => i.ProductId)
                        .Distinct()
                        .ToList();
                    if (batchProductIds.Count > 0)
                    {
                        var fetched = await _inventoryService.GetSaleProductsByIdsAsync(batchProductIds, cancellationToken);
                        if (fetched != null && fetched.Count > 0)
                        {
                            batchProducts = fetched.ToDictionary(p => p.Id);
                        }
                    }
                }

                foreach (var sale in batch)
                {
                    sale.AppliedRate = snapshotRate;
                    await RecalculateTotalAsync(sale, batchProducts, cancellationToken, calculationRate);
                }

                batchCount = batch.Count;
                lastId = batch[batchCount - 1].Id;

                await _context.SaveChangesAsync(cancellationToken);
                _context.ChangeTracker.Clear();
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "[RecalculateOnHold] Fallo al recalcular una página de ventas OnHold; {TotalUpdated} ventas ya fueron actualizadas y persistidas con la nueva tasa.", totalUpdated);
                throw;
            }

            totalUpdated += batchCount;

            _logger?.LogInformation("[RecalculateOnHold] Página recalculada: {PageCount} ventas OnHold (acumulado: {TotalUpdated}).", batchCount, totalUpdated);
        }

        _logger?.LogInformation("[RecalculateOnHold] Recálculo completado: {TotalUpdated} ventas OnHold actualizadas con la nueva tasa.", totalUpdated);

        return totalUpdated;
    }

    public async Task<SaleDto> UpdatePriceListAsync(int saleId, string priceListType, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(priceListType) || (priceListType != "Retail" && priceListType != "Wholesale"))
        {
            throw new ArgumentException("Tipo de lista de precios no válido. Debe ser 'Retail' o 'Wholesale'.");
        }

        int retryAttempt = 0;
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (retryAttempt++ > 0)
            {
                _context.ChangeTracker.Clear();
            }

            // Lote 14A (S4): an OnHold sale is re-priced under the same (2, saleId) advisory lock
            // as the payment flows; the sale/items/payments read happens after the lock.
            await using var transaction = await TryBeginOnHoldEditTransactionAsync(saleId, cancellationToken);

            var sale = await _context.Sales
                .AsSplitQuery()
                .Include(s => s.Items)
                .Include(s => s.Payments)
                    .ThenInclude(p => p.PaymentMethod)
                .Include(s => s.Customer)
                .FirstOrDefaultAsync(s => s.Id == saleId, cancellationToken);

            if (sale == null)
            {
                throw new KeyNotFoundException($"Venta #{saleId} no encontrada.");
            }

            EnsureHoldClaimAccess(sale, actingUserId);

            if (sale.Status == SaleStatus.Completed)
            {
                throw new InvalidOperationException("No se puede modificar la lista de precios de una venta ya finalizada.");
            }

            sale.PriceListType = priceListType;
            // 8.211-T6-U4: keep the manual pair's 8dp calculation rate across a price-list switch
            // while preserving the persisted 4dp AppliedRate snapshot; BCV/Single pass null.
            decimal? calculationRate = null;
            var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
            if (UsesManualPairRate(monetaryProfile))
            {
                calculationRate = await ResolveManualPairCalculationRateAsync(monetaryProfile, cancellationToken);
            }
            await RecalculateTotalAsync(sale, cancellationToken: cancellationToken, calculationRate: calculationRate);

            if (sale.Status == SaleStatus.OnHold && sale.Payments.Any())
            {
                decimal totalPaidUsd = sale.Payments.Sum(p => p.Amount);
                if (sale.TotalUSD < totalPaidUsd)
                {
                    throw new ArgumentException("No se puede cambiar la lista de precios: el nuevo total en USD es menor al monto ya abonado por el cliente.");
                }
            }

            await _context.SaveChangesAsync(cancellationToken);

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return MapToDto(sale);
        });
    }

    /// <summary>
    /// 8.211-T3c3d (S4/S5): recomputes the sale totals. <paramref name="calculationRate"/> is the
    /// explicit calculation rate (8dp for a manual pair); when null the persisted
    /// <see cref="Sale.AppliedRate"/> snapshot is used, preserving legacy BCV behavior.
    /// </summary>
    private async Task RecalculateTotalAsync(
        Sale sale,
        Dictionary<int, SaleProductInfoDto>? preloadedProducts = null,
        CancellationToken cancellationToken = default,
        decimal? calculationRate = null)
    {
        decimal effectiveRate = calculationRate ?? sale.AppliedRate;

        if (sale.Items != null && sale.Items.Any())
        {
            var products = preloadedProducts ?? new Dictionary<int, SaleProductInfoDto>();

            if (preloadedProducts == null && _inventoryService != null)
            {
                var productIds = sale.Items.Select(i => i.ProductId).Distinct().ToList();
                var fetched = await _inventoryService.GetSaleProductsByIdsAsync(productIds);
                if (fetched != null && fetched.Count > 0)
                {
                    products = fetched.ToDictionary(p => p.Id);
                }
            }

            // 8.185-T2 (S5): la regla cash viaja en el snapshot de la línea; el toggle vigente se
            // lee UNA vez y solo si alguna línea no-custom tiene política cash (ExactMath/null ⇒
            // techo canónico 8.104 como hoy, S7 default-safe).
            // 8.211-T3c3c1 (S5): las reglas cash-friendly son VES-específicas. El perfil vigente
            // (o el snapshot de la venta completada) decide si se aplican; el resto usa 2dp.
            bool hasCashFriendlyLine = sale.Items.Any(i => !i.IsCustomPrice && IsCashFriendlyRule(i.RoundingRuleCashBs));
            bool useVesCashRules = false;
            if (hasCashFriendlyLine)
            {
                var pricingSecondary = await ResolvePricingSecondaryCurrencyAsync(sale, cancellationToken);
                useVesCashRules = string.Equals(pricingSecondary, "VES", StringComparison.Ordinal);
            }

            bool neverRoundDown = true;
            if (useVesCashRules)
            {
                neverRoundDown = await ResolveNeverRoundDownAsync();
            }

            foreach (var item in sale.Items)
            {
                // Regla 1: Lookup O(1) desde el batch fetch
                products.TryGetValue(item.ProductId, out var product);
                if (product != null)
                {
                    item.IsFractional = product.IsFractional;
                    item.UnitOfMeasure = product.UnitOfMeasure;

                    // Regla 2: Fallback anti-precio cero y umbral mayorista
                    var wholesalePrice = (product.PriceWholesaleUSD > 0) 
                        ? product.PriceWholesaleUSD 
                        : (product.PriceRetailUSD > 0 ? product.PriceRetailUSD : product.PriceUSD);
                    var retailPrice = (product.PriceRetailUSD > 0) ? product.PriceRetailUSD : product.PriceUSD;

                    var minWholesaleQty = product.MinWholesaleQuantity > 0 ? product.MinWholesaleQuantity : 6m;

                    item.RetailUnitPrice = retailPrice;
                    item.WholesaleUnitPrice = wholesalePrice;
                    item.MinWholesaleQuantity = minWholesaleQty;
                    item.HasWholesaleCatalog = product.HasWholesale;

                    if (item.IsCustomPrice)
                    {
                        item.IsWholesaleApplied = false;
                    }
                    else if (string.Equals(sale.PriceListType, "Wholesale", StringComparison.OrdinalIgnoreCase) && product.HasWholesale && item.Quantity >= minWholesaleQty)
                    {
                        item.UnitPrice = wholesalePrice;
                        item.IsWholesaleApplied = true;
                    }
                    else
                    {
                        item.UnitPrice = retailPrice;
                        item.IsWholesaleApplied = false;
                    }
                }
                else if (item.UnitPrice == 0)
                {
                    throw new KeyNotFoundException($"Producto #{item.ProductId} no encontrado en la base de datos.");
                }

                // Lote 10 (S6): una linea con precio manual conserva su monto local aprobado; un
                // cambio posterior de tasa no puede alterar silenciosamente lo que el supervisor
                // autorizo (solo se recalcula si la linea aun no tiene snapshot local).
                if (!item.IsCustomPrice || item.UnitPriceBsS <= 0m)
                {
                    item.UnitPriceBsS = ApplyCashRoundingPolicy(item, effectiveRate, neverRoundDown, useVesCashRules);
                }
                item.Subtotal = Math.Round(item.Quantity * item.UnitPrice, 4, MidpointRounding.AwayFromZero);
                item.SubtotalBsS = PricingCalculator.RoundToDigital(item.Quantity * item.UnitPriceBsS);
            }

            sale.Subtotal = Math.Round(sale.Items.Sum(i => i.Subtotal), 4, MidpointRounding.AwayFromZero);
            sale.SubtotalBsS = PricingCalculator.RoundToDigital(sale.Items.Sum(i => i.SubtotalBsS));

            sale.TotalUSD = Math.Round(sale.Subtotal, 2, MidpointRounding.AwayFromZero);
            sale.TotalBsS = PricingCalculator.RoundToDigital(sale.SubtotalBsS);
        }
        else if (effectiveRate > 0)
        {
            sale.TotalBsS = PricingCalculator.RoundToDigital(sale.TotalUSD * effectiveRate);
            sale.SubtotalBsS = sale.TotalBsS;
        }
    }

    /// <summary>
    /// Contrato único de moneda secundaria para reglas cash VES: Single ⇒ null (sin reglas VES);
    /// cualquier otro modo (incl. Dual legado) ⇒ código normalizado o "VES" por defecto.
    /// </summary>
    internal static string? ResolveSecondaryCurrencyForVesRules(string? monetaryMode, string? secondaryCurrencyCode)
        => string.Equals(monetaryMode, "Single", StringComparison.Ordinal)
            ? null
            : CurrencyCodeNormalizer.NormalizeToIso(secondaryCurrencyCode) ?? "VES";

    internal static bool UsesVesCashRules(string? monetaryMode, string? secondaryCurrencyCode)
        => string.Equals(ResolveSecondaryCurrencyForVesRules(monetaryMode, secondaryCurrencyCode), "VES", StringComparison.Ordinal);

    /// <summary>
    /// 8.211-T3c3c1 (S5): pricing currency for the secondary domain. Completed sales use their
    /// historical snapshot; pending/on-hold sales prefer the active profile (Single ⇒ null,
    /// Dual ⇒ normalized secondary) and fall back to the snapshot if the profile read fails.
    /// The caller only invokes this when a VES cash-friendly rule is actually present.
    /// </summary>
    private async Task<string?> ResolvePricingSecondaryCurrencyAsync(Sale sale, CancellationToken cancellationToken)
    {
        if (sale.Status == SaleStatus.Completed)
        {
            return CurrencyCodeNormalizer.NormalizeToIso(sale.SecondaryCurrencyCode);
        }

        if (_monetaryProfileService is null)
        {
            // Legacy compositions have no profile: Single never applies VES rules; Dual keeps the
            // historical USD/VES default.
            return ResolveSecondaryCurrencyForVesRules(sale.MonetaryMode, sale.SecondaryCurrencyCode);
        }

        try
        {
            var profile = await _monetaryProfileService.GetAsync(cancellationToken);
            return ResolveSecondaryCurrencyForVesRules(
                profile.Mode == MonetaryMode.Single ? "Single" : "Dual",
                profile.SecondaryCurrencyCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SalesService] No se pudo leer el perfil monetario al recalcular la venta #{SaleId}; se usa el snapshot de la venta.", sale.Id);
            return ResolveSecondaryCurrencyForVesRules(sale.MonetaryMode, sale.SecondaryCurrencyCode);
        }
    }

    /// <summary>
    /// 8.185-T2/T3 (S5): Bs.S efectivo por línea con paridad de persistencia Y de preview. Las
    /// líneas con precio manual (IsCustomPrice) y las sin regla cash conservan el techo canónico
    /// 8.104; las cash se proyectan con la regla del snapshot y el toggle vigente (decisión A:
    /// neverRoundDown ⇒ escalón inmediato superior). Único punto de derivación por línea: lo
    /// consume RecalculateTotalAsync y lo espeja CheckoutCalculationService en el preview.
    /// </summary>
    internal static decimal ApplyCashRoundingPolicy(
        decimal unitPriceUsd,
        bool isCustomPrice,
        RoundingRuleType? roundingRuleCashBs,
        decimal appliedRate,
        bool neverRoundDown,
        bool useVesCashRules = true)
    {
        // 8.211-T3c3c1 (S5): VES-only cash-friendly rules. Any other pricing currency keeps the
        // canonical 2dp ceiling even when the item carries a VES rule from its snapshot.
        if (useVesCashRules && !isCustomPrice && IsCashFriendlyRule(roundingRuleCashBs))
        {
            var projected = PricingRoundingPolicy.ProjectCashFriendlyBsS(
                unitPriceUsd,
                appliedRate,
                roundingRuleCashBs!.Value,
                neverRoundDown);

            if (projected is { } projection)
            {
                return projection.RoundedValue;
            }
        }

        return PricingCalculator.ToBsSCeiling(unitPriceUsd, appliedRate);
    }

    private static decimal ApplyCashRoundingPolicy(
        SaleItem item,
        decimal appliedRate,
        bool neverRoundDown,
        bool useVesCashRules = true) =>
        ApplyCashRoundingPolicy(
            item.UnitPrice,
            item.IsCustomPrice,
            item.RoundingRuleCashBs,
            appliedRate,
            neverRoundDown,
            useVesCashRules);

    private void ValidateHoldSaleTotal(Sale sale)
    {
        if (sale.Status == SaleStatus.OnHold)
        {
            decimal totalPaidUsd = sale.Payments.Sum(p => p.Amount);
            if (sale.TotalUSD < totalPaidUsd)
            {
                throw new ArgumentException($"El nuevo total de la venta (${sale.TotalUSD:F2}) no puede ser menor al monto que ya ha sido abonado por el cliente (${totalPaidUsd:F2}).");
            }
        }
    }
}
