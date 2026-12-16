using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Entities;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Services;

/// <summary>
/// Fase 2 (Devoluciones): registro atómico de reingresos vendibles, liberación de custodia y
/// asiento doble de merma (+N entrada / -N salida) vinculados al encabezado de devolución,
/// conservando el costo histórico de la factura original y los IDs generados del Kardex.
/// </summary>
public partial class InventoryService
{
    public async Task<IReadOnlyList<ReturnStockMovementItemResult>> ApplyReturnStockMovementsAsync(
        IReadOnlyList<ReturnStockMovementItemRequest> items,
        string? userId = null,
        CancellationToken cancellationToken = default)
    {
        if (items == null || items.Count == 0)
        {
            return Array.Empty<ReturnStockMovementItemResult>();
        }

        var resultsByOrderItem = new Dictionary<int, (int? ReturnMovementId, int? MermaMovementId)>();

        await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            bool hasExistingTx = _context.Database.CurrentTransaction != null;
            await using var tx = (!hasExistingTx && _context.Database.IsRelational())
                ? await _context.Database.BeginTransactionAsync(cancellationToken)
                : null;

            var productIds = items.Select(i => i.ProductId).Distinct().ToList();
            var productsData = await _context.Products
                .AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .Select(StockDeductionProductProjection)
                .ToDictionaryAsync(p => p.Id, cancellationToken);

            var missingParentIds = productsData.Values
                .Where(info => info.ParentId.HasValue
                    && info.ParentIsStockShared
                    && !productsData.ContainsKey(info.ParentId.Value))
                .Select(info => info.ParentId!.Value)
                .Distinct()
                .ToList();
            if (missingParentIds.Count > 0)
            {
                var parentInfos = await _context.Products
                    .AsNoTracking()
                    .Where(p => missingParentIds.Contains(p.Id))
                    .Select(StockDeductionProductProjection)
                    .ToListAsync(cancellationToken);
                foreach (var parentInfo in parentInfos)
                {
                    productsData[parentInfo.Id] = parentInfo;
                }
            }

            // Resolución a producto destino (soporte variantes con stock compartido).
            var resolvedTargets = new List<(ReturnStockMovementItemRequest Req, StockDeductionProductInfo SourceInfo, StockDeductionProductInfo TargetInfo, decimal Factor, int TargetProductId)>();
            var targetIdsToLock = new SortedSet<int>();
            var skusToInvalidate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var req in items)
            {
                if (!productsData.TryGetValue(req.ProductId, out var sourceInfo))
                {
                    throw new KeyNotFoundException($"Producto {req.ProductId} no encontrado");
                }

                if (!string.IsNullOrWhiteSpace(sourceInfo.SKU)) skusToInvalidate.Add(sourceInfo.SKU);
                if (!string.IsNullOrWhiteSpace(sourceInfo.ParentSKU)) skusToInvalidate.Add(sourceInfo.ParentSKU);

                if (sourceInfo.IsCashAdvance)
                {
                    resultsByOrderItem[req.OriginalOrderItemId] = (null, null);
                    continue;
                }

                bool usesSharedParent = sourceInfo.ParentId.HasValue && sourceInfo.ParentIsStockShared;
                int targetProductId = usesSharedParent ? sourceInfo.ParentId!.Value : req.ProductId;
                decimal factor = usesSharedParent && sourceInfo.ConversionFactor > 0m ? sourceInfo.ConversionFactor : 1.0000m;

                if (!productsData.TryGetValue(targetProductId, out var targetInfo))
                {
                    targetInfo = sourceInfo;
                }

                resolvedTargets.Add((req, sourceInfo, targetInfo, factor, targetProductId));
                targetIdsToLock.Add(targetProductId);
            }

            if (targetIdsToLock.Count > 0 && _context.Database.IsNpgsql())
            {
                foreach (int targetId in targetIdsToLock)
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT 1 FROM \"Products\" WHERE \"Id\" = {0} FOR UPDATE",
                        new object[] { targetId },
                        cancellationToken);
                }
            }

            var currentStockByTarget = new Dictionary<int, decimal>();
            var trackingTargets = new Dictionary<int, Product>();
            if (targetIdsToLock.Count > 0)
            {
                if (_context.Database.IsRelational())
                {
                    var stocks = await _context.Products
                        .AsNoTracking()
                        .Where(p => targetIdsToLock.Contains(p.Id))
                        .Select(p => new { p.Id, p.StockQuantity })
                        .ToListAsync(cancellationToken);
                    foreach (var s in stocks)
                    {
                        currentStockByTarget[s.Id] = s.StockQuantity;
                    }
                }
                else
                {
                    var prods = await _context.Products
                        .Where(p => targetIdsToLock.Contains(p.Id))
                        .ToListAsync(cancellationToken);
                    foreach (var p in prods)
                    {
                        trackingTargets[p.Id] = p;
                        currentStockByTarget[p.Id] = p.StockQuantity;
                    }
                }
            }

            var nowUtc = DateTime.UtcNow;
            var actorId = _currentUserService?.UserId ?? userId;
            var trackedPairs = new List<(int OriginalOrderItemId, StockMovement? ReturnEntry, StockMovement? MermaExit)>();
            var accumulatedSellableDeltaByTarget = new Dictionary<int, decimal>();

            // Orden determinista por producto destino y línea original.
            foreach (var entry in resolvedTargets.OrderBy(t => t.TargetProductId).ThenBy(t => t.Req.OriginalOrderItemId))
            {
                var req = entry.Req;
                decimal runningStock = currentStockByTarget[entry.TargetProductId];
                decimal sellableDelta = 0m;

                string invoiceLabel = req.InvoiceNumber.HasValue ? $"Factura #{req.InvoiceNumber.Value}" : $"Venta #{req.SaleId}";
                string variantPrefix = entry.SourceInfo.ParentId.HasValue && entry.SourceInfo.ParentIsStockShared
                    ? $"Variante: {entry.SourceInfo.Name} (SKU: {entry.SourceInfo.SKU}, Factor: {entry.Factor:G29}) | "
                    : string.Empty;

                decimal? unitCostUsd = req.HistoricalUnitCostUsd ?? entry.TargetInfo.CostPriceUSD;
                // Lote 7: el costo histórico de una variante con precios independientes viene por
                // paquete y se divide una sola vez. Si el costo se hereda del padre (precios
                // compartidos) o cae al costo del producto destino, ya está en unidades base.
                if (req.HistoricalUnitCostUsd.HasValue
                    && unitCostUsd.HasValue
                    && entry.Factor > 0m
                    && entry.SourceInfo.ParentId.HasValue
                    && entry.SourceInfo.ParentIsStockShared
                    && entry.SourceInfo.ParentHasIndependentPricing)
                {
                    unitCostUsd = Math.Round(unitCostUsd.Value / entry.Factor, 4, MidpointRounding.AwayFromZero);
                }

                StockMovement? primaryReturnMovement = null;
                StockMovement? custodyMovement = null;
                StockMovement? mermaExitMovement = null;

                decimal goodConverted = ApplyConversion(req.GoodConditionQty, entry.Factor, false);
                decimal custodyConverted = ApplyConversion(req.CustodyReleasedQty, entry.Factor, false);
                decimal damagedConverted = ApplyConversion(req.DamagedMermaQty, entry.Factor, false);

                if (goodConverted > 0m)
                {
                    runningStock += goodConverted;
                    sellableDelta += goodConverted;

                    primaryReturnMovement = new StockMovement
                    {
                        ProductId = entry.TargetProductId,
                        QuantityChange = goodConverted,
                        NewStockLevel = runningStock,
                        Reason = $"{variantPrefix}Entrada por Devolución {req.ReturnNumber} ({invoiceLabel})",
                        MovementDate = nowUtc,
                        SaleId = req.SaleId,
                        SalesReturnId = req.SalesReturnId,
                        UserId = actorId,
                        OriginType = StockMovementOriginType.System,
                        ReasonCode = StockMovementReason.Return,
                        AuthorizedByUserId = req.AuthorizedByUserId,
                        UnitCostUSD = unitCostUsd,
                        Observation = req.ReasonSummary
                    };
                    _context.StockMovements.Add(primaryReturnMovement);
                }

                if (custodyConverted > 0m)
                {
                    // Custodia: se libera el saldo pendiente (SalesReturnService reduce
                    // ReturnedFromCustodyQuantity) y las unidades vuelven al stock vendible,
                    // por lo que el kardex registra el reingreso real (+CustodyReleasedQty).
                    runningStock += custodyConverted;
                    sellableDelta += custodyConverted;

                    custodyMovement = new StockMovement
                    {
                        ProductId = entry.TargetProductId,
                        QuantityChange = custodyConverted,
                        NewStockLevel = runningStock,
                        Reason = $"{variantPrefix}Liberación de Custodia por Devolución {req.ReturnNumber} ({invoiceLabel}) — reingreso a stock vendible",
                        MovementDate = nowUtc.AddTicks(1),
                        SaleId = req.SaleId,
                        SalesReturnId = req.SalesReturnId,
                        UserId = actorId,
                        OriginType = StockMovementOriginType.System,
                        ReasonCode = StockMovementReason.Return,
                        AuthorizedByUserId = req.AuthorizedByUserId,
                        UnitCostUSD = unitCostUsd,
                        Observation = req.ReasonSummary
                    };
                    _context.StockMovements.Add(custodyMovement);
                    primaryReturnMovement ??= custodyMovement;
                }

                if (damagedConverted > 0m)
                {
                    // Asiento Doble Automático (Opción A):
                    // 1) Entrada por Devolución (+N): Stock -> Stock + N
                    // 2) Salida por Merma por Devolución (-N): Stock + N -> Stock
                    decimal elevatedLevel = runningStock + damagedConverted;
                    var mermaEntryMovement = new StockMovement
                    {
                        ProductId = entry.TargetProductId,
                        QuantityChange = damagedConverted,
                        NewStockLevel = elevatedLevel,
                        Reason = $"{variantPrefix}Entrada por Devolución (Merma) {req.ReturnNumber} ({invoiceLabel})",
                        MovementDate = nowUtc.AddTicks(2),
                        SaleId = req.SaleId,
                        SalesReturnId = req.SalesReturnId,
                        UserId = actorId,
                        OriginType = StockMovementOriginType.System,
                        ReasonCode = StockMovementReason.Return,
                        AuthorizedByUserId = req.AuthorizedByUserId,
                        UnitCostUSD = unitCostUsd,
                        Observation = req.ReasonSummary
                    };
                    _context.StockMovements.Add(mermaEntryMovement);
                    primaryReturnMovement ??= mermaEntryMovement;

                    mermaExitMovement = new StockMovement
                    {
                        ProductId = entry.TargetProductId,
                        QuantityChange = -damagedConverted,
                        NewStockLevel = runningStock,
                        Reason = $"{variantPrefix}Salida por Merma por Devolución {req.ReturnNumber} ({invoiceLabel})",
                        MovementDate = nowUtc.AddTicks(3),
                        SaleId = req.SaleId,
                        SalesReturnId = req.SalesReturnId,
                        UserId = actorId,
                        OriginType = StockMovementOriginType.System,
                        ReasonCode = StockMovementReason.Damage,
                        AuthorizedByUserId = req.AuthorizedByUserId,
                        UnitCostUSD = unitCostUsd,
                        Observation = req.ReasonSummary
                    };
                    _context.StockMovements.Add(mermaExitMovement);
                }

                if (sellableDelta > 0m)
                {
                    accumulatedSellableDeltaByTarget[entry.TargetProductId] =
                        accumulatedSellableDeltaByTarget.GetValueOrDefault(entry.TargetProductId) + sellableDelta;
                }

                currentStockByTarget[entry.TargetProductId] = runningStock;
                trackedPairs.Add((req.OriginalOrderItemId, primaryReturnMovement, mermaExitMovement));
            }

            foreach (var (targetId, delta) in accumulatedSellableDeltaByTarget.OrderBy(kvp => kvp.Key))
            {
                if (delta <= 0m)
                {
                    continue;
                }

                if (_context.Database.IsRelational())
                {
                    await _context.Products
                        .Where(p => p.Id == targetId)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(p => p.StockQuantity, p => p.StockQuantity + delta)
                            .SetProperty(p => p.UpdatedAt, nowUtc), cancellationToken);
                }
                else if (trackingTargets.TryGetValue(targetId, out var memProd))
                {
                    memProd.StockQuantity += delta;
                    memProd.UpdatedAt = nowUtc;
                }
            }

            await _context.SaveChangesAsync(cancellationToken);

            foreach (var pair in trackedPairs)
            {
                resultsByOrderItem[pair.OriginalOrderItemId] = (pair.ReturnEntry?.Id, pair.MermaExit?.Id);
            }

            if (tx != null)
            {
                await tx.CommitAsync(cancellationToken);
            }

            foreach (var sku in skusToInvalidate)
            {
                InvalidateProductSkuCache(sku);
            }
            InvalidateAllProductCaches();
        }, cancellationToken);

        return items
            .Select(i => resultsByOrderItem.TryGetValue(i.OriginalOrderItemId, out var ids)
                ? new ReturnStockMovementItemResult(i.OriginalOrderItemId, ids.ReturnMovementId, ids.MermaMovementId)
                : new ReturnStockMovementItemResult(i.OriginalOrderItemId, null, null))
            .ToList();
    }
}
