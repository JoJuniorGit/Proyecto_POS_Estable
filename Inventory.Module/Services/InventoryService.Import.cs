using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Services;

public partial class InventoryService
{
    // 8I-M3: tope de lote del import (evita cargas de memoria/CPU ilimitadas desde el cliente).
    private const int MaxImportBatchSize = 5000;
    // 8I-M3: SKU con la misma regla del catálogo (ProductsController regex ^[A-Za-z0-9\-_]{1,50}$).
    private static readonly System.Text.RegularExpressions.Regex SkuRegex =
        new("^[A-Za-z0-9\\-_]{1,50}$", System.Text.RegularExpressions.RegexOptions.Compiled);


    private static bool IsGroupImportRow(Core.DTOs.ProductImportDto dto)
    {
        var productType = dto.ProductType?.Trim();
        return string.Equals(productType, "Grupo", StringComparison.OrdinalIgnoreCase)
            || string.Equals(productType, "Group", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVariantImportRow(Core.DTOs.ProductImportDto dto)
    {
        var productType = dto.ProductType?.Trim();
        return string.Equals(productType, "Variante", StringComparison.OrdinalIgnoreCase)
            || string.Equals(productType, "Variant", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 8I-M3: validación de importación EN EL SERVIDOR (no confía en dto.IsValid calculado en el
    /// cliente): SKU con formato válido, nombre no vacío y montos/cantidades no negativos.
    /// </summary>
    private static bool IsImportable(Core.DTOs.ProductImportDto p)
    {
        if (string.IsNullOrWhiteSpace(p.SKU) || !SkuRegex.IsMatch(p.SKU.Trim())) return false;
        if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Trim().Length > 200) return false;

        bool NonNeg(decimal v) => v >= 0;
        return NonNeg(p.CostPriceUSD)
            && NonNeg(p.PriceRetailUSD)
            && NonNeg(p.PriceWholesaleUSD)
            && NonNeg(p.MinWholesaleQuantity)
            && NonNeg(p.StockQuantity)
            && NonNeg(p.LowStockThreshold);
    }

    private const int BulkImportAdvisoryLockClass = 8;
    private const int BulkImportAdvisoryLockKey = 0;

    public async Task<(int added, int updated)> BulkImportProductsAsync(
        IEnumerable<Core.DTOs.ProductImportDto> products,
        bool overwriteMerge,
        CancellationToken cancellationToken = default,
        BulkImportIdempotency? idempotency = null)
    {
        EnsureCatalogMutationPermission();
        int added = 0;
        int updated = 0;

        if (products == null)
        {
            throw new ArgumentException("La lista de productos a importar no puede ser nula.", nameof(products));
        }

        var productList = products.ToList();
        if (productList.Count == 0)
        {
            return (0, 0);
        }

        if (productList.Count > MaxImportBatchSize)
        {
            throw new ArgumentException($"El lote de importación excede el máximo permitido ({MaxImportBatchSize} productos).");
        }

        // Normalize every importable SKU once and reject duplicates inside the same file/batch,
        // including case-only variants ("abc-1" vs "ABC-1"), before touching the database.
        var normalizedSkus = productList
            .Where(IsImportable)
            .Select(p => SkuNormalizer.Normalize(p.SKU))
            .ToList();
        var duplicateGroups = normalizedSkus
            .GroupBy(sku => sku, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .ToList();
        if (duplicateGroups.Count > 0)
        {
            var sample = string.Join(", ", duplicateGroups.Take(10).Select(group => group.Key));
            throw new ArgumentException(
                $"El archivo de importación contiene {duplicateGroups.Count} SKU(s) duplicados: {sample}. Corrija el archivo y vuelva a intentar.");
        }

        // 8.16-H02: la transacción manual debe vivir DENTRO de CreateExecutionStrategy().ExecuteAsync()
        // para no lanzar InvalidOperationException bajo NpgsqlRetryingExecutionStrategy en producción.
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            added = 0;
            updated = 0;
            if (_context.Database.CurrentTransaction == null)
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational() ? await _context.Database.BeginTransactionAsync(cancellationToken) : null;
            try
            {
            if (idempotency is not null && _context.Database.IsNpgsql())
            {
                // Micro-Lote 9.5: lock y reserva de idempotencia dentro de la misma tx para bloquear reintentos concurrentes.
                await _context.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock({0}, {1})",
                    new object[] { BulkImportAdvisoryLockClass, BulkImportAdvisoryLockKey },
                    cancellationToken);

                await _context.Database.ExecuteSqlRawAsync(
                    "DELETE FROM \"IdempotentRequests\" WHERE \"Key\" = {0} AND \"RequestPath\" = {1} AND \"ExpiresAtUtc\" <= NOW()",
                    new object[] { idempotency.Key, idempotency.RequestPath },
                    cancellationToken);

                var existingIdempotent = await TryReadBulkImportIdempotencyRowAsync(idempotency, cancellationToken);
                if (existingIdempotent is not null)
                {
                    bool userMatches = existingIdempotent.UserId == idempotency.UserId;
                    bool hashMatches = existingIdempotent.PayloadHash is not null
                        && CryptographicOperations.FixedTimeEquals(existingIdempotent.PayloadHash, idempotency.PayloadHash);

                    if (!userMatches || !hashMatches)
                    {
                        idempotency.IsMismatch = true;
                        idempotency.PersistedInTransaction = true;
                        if (transaction is not null)
                        {
                            await transaction.RollbackAsync(cancellationToken);
                        }
                        return (0, 0);
                    }

                    if (!string.IsNullOrWhiteSpace(existingIdempotent.ResponseBody))
                    {
                        var replay = System.Text.Json.JsonSerializer.Deserialize<BulkImportResponseDto>(existingIdempotent.ResponseBody);
                        if (replay is not null)
                        {
                            idempotency.WasReplay = true;
                            idempotency.PersistedInTransaction = true;
                            if (transaction is not null)
                            {
                                await transaction.RollbackAsync(cancellationToken);
                            }
                            return (replay.Added, replay.Updated);
                        }
                    }
                }

                await ReserveBulkImportIdempotencyAsync(idempotency, cancellationToken);
            }

            var skusToImport = productList.Where(IsImportable).Select(p => SkuNormalizer.Normalize(p.SKU)).Distinct().ToList();
            var existingProducts = await _context.Products
                .Where(p => !p.IsDeleted && skusToImport.Contains(p.SKU))
                .ToDictionaryAsync(p => p.SKU, StringComparer.OrdinalIgnoreCase, cancellationToken);

            // First pass: Process groups and normal products to ensure parent IDs exist for variants
            var existingGroups = await _context.Products
                .Where(p => p.IsGroupHeader && !p.IsDeleted)
                .OrderBy(p => p.Id)
                .ToListAsync(cancellationToken);
            var groupDictionary = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);
            var ambiguousGroupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var grp in existingGroups)
            {
                var key = string.IsNullOrWhiteSpace(grp.GroupKey) ? grp.Name : grp.GroupKey;
                if (!string.IsNullOrWhiteSpace(key) && !groupDictionary.TryAdd(key, grp))
                {
                    ambiguousGroupKeys.Add(key);
                }
            }

            // Integridad: una fila sin ProductType/GroupNameOrKey puede apuntar por SKU a una variante
            // cuyo padre ya es compartido. Sumarle stock a la variante lo vuelve inventario invisible
            // (ventas y deducciones resuelven al padre), así que el merge se rechaza.
            var sharedStockParentsById = existingGroups
                .Where(group => group.IsStockShared)
                .ToDictionary(group => group.Id);

            // AUD-23: identificador de lote compartido por todos los movimientos de esta llamada.
            var importReason = $"Importación masiva IMP-{DateTime.UtcNow:yyyyMMdd-HHmmss}";

            // 8.179-T1 (S5): índice de categorías por ruta normalizada ("A>B") para resolver o
            // auto-crear la jerarquía del archivo dentro de la misma transacción.
            var categoriesByPath = await BuildCategoryIndexByPathAsync(cancellationToken);

            // Lote 8: precarga de asignaciones de categoría en una sola consulta (evita N+1 por producto).
            var existingIds = existingProducts.Values.Select(p => p.Id).ToList();
            var productCategoriesByProductId = existingIds.Count > 0
                ? (await _context.ProductCategories
                    .Where(pc => existingIds.Contains(pc.ProductId))
                    .ToListAsync(cancellationToken))
                    .GroupBy(pc => pc.ProductId)
                    .ToDictionary(g => g.Key, g => g.ToList())
                : new Dictionary<int, List<ProductCategory>>();

            decimal todayRate = await GetTodayExchangeRateAsync(cancellationToken);

            // Process groups and standalone products before variants so variants appearing earlier
            // (e.g., alphabetical order) resolve their parent while preserving 1-based input row numbers.
            var orderedRows = productList
                .Select((dto, index) => (Dto: dto, RowNumber: index + 1))
                .OrderBy(entry => IsVariantImportRow(entry.Dto) ? 1 : 0)
                .ThenBy(entry => entry.RowNumber)
                .ToList();

            foreach (var (dto, rowNumber) in orderedRows)
            {
                if (!IsImportable(dto)) continue; // 8I-M3: validación en servidor, no dto.IsValid

                var isGroup = IsGroupImportRow(dto);
                var isVariant = IsVariantImportRow(dto);

                var (cost, marginRetail, priceRetail, marginWholesale, priceWholesale, minWholesaleQty, hasWholesale) = ResolveImportPricing(dto);
                var (unitEnum, isFractional) = ResolveUnitOfMeasure(dto.UnitOfMeasure, dto.IsFractional);

                var skuClean = SkuNormalizer.Normalize(dto.SKU);
                var groupKey = !string.IsNullOrWhiteSpace(dto.GroupNameOrKey) ? dto.GroupNameOrKey.Trim() : (isGroup ? dto.Name.Trim() : null);

                Product? linkedParent = null;
                if (isVariant && !string.IsNullOrWhiteSpace(dto.GroupNameOrKey))
                {
                    var requestedGroupKey = dto.GroupNameOrKey.Trim();
                    if (ambiguousGroupKeys.Contains(requestedGroupKey))
                    {
                        throw new ArgumentException($"Fila {rowNumber}: La clave de grupo '{requestedGroupKey}' es ambigua porque existen múltiples cabeceras activas con esa clave.");
                    }

                    groupDictionary.TryGetValue(requestedGroupKey, out linkedParent);
                }

                bool effectiveIsFractional = isVariant && linkedParent is not null && !linkedParent.HasIndependentPricing
                    ? linkedParent.IsFractional
                    : isFractional;

                if (existingProducts.TryGetValue(skuClean, out var existingProduct))
                {
                    if (overwriteMerge)
                    {
                        if (!effectiveIsFractional && dto.StockQuantity % 1m != 0m)
                        {
                            throw new ArgumentException($"Fila {rowNumber}: El producto '{dto.Name}' (SKU {skuClean}) no admite cantidades decimales (stock: {dto.StockQuantity}).");
                        }

                        decimal stockBefore = existingProduct.StockQuantity;
                        string? previousGroupKey = existingProduct.IsGroupHeader
                            ? (string.IsNullOrWhiteSpace(existingProduct.GroupKey) ? existingProduct.Name : existingProduct.GroupKey)
                            : null;
                        existingProduct.SKU = skuClean;
                        existingProduct.Name = dto.Name.Trim();
                        existingProduct.Description = dto.Description?.Trim() ?? string.Empty;
                        existingProduct.IsGroupHeader = isGroup;
                        existingProduct.GroupKey = groupKey;

                        if (!string.IsNullOrWhiteSpace(previousGroupKey)
                            && (!isGroup || !string.Equals(previousGroupKey, groupKey, StringComparison.OrdinalIgnoreCase))
                            && groupDictionary.TryGetValue(previousGroupKey, out var mappedGroup)
                            && ReferenceEquals(mappedGroup, existingProduct))
                        {
                            groupDictionary.Remove(previousGroupKey);
                        }

                        if (isGroup)
                        {
                            ApplyMergeImportPricing(existingProduct, dto, cost, marginRetail, priceRetail, marginWholesale, priceWholesale, minWholesaleQty, hasWholesale, todayRate);
                            existingProduct.IsFractional = isFractional;
                            existingProduct.UnitOfMeasure = unitEnum;
                            existingProduct.ParentProductId = null;
                            if (existingProduct.IsStockShared)
                            {
                                existingProduct.StockQuantity = existingProduct.StockQuantity + Math.Max(0, dto.StockQuantity);
                                existingProduct.LowStockThreshold = Math.Max(0, dto.LowStockThreshold);
                            }
                            else
                            {
                                if (existingProduct.StockQuantity != 0m || existingProduct.ReservedQuantity > 0m)
                                {
                                    throw new InvalidOperationException(
                                        $"Fila {rowNumber}: No se puede convertir '{existingProduct.Name}' (SKU {existingProduct.SKU}) en cabecera de grupo sin stock propio mientras tenga stock ({existingProduct.StockQuantity:G29}) o reservas activas ({existingProduct.ReservedQuantity:G29}). Ajuste el stock a 0 y cancele las reservas primero.");
                                }

                                existingProduct.StockQuantity = 0m;
                                existingProduct.LowStockThreshold = 0m;
                            }
                            if (groupKey != null)
                            {
                                if (groupDictionary.TryGetValue(groupKey, out var currentGroup) && !ReferenceEquals(currentGroup, existingProduct))
                                {
                                    ambiguousGroupKeys.Add(groupKey);
                                }
                                else
                                {
                                    groupDictionary[groupKey] = existingProduct;
                                }
                            }
                        }
                        else
                        {
                            existingProduct.IsStockShared = false;
                            existingProduct.HasIndependentPricing = false;

                            if (linkedParent is not null)
                            {
                                if (linkedParent.Id > 0)
                                {
                                    existingProduct.ParentProductId = linkedParent.Id;
                                }
                                else
                                {
                                    existingProduct.ParentProduct = linkedParent;
                                }
                                if (!linkedParent.HasIndependentPricing)
                                {
                                    existingProduct.CostPriceUSD = linkedParent.CostPriceUSD;
                                    existingProduct.Cost = linkedParent.CostPriceUSD;
                                    existingProduct.ProfitMarginRetail = linkedParent.ProfitMarginRetail;
                                    existingProduct.ProfitPercentage = linkedParent.ProfitMarginRetail;
                                    existingProduct.PriceRetailUSD = linkedParent.PriceRetailUSD;
                                    existingProduct.PriceUSD = linkedParent.PriceRetailUSD;
                                    existingProduct.PriceBsS = linkedParent.PriceBsS;
                                    existingProduct.ProfitMarginWholesale = linkedParent.ProfitMarginWholesale;
                                    existingProduct.PriceWholesaleUSD = linkedParent.PriceWholesaleUSD;
                                    existingProduct.MinWholesaleQuantity = linkedParent.MinWholesaleQuantity;
                                    existingProduct.HasWholesale = linkedParent.HasWholesale;
                                    existingProduct.IsFractional = linkedParent.IsFractional;
                                    existingProduct.UnitOfMeasure = linkedParent.UnitOfMeasure;
                                }
                                else
                                {
                                    ApplyMergeImportPricing(existingProduct, dto, cost, marginRetail, priceRetail, marginWholesale, priceWholesale, minWholesaleQty, hasWholesale, todayRate);
                                    existingProduct.IsFractional = isFractional;
                                    existingProduct.UnitOfMeasure = unitEnum;
                                }

                                if (linkedParent.IsStockShared)
                                {
                                    if (existingProduct.StockQuantity != 0m || existingProduct.ReservedQuantity > 0m)
                                    {
                                        throw new InvalidOperationException(
                                            $"Fila {rowNumber}: No se puede vincular '{existingProduct.Name}' (SKU {existingProduct.SKU}) al grupo con stock compartido '{linkedParent.Name}' mientras tenga stock propio ({existingProduct.StockQuantity:G29}) o reservas activas ({existingProduct.ReservedQuantity:G29}). Ajuste el stock a 0 y cancele las reservas primero.");
                                    }

                                    existingProduct.StockQuantity = 0m;
                                    existingProduct.LowStockThreshold = 0m;
                                    existingProduct.ConversionFactor = dto.ConversionFactor > 0 ? dto.ConversionFactor : 1.0000m;
                                }
                                else
                                {
                                    existingProduct.StockQuantity = existingProduct.StockQuantity + Math.Max(0, dto.StockQuantity);
                                    existingProduct.LowStockThreshold = Math.Max(0, dto.LowStockThreshold);
                                    existingProduct.ConversionFactor = 1.0000m;
                                }
                            }
                            else
                            {
                                if (dto.StockQuantity > 0m
                                    && existingProduct.ParentProductId is int parentId
                                    && sharedStockParentsById.TryGetValue(parentId, out var sharedParent))
                                {
                                    throw new InvalidOperationException(
                                        $"Fila {rowNumber}: No se puede sumar stock a '{existingProduct.Name}' (SKU {existingProduct.SKU}): es una variante del grupo con stock compartido '{sharedParent.Name}'. Cargue el stock en la fila de la cabecera del grupo.");
                                }

                                existingProduct.ConversionFactor = 1.0000m;
                                ApplyMergeImportPricing(existingProduct, dto, cost, marginRetail, priceRetail, marginWholesale, priceWholesale, minWholesaleQty, hasWholesale, todayRate);
                                existingProduct.IsFractional = isFractional;
                                existingProduct.UnitOfMeasure = unitEnum;
                                existingProduct.StockQuantity = existingProduct.StockQuantity + Math.Max(0, dto.StockQuantity);
                                existingProduct.LowStockThreshold = Math.Max(0, dto.LowStockThreshold);
                            }
                        }

                        if (RequiresPositiveRetailPrice(existingProduct) && existingProduct.PriceRetailUSD <= 0m)
                        {
                            throw new ArgumentException($"Fila {rowNumber}: El producto '{existingProduct.Name}' (SKU {existingProduct.SKU}) debe tener un precio de venta al detal (USD) mayor a cero.");
                        }

                        // AUD-23: los forzados a 0 por regla (grupo sin stock compartido / variante de
                        // padre compartido) no emiten movimiento — silencio consistente con AUD-21.
                        // La referencia va por navegación (no ProductId): el "existente" puede ser un alta
                        // del mismo lote con Id aún sin asignar; un FK explícito 0 falla en relacional.
                        decimal stockDelta = existingProduct.StockQuantity - stockBefore;
                        if (stockDelta > 0)
                        {
                            _context.StockMovements.Add(new StockMovement
                            {
                                Product = existingProduct,
                                QuantityChange = stockDelta,
                                NewStockLevel = existingProduct.StockQuantity,
                                Reason = importReason,
                                SaleId = null,
                                MovementDate = DateTime.UtcNow,
                                UserId = _currentUserService?.UserId,
                                // 8.177-T1: la importación masiva carga/ajusta stock desde archivo
                                // sin factura proveedor asociada; se clasifica Importación + Ajuste
                                // de importación (no Entrada por Compra: esa exige referencia de
                                // factura y se emite en SupplierInvoiceService.Apply).
                                OriginType = StockMovementOriginType.Import,
                                ReasonCode = StockMovementReason.ImportAdjustment,
                                UnitCostUSD = existingProduct.CostPriceUSD > 0m ? existingProduct.CostPriceUSD : null
                            });
                        }

                        existingProduct.UpdatedAt = DateTime.UtcNow;
                        ApplyImportedCategory(dto, existingProduct, categoriesByPath, productCategoriesByProductId);
                        updated++;
                    }
                }
                else
                {
                    if (!effectiveIsFractional && dto.StockQuantity % 1m != 0m)
                    {
                        throw new ArgumentException($"Fila {rowNumber}: El producto '{dto.Name}' (SKU {skuClean}) no admite cantidades decimales (stock: {dto.StockQuantity}).");
                    }

                    var newProduct = new Product
                    {
                        SKU = skuClean,
                        Name = dto.Name.Trim(),
                        Description = dto.Description?.Trim() ?? string.Empty,
                        IsGroupHeader = isGroup,
                        GroupKey = groupKey,
                        IsActive = true,
                        CreatedAt = DateTime.UtcNow
                    };

                    if (isGroup)
                    {
                        newProduct.IsStockShared = dto.IsStockShared;
                        newProduct.HasIndependentPricing = dto.HasIndependentPricing;
                        newProduct.CostPriceUSD = cost;
                        newProduct.Cost = cost;
                        newProduct.ProfitMarginRetail = marginRetail;
                        newProduct.ProfitPercentage = marginRetail;
                        newProduct.PriceRetailUSD = priceRetail;
                        newProduct.PriceUSD = priceRetail;
                        newProduct.ProfitMarginWholesale = marginWholesale;
                        newProduct.PriceWholesaleUSD = priceWholesale;
                        newProduct.MinWholesaleQuantity = minWholesaleQty;
                        newProduct.HasWholesale = hasWholesale;
                        if (todayRate > 0m && newProduct.PriceRetailUSD > 0m)
                        {
                            newProduct.PriceBsS = Core.Helpers.PricingCalculator.ToBsSCeiling(newProduct.PriceRetailUSD, todayRate);
                        }
                        newProduct.IsFractional = isFractional;
                        newProduct.UnitOfMeasure = unitEnum;
                        newProduct.ParentProductId = null;
                        if (dto.IsStockShared)
                        {
                            newProduct.StockQuantity = Math.Max(0, dto.StockQuantity);
                            newProduct.LowStockThreshold = Math.Max(0, dto.LowStockThreshold);
                        }
                        else
                        {
                            newProduct.StockQuantity = 0m;
                            newProduct.LowStockThreshold = 0m;
                        }
                        if (groupKey != null)
                        {
                            if (!groupDictionary.TryAdd(groupKey, newProduct))
                            {
                                ambiguousGroupKeys.Add(groupKey);
                            }
                        }
                    }
                    else
                    {
                        newProduct.IsStockShared = false;
                        newProduct.HasIndependentPricing = false;

                        if (linkedParent is not null)
                        {
                            newProduct.ParentProduct = linkedParent;
                            if (!linkedParent.HasIndependentPricing)
                            {
                                newProduct.CostPriceUSD = linkedParent.CostPriceUSD;
                                newProduct.Cost = linkedParent.CostPriceUSD;
                                newProduct.ProfitMarginRetail = linkedParent.ProfitMarginRetail;
                                newProduct.ProfitPercentage = linkedParent.ProfitMarginRetail;
                                newProduct.PriceRetailUSD = linkedParent.PriceRetailUSD;
                                newProduct.PriceUSD = linkedParent.PriceRetailUSD;
                                newProduct.PriceBsS = linkedParent.PriceBsS;
                                newProduct.ProfitMarginWholesale = linkedParent.ProfitMarginWholesale;
                                newProduct.PriceWholesaleUSD = linkedParent.PriceWholesaleUSD;
                                newProduct.MinWholesaleQuantity = linkedParent.MinWholesaleQuantity;
                                newProduct.HasWholesale = linkedParent.HasWholesale;
                                newProduct.IsFractional = linkedParent.IsFractional;
                                newProduct.UnitOfMeasure = linkedParent.UnitOfMeasure;
                            }
                            else
                            {
                                newProduct.CostPriceUSD = cost;
                                newProduct.Cost = cost;
                                newProduct.ProfitMarginRetail = marginRetail;
                                newProduct.ProfitPercentage = marginRetail;
                                newProduct.PriceRetailUSD = priceRetail;
                                newProduct.PriceUSD = priceRetail;
                                newProduct.ProfitMarginWholesale = marginWholesale;
                                newProduct.PriceWholesaleUSD = priceWholesale;
                                newProduct.MinWholesaleQuantity = minWholesaleQty;
                                newProduct.HasWholesale = hasWholesale;
                                if (todayRate > 0m && newProduct.PriceRetailUSD > 0m)
                                {
                                    newProduct.PriceBsS = Core.Helpers.PricingCalculator.ToBsSCeiling(newProduct.PriceRetailUSD, todayRate);
                                }
                                newProduct.IsFractional = isFractional;
                                newProduct.UnitOfMeasure = unitEnum;
                            }

                            if (linkedParent.IsStockShared)
                            {
                                newProduct.StockQuantity = 0m;
                                newProduct.LowStockThreshold = 0m;
                                newProduct.ConversionFactor = dto.ConversionFactor > 0 ? dto.ConversionFactor : 1.0000m;
                            }
                            else
                            {
                                newProduct.StockQuantity = Math.Max(0, dto.StockQuantity);
                                newProduct.LowStockThreshold = Math.Max(0, dto.LowStockThreshold);
                                newProduct.ConversionFactor = 1.0000m;
                            }
                        }
                        else
                        {
                            newProduct.ConversionFactor = 1.0000m;
                            newProduct.CostPriceUSD = cost;
                            newProduct.Cost = cost;
                            newProduct.ProfitMarginRetail = marginRetail;
                            newProduct.ProfitPercentage = marginRetail;
                            newProduct.PriceRetailUSD = priceRetail;
                            newProduct.PriceUSD = priceRetail;
                            newProduct.ProfitMarginWholesale = marginWholesale;
                            newProduct.PriceWholesaleUSD = priceWholesale;
                            newProduct.MinWholesaleQuantity = minWholesaleQty;
                            newProduct.HasWholesale = hasWholesale;
                            if (todayRate > 0m && newProduct.PriceRetailUSD > 0m)
                            {
                                newProduct.PriceBsS = Core.Helpers.PricingCalculator.ToBsSCeiling(newProduct.PriceRetailUSD, todayRate);
                            }
                            newProduct.IsFractional = isFractional;
                            newProduct.UnitOfMeasure = unitEnum;
                            newProduct.StockQuantity = Math.Max(0, dto.StockQuantity);
                            newProduct.LowStockThreshold = Math.Max(0, dto.LowStockThreshold);
                        }
                    }

                    if (RequiresPositiveRetailPrice(newProduct) && newProduct.PriceRetailUSD <= 0m)
                    {
                        throw new ArgumentException($"Fila {rowNumber}: El producto '{newProduct.Name}' (SKU {newProduct.SKU}) debe tener un precio de venta al detal (USD) mayor a cero.");
                    }

                    if (newProduct.StockQuantity > 0)
                    {
                        _context.StockMovements.Add(new StockMovement
                        {
                            Product = newProduct,
                            QuantityChange = newProduct.StockQuantity,
                            NewStockLevel = newProduct.StockQuantity,
                            Reason = importReason,
                            SaleId = null,
                            MovementDate = DateTime.UtcNow,
                            UserId = _currentUserService?.UserId,
                            // 8.177-T1: mismo criterio que el merge de importación (ver arriba):
                            // origen Importación + ajuste por archivo, sin referencia de factura.
                            OriginType = StockMovementOriginType.Import,
                            ReasonCode = StockMovementReason.ImportAdjustment,
                            UnitCostUSD = newProduct.CostPriceUSD > 0m ? newProduct.CostPriceUSD : null
                        });
                    }

                    _context.Products.Add(newProduct);
                    existingProducts[skuClean] = newProduct;
                    ApplyImportedCategory(dto, newProduct, categoriesByPath, productCategoriesByProductId);
                    added++;
                }
            }

            await _context.SaveChangesAsync(cancellationToken);
            if (idempotency is not null && _context.Database.IsNpgsql())
            {
                var responseJson = System.Text.Json.JsonSerializer.Serialize(new BulkImportResponseDto
                {
                    Added = added,
                    Updated = updated
                });
                await _context.Database.ExecuteSqlRawAsync(
                    "UPDATE \"IdempotentRequests\" SET \"ResponseBody\" = {0}, \"StatusCode\" = 200 WHERE \"Key\" = {1} AND \"RequestPath\" = {2}",
                    new object[] { responseJson, idempotency.Key, idempotency.RequestPath },
                    cancellationToken);
            }

            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            if (idempotency is not null && _context.Database.IsNpgsql())
            {
                idempotency.PersistedInTransaction = true;
            }

            InvalidateAllProductCaches();
            return (added, updated);
            }
            catch (Exception ex) when (idempotency is not null && _context.Database.IsNpgsql() && IsBulkPriceIdempotencyUniqueViolation(ex))
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }

                _context.ChangeTracker.Clear();
                var collision = await TryReadBulkImportIdempotencyRowAsync(idempotency, CancellationToken.None);
                if (collision is not null)
                {
                    bool userMatches = collision.UserId == idempotency.UserId;
                    bool hashMatches = collision.PayloadHash is not null
                        && CryptographicOperations.FixedTimeEquals(collision.PayloadHash, idempotency.PayloadHash);
                    if (!userMatches || !hashMatches)
                    {
                        idempotency.IsMismatch = true;
                        idempotency.PersistedInTransaction = true;
                        return (0, 0);
                    }

                    if (!string.IsNullOrWhiteSpace(collision.ResponseBody))
                    {
                        var replay = System.Text.Json.JsonSerializer.Deserialize<BulkImportResponseDto>(collision.ResponseBody);
                        if (replay is not null)
                        {
                            idempotency.WasReplay = true;
                            idempotency.PersistedInTransaction = true;
                            return (replay.Added, replay.Updated);
                        }
                    }
                }

                throw;
            }
            catch (Exception)
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                }
                throw;
            }
        });
    }

    private sealed class BulkImportIdempotencyRow
    {
        public byte[]? PayloadHash { get; set; }
        public string? ResponseBody { get; set; }
        public int? UserId { get; set; }
    }

    private async Task ReserveBulkImportIdempotencyAsync(
        BulkImportIdempotency idempotency,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        await _context.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"IdempotentRequests\" (\"Key\", \"RequestPath\", \"PayloadHash\", \"StatusCode\", \"ResponseBody\", \"UserId\", \"CreatedAtUtc\", \"ExpiresAtUtc\") " +
            "VALUES ({0}, {1}, {2}, 200, '', {3}, {4}, {5})",
            new object[]
            {
                idempotency.Key,
                idempotency.RequestPath,
                idempotency.PayloadHash,
                idempotency.UserId.HasValue ? idempotency.UserId.Value : DBNull.Value,
                now,
                now.Add(idempotency.Ttl)
            },
            cancellationToken);
    }

    private Task<BulkImportIdempotencyRow?> TryReadBulkImportIdempotencyRowAsync(
        BulkImportIdempotency idempotency,
        CancellationToken cancellationToken) =>
        _context.Database
            .SqlQueryRaw<BulkImportIdempotencyRow>(
                "SELECT \"PayloadHash\", \"ResponseBody\", \"UserId\" FROM \"IdempotentRequests\" WHERE \"Key\" = {0} AND \"RequestPath\" = {1} AND \"ExpiresAtUtc\" > NOW()",
                idempotency.Key,
                idempotency.RequestPath)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// 8.179-T1 (S5): índice de categorías por ruta normalizada ("ALIMENTOS>LÁCTEOS") construido
    /// en memoria; las creadas por el lote se agregan al mismo índice (con navegación al padre aún
    /// sin Id, EF fija el FK al guardar).
    /// </summary>
    private async Task<Dictionary<string, Category>> BuildCategoryIndexByPathAsync(CancellationToken cancellationToken)
    {
        var categories = await _context.Categories
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var paths = CategoryHierarchy.BuildPaths(categories, normalized: true);

        var index = new Dictionary<string, Category>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in categories)
        {
            index[paths[category.Id]] = category;
        }

        return index;
    }

    /// <summary>
    /// 8.179-T1 (S5): resuelve la ruta jerárquica separada por '>' contra el índice (case-insensitive
    /// vía NormalizedName) y auto-crea los segmentos faltantes de raíz a hoja. Devuelve la hoja.
    /// </summary>
    private Category? ResolveOrCreateCategoryPath(string? categoryPath, Dictionary<string, Category> categoriesByPath)
    {
        if (string.IsNullOrWhiteSpace(categoryPath))
        {
            return null;
        }

        var segments = categoryPath
            .Split('>', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment => segment.Trim())
            .Where(segment => segment.Length > 0)
            .ToList();

        if (segments.Count == 0)
        {
            return null;
        }

        Category? parent = null;
        var path = string.Empty;
        foreach (var segment in segments)
        {
            var normalized = segment.ToUpperInvariant();
            path = path.Length == 0 ? normalized : path + ">" + normalized;

            if (!categoriesByPath.TryGetValue(path, out var category))
            {
                category = new Category
                {
                    Name = segment,
                    NormalizedName = normalized,
                    ParentCategoryId = parent?.Id > 0 ? parent.Id : null,
                    ParentCategory = parent?.Id == 0 ? parent : null
                };
                _context.Categories.Add(category);
                categoriesByPath[path] = category;
            }

            parent = category;
        }

        return parent;
    }

    private static void ApplyMergeImportPricing(
        Product target,
        Core.DTOs.ProductImportDto dto,
        decimal cost,
        decimal marginRetail,
        decimal priceRetail,
        decimal marginWholesale,
        decimal priceWholesale,
        decimal minWholesaleQty,
        bool hasWholesale,
        decimal todayRate)
    {
        // Lote 8: un merge con CostPriceUSD <= 0 conserva el costo válido previo (no lo borra a 0).
        decimal effectiveCost = dto.CostPriceUSD > 0m ? cost : target.CostPriceUSD;
        decimal effectiveRetail = priceRetail;
        decimal effectiveWholesale = priceWholesale;
        decimal effectiveMarginWholesale = marginWholesale;

        if (dto.CostPriceUSD <= 0m && dto.PriceRetailUSD <= 0m)
        {
            effectiveRetail = effectiveCost > 0m && marginRetail > 0m
                ? Core.Helpers.PricingCalculator.RoundPriceUp(effectiveCost * (1m + marginRetail / 100m))
                : target.PriceRetailUSD;

            if (hasWholesale)
            {
                effectiveWholesale = effectiveCost > 0m && marginWholesale > 0m
                    ? Core.Helpers.PricingCalculator.RoundPriceUp(effectiveCost * (1m + marginWholesale / 100m))
                    : (dto.PriceWholesaleUSD > 0m ? dto.PriceWholesaleUSD : target.PriceWholesaleUSD);

                if (effectiveWholesale > effectiveRetail)
                {
                    effectiveWholesale = effectiveRetail;
                    effectiveMarginWholesale = marginRetail;
                }
            }
            else
            {
                effectiveWholesale = effectiveRetail;
                effectiveMarginWholesale = marginRetail;
            }
        }

        target.CostPriceUSD = effectiveCost;
        target.Cost = effectiveCost;
        target.ProfitMarginRetail = marginRetail;
        target.ProfitPercentage = marginRetail;
        target.PriceRetailUSD = effectiveRetail;
        target.PriceUSD = effectiveRetail;
        target.ProfitMarginWholesale = effectiveMarginWholesale;
        target.PriceWholesaleUSD = effectiveWholesale;
        target.MinWholesaleQuantity = minWholesaleQty;
        target.HasWholesale = hasWholesale;
        if (todayRate > 0m && target.PriceRetailUSD > 0m)
        {
            target.PriceBsS = Core.Helpers.PricingCalculator.ToBsSCeiling(target.PriceRetailUSD, todayRate);
        }
    }

    /// <summary>
    /// 8.179-T1 (S5) + Lote 8: asigna la categoría HOJA de la ruta al producto importado usando el
    /// índice precargado por lote (sin N+1 contra ProductCategories).
    /// </summary>
    private void ApplyImportedCategory(
        Core.DTOs.ProductImportDto dto,
        Product product,
        Dictionary<string, Category> categoriesByPath,
        Dictionary<int, List<ProductCategory>> productCategoriesByProductId)
    {
        var leaf = ResolveOrCreateCategoryPath(dto.CategoryPath, categoriesByPath);
        if (leaf == null)
        {
            return;
        }

        if (product.Id != 0)
        {
            if (productCategoriesByProductId.TryGetValue(product.Id, out var previous) && previous.Count > 0)
            {
                _context.ProductCategories.RemoveRange(previous);
                previous.Clear();
            }
        }
        else
        {
            // Producto nuevo aún sin Id: purgar asignaciones pendientes del mismo lote por navegación.
            var pending = _context.ProductCategories.Local
                .Where(pc => ReferenceEquals(pc.Product, product))
                .ToList();
            _context.ProductCategories.RemoveRange(pending);
        }

        var addedCategory = leaf.Id != 0
            ? new ProductCategory { Product = product, CategoryId = leaf.Id }
            : new ProductCategory { Product = product, Category = leaf };
        _context.ProductCategories.Add(addedCategory);

        if (product.Id != 0)
        {
            if (!productCategoriesByProductId.TryGetValue(product.Id, out var list))
            {
                list = new List<ProductCategory>();
                productCategoriesByProductId[product.Id] = list;
            }
            list.Add(addedCategory);
        }
    }

}
