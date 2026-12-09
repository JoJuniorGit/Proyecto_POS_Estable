using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Core.Common;
using Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Services;

public partial class InventoryService
{
    public async Task<List<Core.DTOs.ProductQuickInfoDto>> GetSuggestionsAsync(string filter, bool activeOnly, System.Threading.CancellationToken token, int? categoryId = null)
    {
        IQueryable<Product> query = _context.Products.AsNoTracking();

        // 8.185-T2 (S1/S2): default global de efectivo leído una vez; la regla de cada ítem se
        // resuelve en memoria (override ?? default), sin costo ni consultas por artículo.
        var defaultCashRule = await ResolveDefaultCashRoundingRuleAsync();

        if (activeOnly)
        {
            query = query.Where(p => p.IsActive && !p.IsDeleted);
        }

        // 8.179-T1 (S4): filtro por subárbol completo de la categoría (POS Web).
        if (categoryId.HasValue)
        {
            var subtreeIds = await _context.ResolveCategorySubtreeIdsAsync(categoryId.Value, token, _cache);
            query = query.Where(p => _context.ProductCategories.Any(pc => pc.ProductId == p.Id && subtreeIds.Contains(pc.CategoryId)));
        }

        if (!string.IsNullOrWhiteSpace(filter))
        {
            string trimmed = filter.Trim();
            string lower = trimmed.ToLower();

            // Direct barcode match check only when input matches valid SKU syntax (skips extra DB
            // round-trip for multi-word text searches).
            if (IsValidSkuFormat(trimmed))
            {
                string normalizedSku = SkuNormalizer.Normalize(trimmed);
                var exactSkuMatch = await query
                    .Where(p => p.SKU == normalizedSku)
                    .Select(p => new Core.DTOs.ProductQuickInfoDto
                    {
                        Id = p.Id,
                        Name = p.Name,
                        SKU = p.SKU,
                        PriceUSD = p.PriceUSD,
                        PriceRetailUSD = p.PriceRetailUSD,
                        PriceWholesaleUSD = p.PriceWholesaleUSD,
                        PriceBsS = p.PriceBsS,
                        StockQuantity = p.StockQuantity,
                        ReservedQuantity = p.ReservedQuantity,
                        IsCashAdvance = p.IsCashAdvance,
                        IsActive = p.IsActive,
                        ProfitPercentage = p.ProfitPercentage,
                        ParentProductId = p.ParentProductId,
                        ParentIsStockShared = p.ParentProduct != null && p.ParentProduct.IsStockShared,
                        IsGroupHeader = p.IsGroupHeader,
                        IsStockShared = p.IsStockShared,
                        HasIndependentPricing = p.HasIndependentPricing,
                        ConversionFactor = p.ConversionFactor,
                        VariantCount = 0,
                        ConsolidatedStock = p.StockQuantity,
                        // 8.186-T1 (S1): el canal Mayor necesita la bandera real para gatear el efectivo.
                        HasWholesale = p.HasWholesale,
                        RoundingRuleCashBs = p.RoundingRuleCashBs
                    })
                    .FirstOrDefaultAsync(token);

                if (exactSkuMatch != null)
                {
                    var singleResult = new List<Core.DTOs.ProductQuickInfoDto> { exactSkuMatch };
                    await PopulateGroupHeaderMetricsAsync(singleResult, token);
                    exactSkuMatch.RoundingRuleCashBs ??= defaultCashRule;
                    // 8.186-T1 (S1/S3): efectivo Bs.S proyectado en la misma pasada (tasa/toggle una vez).
                    await ProjectEffectiveBsSBatchAsync(singleResult, defaultCashRule, token);
                    return singleResult;
                }
            }

            // For text/partial search, return root products (parents or standalone)
            if (_context.Database.IsNpgsql())
            {
                var pattern = ToLikePattern(lower);
                query = query.Where(p => p.ParentProductId == null && (EF.Functions.ILike(p.Name, pattern) || EF.Functions.ILike(p.SKU, pattern)));
            }
            else
            {
                query = query.Where(p => p.ParentProductId == null && (p.Name.ToLower().Contains(lower) || p.SKU.ToLower().Contains(lower)));
            }
        }
        else
        {
            query = query.Where(p => p.ParentProductId == null);
        }

        var items = await query
            .OrderBy(p => p.Name)
            .Take(10)
            .Select(p => new Core.DTOs.ProductQuickInfoDto
            {
                Id = p.Id,
                Name = p.Name,
                SKU = p.SKU,
                PriceUSD = p.PriceUSD,
                PriceRetailUSD = p.PriceRetailUSD,
                PriceWholesaleUSD = p.PriceWholesaleUSD,
                PriceBsS = p.PriceBsS,
                StockQuantity = p.StockQuantity,
                ReservedQuantity = p.ReservedQuantity,
                IsCashAdvance = p.IsCashAdvance,
                IsActive = p.IsActive,
                ProfitPercentage = p.ProfitPercentage,
                ParentProductId = p.ParentProductId,
                ParentIsStockShared = p.ParentProduct != null && p.ParentProduct.IsStockShared,
                IsGroupHeader = p.IsGroupHeader,
                IsStockShared = p.IsStockShared,
                HasIndependentPricing = p.HasIndependentPricing,
                ConversionFactor = p.ConversionFactor,
                VariantCount = 0,
                ConsolidatedStock = p.StockQuantity,
                // 8.186-T1 (S1): el canal Mayor necesita la bandera real para gatear el efectivo.
                HasWholesale = p.HasWholesale,
                RoundingRuleCashBs = p.RoundingRuleCashBs
            })
            .ToListAsync(token);

        await PopulateGroupHeaderMetricsAsync(items, token);

        foreach (var item in items)
        {
            item.RoundingRuleCashBs ??= defaultCashRule;
        }

        // 8.186-T1 (S1/S3): proyección server-side del efectivo con UNA lectura de tasa/regla/toggle.
        await ProjectEffectiveBsSBatchAsync(items, defaultCashRule, token);

        return items;
    }

    public async Task<Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>> GetProductsPagedAsync(string? filter, int page, int pageSize, string? statusFilter = null, string? sortBy = null, bool isDescending = false, System.Threading.CancellationToken token = default, int? categoryId = null)
    {
        IQueryable<Product> query = _context.Products.AsNoTracking();

        // 8.179-T1 (S4): categoryId se agrega AL FINAL de la firma para no romper llamadas
        // posicionales existentes; filtra por la categoría y todas sus descendientes.
        if (categoryId.HasValue)
        {
            var subtreeIds = await _context.ResolveCategorySubtreeIdsAsync(categoryId.Value, token, _cache);
            query = query.Where(p => _context.ProductCategories.Any(pc => pc.ProductId == p.Id && subtreeIds.Contains(pc.CategoryId)));
        }

        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            var status = statusFilter.ToLower().Trim();
            if (status == "active")
            {
                query = query.Where(p => p.IsActive && !p.IsDeleted);
            }
            else if (status == "inactive")
            {
                query = query.Where(p => !p.IsActive && !p.IsDeleted);
            }
            else if (status == "deleted" || status == "archived")
            {
                query = query.Where(p => p.IsDeleted);
            }
        }

        if (!string.IsNullOrWhiteSpace(filter))
        {
            string lower = filter.Trim().ToLower();
            if (_context.Database.IsNpgsql())
            {
                var pattern = ToLikePattern(lower);
                query = query.Where(p => EF.Functions.ILike(p.Name, pattern) || EF.Functions.ILike(p.SKU, pattern));
            }
            else
            {
                query = query.Where(p => p.Name.ToLower().Contains(lower) || p.SKU.ToLower().Contains(lower));
            }
        }

        var baseQuery = query;

        IOrderedQueryable<Product> orderedQuery = (sortBy?.ToLower().Trim()) switch
        {
            "name" => isDescending 
                ? query.OrderByDescending(p => p.Name) 
                : query.OrderBy(p => p.Name),

            "price" or "priceretail" => isDescending 
                ? query.OrderByDescending(p => p.PriceRetailUSD > 0 ? p.PriceRetailUSD : p.PriceUSD).ThenByDescending(p => p.Name)
                : query.OrderBy(p => p.PriceRetailUSD > 0 ? p.PriceRetailUSD : p.PriceUSD).ThenBy(p => p.Name),

            "cost" or "costprice" => isDescending 
                ? query.OrderByDescending(p => p.CostPriceUSD > 0 ? p.CostPriceUSD : p.Cost).ThenByDescending(p => p.Name)
                : query.OrderBy(p => p.CostPriceUSD > 0 ? p.CostPriceUSD : p.Cost).ThenBy(p => p.Name),

            "stock" or "stockquantity" => isDescending 
                ? query.OrderByDescending(p => p.StockQuantity).ThenByDescending(p => p.Name)
                : query.OrderBy(p => p.StockQuantity).ThenBy(p => p.Name),

            "sku" or "barcode" => isDescending 
                ? query.OrderByDescending(p => (p.SKU ?? "").Length).ThenByDescending(p => p.SKU)
                : query.OrderBy(p => (p.SKU ?? "").Length).ThenBy(p => p.SKU),

            _ => isDescending ? query.OrderByDescending(p => p.Name) : query.OrderBy(p => p.Name)
        };

        // Lote 20: desempate estable en la misma dirección del orden principal para que
        // Skip/Take no repita ni omita productos con la misma clave de orden.
        IQueryable<Product> stableQuery = isDescending
            ? orderedQuery.ThenByDescending(p => p.Id)
            : orderedQuery.ThenBy(p => p.Id);

        var items = await stableQuery
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(p => new Core.DTOs.ProductDto
            {
                Id = p.Id,
                Name = p.Name,
                SKU = p.SKU,
                Description = p.Description,
                PriceUSD = p.PriceUSD,
                PriceRetailUSD = p.PriceRetailUSD,
                PriceWholesaleUSD = p.PriceWholesaleUSD,
                CostPriceUSD = p.CostPriceUSD,
                ProfitMarginRetail = p.ProfitMarginRetail,
                ProfitMarginWholesale = p.ProfitMarginWholesale,
                MinWholesaleQuantity = p.MinWholesaleQuantity,
                HasWholesale = p.HasWholesale,
                IsFractional = p.IsFractional,
                PriceBsS = p.PriceBsS,
                Cost = p.Cost,
                StockQuantity = p.StockQuantity,
                ProfitPercentage = p.ProfitPercentage,
                UnitOfMeasure = p.UnitOfMeasure,
                LowStockThreshold = p.LowStockThreshold,
                IsCashAdvance = p.IsCashAdvance,
                IsActive = p.IsActive,
                IsDeleted = p.IsDeleted,
                ReservedQuantity = p.ReservedQuantity,
                ParentProductId = p.ParentProductId,
                ParentIsStockShared = p.ParentProduct != null && p.ParentProduct.IsStockShared,
                IsGroupHeader = p.IsGroupHeader,
                IsStockShared = p.IsStockShared,
                HasIndependentPricing = p.HasIndependentPricing,
                ConversionFactor = p.ConversionFactor,
                GroupKey = p.GroupKey,
                // 8.185-fix: las reglas de redondeo por articulo viajan en el listado paginado del
                // catalogo — sin estas dos columnas la grilla WPF las pierde (regla null => Bs.S
                // canonico en pantalla mientras el POS, que resuelve server-side, muestra el efectivo).
                RoundingRuleUsd = p.RoundingRuleUsd,
                RoundingRuleCashBs = p.RoundingRuleCashBs,
                VariantCount = 0,
                ConsolidatedStock = p.StockQuantity,
                // 8.192: Batch loading de categorias posterior para evitar subconsulta correlacionada N+1
            })
            .ToListAsync(token);

        var totalCount = page == 1 && items.Count < pageSize
            ? items.Count
            : await baseQuery.CountAsync(token);

        await PopulateGroupHeaderMetricsAsync(items, token);

        // 8.192: Carga en lote de categorias asociadas para los items de la pagina actual
        if (items.Count > 0)
        {
            var productIds = items.Select(x => x.Id).ToList();
            var categoryLinks = await _context.ProductCategories.AsNoTracking()
                .Where(pc => productIds.Contains(pc.ProductId))
                .OrderBy(pc => pc.Category.Name)
                .Select(pc => new { pc.ProductId, Category = new Core.DTOs.CategoryRefDto(pc.CategoryId, pc.Category.Name) })
                .ToListAsync(token);

            var categoryLookup = categoryLinks
                .GroupBy(x => x.ProductId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<Core.DTOs.CategoryRefDto>)g.Select(x => x.Category).ToList());

            foreach (var item in items)
            {
                if (categoryLookup.TryGetValue(item.Id, out var cats))
                {
                    item.Categories = cats;
                }
            }
        }

        // 8.186-T1 (S1/S3): proyección server-side del efectivo Detal/Mayor para la grilla web con
        // UNA lectura de regla/tasa/toggle por request (la regla cruda ya viaja en el DTO).
        if (items.Count > 0)
        {
            var defaultCashRule = await ResolveDefaultCashRoundingRuleAsync();
            await ProjectEffectiveBsSBatchAsync(items, defaultCashRule, token);
        }

        return new Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>
        {
            Items = items,
            TotalCount = totalCount,
            HasMore = (page * pageSize) < totalCount
        };
    }

    /// <summary>
    /// Paso 14 (F2-WU4, F2-S4): productos del filtro de categoría. El subárbol se resuelve con el
    /// mismo BFS en memoria que el resto del catálogo; <paramref name="includeSubtree"/> false
    /// limita la búsqueda a la categoría raíz. Los Ids devueltos son distintos y ordenados para
    /// que el filtro sea determinista entre proveedores.
    /// </summary>
    public async Task<IReadOnlyList<int>> GetProductIdsByCategoryAsync(
        IReadOnlyCollection<int> categoryIds,
        bool includeSubtree,
        System.Threading.CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(categoryIds);
        if (categoryIds.Count == 0)
        {
            return Array.Empty<int>();
        }

        var resolvedCategoryIds = new HashSet<int>();
        foreach (var categoryId in categoryIds.Distinct())
        {
            if (!includeSubtree)
            {
                resolvedCategoryIds.Add(categoryId);
                continue;
            }

            // ResolveCategorySubtreeIdsAsync includes the root and returns an empty set when the
            // category does not exist, so unknown ids never magnify the report.
            foreach (var subtreeId in await _context.ResolveCategorySubtreeIdsAsync(categoryId, cancellationToken, _cache))
            {
                resolvedCategoryIds.Add(subtreeId);
            }
        }

        if (resolvedCategoryIds.Count == 0)
        {
            return Array.Empty<int>();
        }

        var productIds = await _context.ProductCategories.AsNoTracking()
            .Where(link => resolvedCategoryIds.Contains(link.CategoryId))
            .Select(link => link.ProductId)
            .Distinct()
            .ToListAsync(cancellationToken);

        productIds.Sort();
        return productIds;
    }

    /// <summary>
    /// Paso 14 (F2-WU4, F2-S4): nombre y categoría de cada producto para los desgloses. Cuando un
    /// producto pertenece a varias categorías se elige la de menor Id para que el reporte no
    /// cambie de categoría entre corridas; los productos sin categoría se devuelven con los
    /// campos de categoría en null.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, Core.DTOs.ProfitabilityProductInfoDto>> GetProductCategoryInfoAsync(
        IReadOnlyCollection<int> productIds,
        System.Threading.CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(productIds);
        var ids = productIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<int, Core.DTOs.ProfitabilityProductInfoDto>();
        }

        var products = await _context.Products.AsNoTracking()
            .Where(product => ids.Contains(product.Id))
            .Select(product => new { product.Id, product.Name })
            .ToListAsync(cancellationToken);

        var links = await _context.ProductCategories.AsNoTracking()
            .Where(link => ids.Contains(link.ProductId))
            .Select(link => new { link.ProductId, link.CategoryId, link.Category.Name })
            .ToListAsync(cancellationToken);

        var firstCategoryByProduct = links
            .GroupBy(link => link.ProductId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(link => link.CategoryId).First());

        var info = new Dictionary<int, Core.DTOs.ProfitabilityProductInfoDto>(products.Count);
        foreach (var product in products)
        {
            firstCategoryByProduct.TryGetValue(product.Id, out var category);
            info[product.Id] = new Core.DTOs.ProfitabilityProductInfoDto
            {
                ProductId = product.Id,
                ProductName = product.Name,
                CategoryId = category?.CategoryId,
                CategoryName = category?.Name
            };
        }

        return info;
    }

    // Paso 15 (S1-S3): snapshot de catalogo del reporte de rotacion. Dos consultas acotadas
    // (productos + puente de categorias), sin cargar entidades completas. Los filtros resuelven
    // la familia compartida con EXISTS sobre variantes, sin materializarlas.
    public async Task<IReadOnlyList<Core.DTOs.InventoryRotationProductSnapshotDto>> GetInventoryRotationProductsAsync(
        IReadOnlyCollection<int>? productIds,
        string? searchText,
        System.Threading.CancellationToken cancellationToken = default)
    {
        if (productIds is { Count: 0 })
        {
            return Array.Empty<Core.DTOs.InventoryRotationProductSnapshotDto>();
        }

        // Lote 9: incluye cabeceras de grupo con stock compartido (donde vive el stock físico/costo
        // compartido) y excluye sus variantes para no perder capital ni duplicar alertas de agotado.
        IQueryable<Product> query = _context.Products.AsNoTracking()
            .Where(product =>
                !product.IsDeleted
                && !product.IsCashAdvance
                && (!product.IsGroupHeader || product.IsStockShared)
                && (product.ParentProductId == null || product.ParentProduct == null || !product.ParentProduct.IsStockShared));

        if (productIds is not null)
        {
            var ids = productIds.Distinct().ToList();
            // Rotación: una categoría puede estar vinculada solo a una variante; como la fila del
            // padre compartido es la que conserva el stock/costo, el filtro debe resolver la familia.
            query = query.Where(product =>
                ids.Contains(product.Id) ||
                (product.IsGroupHeader
                    && product.IsStockShared
                    && product.Variants.Any(variant => !variant.IsDeleted && ids.Contains(variant.Id))));
        }

        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var term = searchText.Trim().ToLowerInvariant();
            if (_context.Database.IsNpgsql())
            {
                var pattern = ToLikePattern(term);
                query = query.Where(product =>
                    EF.Functions.ILike(product.Name, pattern) ||
                    EF.Functions.ILike(product.SKU, pattern) ||
                    (product.IsGroupHeader
                        && product.IsStockShared
                        && product.Variants.Any(variant =>
                            !variant.IsDeleted &&
                            (EF.Functions.ILike(variant.Name, pattern) ||
                             EF.Functions.ILike(variant.SKU, pattern)))));
            }
            else
            {
                query = query.Where(product =>
                    product.Name.ToLower().Contains(term) ||
                    product.SKU.ToLower().Contains(term) ||
                    (product.IsGroupHeader
                        && product.IsStockShared
                        && product.Variants.Any(variant =>
                            !variant.IsDeleted &&
                            (variant.Name.ToLower().Contains(term) ||
                             variant.SKU.ToLower().Contains(term)))));
            }
        }

        var products = await query
            .Select(product => new
            {
                ProductId = product.Id,
                product.SKU,
                product.Name,
                product.IsActive,
                product.IsGroupHeader,
                product.IsStockShared,
                product.StockQuantity,
                product.CostPriceUSD,
                product.CreatedAt
            })
            .ToListAsync(cancellationToken);

        if (products.Count == 0)
        {
            return Array.Empty<Core.DTOs.InventoryRotationProductSnapshotDto>();
        }

        var sharedParentIds = products
            .Where(product => product.IsGroupHeader && product.IsStockShared)
            .Select(product => product.ProductId)
            .ToList();

        var variantsByParent = sharedParentIds.Count == 0
            ? new Dictionary<int, IReadOnlyList<Core.DTOs.InventoryRotationSharedVariantDto>>()
            : (await _context.Products.AsNoTracking()
                .Where(variant => !variant.IsDeleted
                    && variant.ParentProductId.HasValue
                    && sharedParentIds.Contains(variant.ParentProductId.Value))
                .Select(variant => new
                {
                    variant.Id,
                    ParentId = variant.ParentProductId!.Value,
                    variant.ConversionFactor
                })
                .ToListAsync(cancellationToken))
                .GroupBy(variant => variant.ParentId)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<Core.DTOs.InventoryRotationSharedVariantDto>)group
                        .Select(variant => new Core.DTOs.InventoryRotationSharedVariantDto(
                            variant.Id,
                            variant.ConversionFactor > 0m ? variant.ConversionFactor : 1m))
                        .ToList());

        var productIdSet = products.Select(product => product.ProductId).ToList();
        // La categoría de una familia con stock compartido puede estar solo en sus variantes:
        // se cargan esos vínculos para que la fila del padre no quede "sin categoría".
        var categoryLookupProductIds = productIdSet
            .Concat(variantsByParent.Values.SelectMany(variants => variants).Select(variant => variant.VariantProductId))
            .Distinct()
            .ToList();
        var links = await _context.ProductCategories.AsNoTracking()
            .Where(link => categoryLookupProductIds.Contains(link.ProductId))
            .Select(link => new { link.ProductId, link.CategoryId, link.Category.Name })
            .ToListAsync(cancellationToken);

        var firstCategoryByProduct = links
            .GroupBy(link => link.ProductId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(link => link.CategoryId).First());

        return products
            .Select(product =>
            {
                firstCategoryByProduct.TryGetValue(product.ProductId, out var category);
                variantsByParent.TryGetValue(product.ProductId, out var sharedVariants);
                if (category is null && sharedVariants is not null)
                {
                    category = sharedVariants
                        .Select(variant => firstCategoryByProduct.TryGetValue(variant.VariantProductId, out var variantCategory)
                            ? variantCategory
                            : null)
                        .Where(variantCategory => variantCategory is not null)
                        .OrderBy(variantCategory => variantCategory!.CategoryId)
                        .FirstOrDefault();
                }
                return new Core.DTOs.InventoryRotationProductSnapshotDto
                {
                    ProductId = product.ProductId,
                    SKU = product.SKU,
                    Name = product.Name,
                    CategoryId = category?.CategoryId,
                    CategoryName = category?.Name,
                    IsActive = product.IsActive,
                    StockQuantity = product.StockQuantity,
                    CostPriceUsd = product.CostPriceUSD,
                    CreatedAtUtc = DateTime.SpecifyKind(product.CreatedAt, DateTimeKind.Utc),
                    SharedStockVariants = sharedVariants
                        ?? Array.Empty<Core.DTOs.InventoryRotationSharedVariantDto>()
                };
            })
            .ToList();
    }

    private static bool IsValidSkuFormat(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > SkuNormalizer.MaxLength)
        {
            return false;
        }

        foreach (char c in value)
        {
            bool allowed = (c >= 'A' && c <= 'Z')
                || (c >= 'a' && c <= 'z')
                || (c >= '0' && c <= '9')
                || c == '-'
                || c == '_';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    private static string ToLikePattern(string term)
    {
        var escaped = term
            .Replace("\\", "\\\\")
            .Replace("%", "\\%")
            .Replace("_", "\\_");
        return $"%{escaped}%";
    }

    private async Task PopulateGroupHeaderMetricsAsync(
        IReadOnlyList<Core.DTOs.ProductQuickInfoDto> items,
        System.Threading.CancellationToken token)
    {
        var groupHeaderIds = items.Where(i => i.IsGroupHeader).Select(i => i.Id).ToList();
        if (groupHeaderIds.Count == 0)
        {
            return;
        }

        var metrics = await LoadGroupHeaderMetricsAsync(groupHeaderIds, token);
        foreach (var item in items)
        {
            if (!item.IsGroupHeader) continue;
            metrics.TryGetValue(item.Id, out var m);
            item.VariantCount = m.VariantCount;
            if (!item.IsStockShared)
            {
                item.ConsolidatedStock = m.VariantsStock;
            }
        }
    }

    private async Task PopulateGroupHeaderMetricsAsync(
        IReadOnlyList<Core.DTOs.ProductDto> items,
        System.Threading.CancellationToken token)
    {
        var groupHeaderIds = items.Where(i => i.IsGroupHeader).Select(i => i.Id).ToList();
        if (groupHeaderIds.Count == 0)
        {
            return;
        }

        var metrics = await LoadGroupHeaderMetricsAsync(groupHeaderIds, token);
        foreach (var item in items)
        {
            if (!item.IsGroupHeader) continue;
            metrics.TryGetValue(item.Id, out var m);
            item.VariantCount = m.VariantCount;
            if (!item.IsStockShared)
            {
                item.ConsolidatedStock = m.VariantsStock;
            }
        }
    }

    private async Task<Dictionary<int, (int VariantCount, decimal VariantsStock)>> LoadGroupHeaderMetricsAsync(
        List<int> groupHeaderIds,
        System.Threading.CancellationToken token)
    {
        var rows = await _context.Products.AsNoTracking()
            .Where(v => !v.IsDeleted && v.ParentProductId.HasValue && groupHeaderIds.Contains(v.ParentProductId.Value))
            .GroupBy(v => v.ParentProductId!.Value)
            .Select(g => new
            {
                ParentId = g.Key,
                VariantCount = g.Count(),
                VariantsStock = g.Sum(v => v.StockQuantity)
            })
            .ToListAsync(token);

        return rows.ToDictionary(r => r.ParentId, r => (r.VariantCount, r.VariantsStock));
    }
}
