using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Services;

public partial class InventoryService
{
    private const int VariantUnlinkAdvisoryLockClass = 12;


    public async Task<List<Core.DTOs.ProductDto>> GetVariantOptionsAsync(int parentProductId, System.Threading.CancellationToken cancellationToken = default)
    {
        var parent = await _context.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == parentProductId, cancellationToken);
        bool isStockShared = parent?.IsStockShared ?? false;
        decimal parentStock = parent?.StockQuantity ?? 0m;
        bool hasIndepPricing = parent?.HasIndependentPricing ?? false;

        var variants = await _context.Products
            .AsNoTracking()
            .Where(p => p.ParentProductId == parentProductId && !p.IsDeleted && p.IsActive)
            .OrderBy(p => p.Name)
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
                StockQuantity = isStockShared ? parentStock : p.StockQuantity,
                ProfitPercentage = p.ProfitPercentage,
                UnitOfMeasure = p.UnitOfMeasure,
                LowStockThreshold = p.LowStockThreshold,
                IsActive = p.IsActive,
                IsDeleted = p.IsDeleted,
                ReservedQuantity = isStockShared ? (parent != null ? parent.ReservedQuantity : 0m) : p.ReservedQuantity,
                ParentProductId = p.ParentProductId,
                ParentIsStockShared = isStockShared,
                IsGroupHeader = p.IsGroupHeader,
                IsStockShared = isStockShared,
                HasIndependentPricing = hasIndepPricing,
                ConversionFactor = p.ConversionFactor,
                GroupKey = p.GroupKey,
                ConsolidatedStock = isStockShared ? parentStock : p.StockQuantity,
                // 8.186-T1 (S1): regla cruda del artículo para resolver el efectivo server-side
                // (null = hereda el default global de Pricing), igual que el listado paginado.
                RoundingRuleCashBs = p.RoundingRuleCashBs,
            })
            .ToListAsync(cancellationToken);

        // 8.186-T1 (S1/S3): el selector de variantes web recibe los mismos precios efectivos que el
        // catálogo/POS con UNA lectura de regla/tasa/toggle por request.
        if (variants.Count > 0)
        {
            var defaultCashRule = await ResolveDefaultCashRoundingRuleAsync();
            await ProjectEffectiveBsSBatchAsync(variants, defaultCashRule, cancellationToken);
        }

        return variants;
    }

    public async Task<List<Core.DTOs.ProductDto>> GetParentProductsAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        var parents = await _context.Products
            .AsNoTracking()
            .Where(p => p.IsGroupHeader && !p.IsDeleted && p.IsActive)
            .OrderBy(p => p.Name)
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
                IsActive = p.IsActive,
                IsDeleted = p.IsDeleted,
                IsGroupHeader = p.IsGroupHeader,
                IsStockShared = p.IsStockShared,
                HasIndependentPricing = p.HasIndependentPricing,
                ConversionFactor = p.ConversionFactor,
                GroupKey = p.GroupKey,
                // 8.186-T1 (S1): misma semántica cruda que el paginado (null = hereda global).
                RoundingRuleCashBs = p.RoundingRuleCashBs,
                VariantCount = p.Variants.Count(v => !v.IsDeleted),
                ConsolidatedStock = p.IsStockShared 
                    ? p.StockQuantity 
                    : (p.Variants.Where(v => !v.IsDeleted).Sum(v => (decimal?)v.StockQuantity) ?? 0m),
            })
            .ToListAsync(cancellationToken);

        // 8.186-T1 (S1/S3): mismos campos efectivos que el resto de superficies de catálogo.
        if (parents.Count > 0)
        {
            var defaultCashRule = await ResolveDefaultCashRoundingRuleAsync();
            await ProjectEffectiveBsSBatchAsync(parents, defaultCashRule, cancellationToken);
        }

        return parents;
    }

    public async Task<Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>> GetCandidateVariantsPagedAsync(int parentId, string? filter, int page, int pageSize, System.Threading.CancellationToken token = default)
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 10;
        if (pageSize > 100) pageSize = 100;

        var query = _context.Products.AsNoTracking()
            .Where(p => !p.IsDeleted && p.IsActive && p.Id != parentId && !p.IsGroupHeader && p.ParentProductId != parentId && !p.IsCashAdvance);

        if (!string.IsNullOrWhiteSpace(filter))
        {
            var term = filter.Trim();
            if (_context.Database.IsNpgsql())
            {
                var pattern = $"%{term}%";
                query = query.Where(p => EF.Functions.ILike(p.Name, pattern) || EF.Functions.ILike(p.SKU, pattern));
            }
            else
            {
                var lower = term.ToLower();
                query = query.Where(p => p.Name.ToLower().Contains(lower) || p.SKU.ToLower().Contains(lower));
            }
        }

        int totalCount = await query.CountAsync(token);

        var items = await query
            .OrderBy(p => p.Name)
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
                ParentIsStockShared = false,
                IsGroupHeader = p.IsGroupHeader,
                IsStockShared = p.IsStockShared,
                HasIndependentPricing = p.HasIndependentPricing,
                ConversionFactor = p.ConversionFactor,
                GroupKey = p.GroupKey,
                ConsolidatedStock = p.StockQuantity,
            })
            .ToListAsync(token);

        return new Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>
        {
            Items = items,
            TotalCount = totalCount,
            HasMore = (page * pageSize) < totalCount
        };
    }

    public async Task<List<Core.DTOs.ProductDto>> LinkVariantsBatchAsync(int parentId, List<int> productIds, System.Threading.CancellationToken token = default)
    {
        EnsureCatalogMutationPermission();

        if (productIds == null || !productIds.Any())
        {
            return await GetVariantOptionsAsync(parentId, token);
        }

        var distinctIds = productIds.Distinct().ToList();

        // 8.16-H02 / PERF-02: la carga de entidades y la transacción viven DENTRO de CreateExecutionStrategy().ExecuteAsync()
        // para que ante reintentos de conexión/deadlock el ChangeTracker se limpie y cargue entidades frescas.
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            _context.ChangeTracker.Clear();
            await using var tx = _context.Database.IsRelational() ? await _context.Database.BeginTransactionAsync(token) : null;
            try
            {
                var parent = await _context.Products.FirstOrDefaultAsync(p => p.Id == parentId, token);
                if (parent == null || parent.IsDeleted)
                {
                    throw new KeyNotFoundException($"Producto padre con ID {parentId} no encontrado.");
                }
                if (!parent.IsGroupHeader)
                {
                    throw new ArgumentException($"El producto '{parent.Name}' (ID {parentId}) no está configurado como producto padre / agrupador.");
                }

                var candidates = await _context.Products
                    .Where(p => distinctIds.Contains(p.Id))
                    .ToListAsync(token);

                if (candidates.Count != distinctIds.Count)
                {
                    var foundIds = candidates.Select(c => c.Id).ToHashSet();
                    var missingIds = distinctIds.Where(id => !foundIds.Contains(id)).ToList();
                    throw new KeyNotFoundException($"No se encontraron los siguientes productos: {string.Join(", ", missingIds)}");
                }

                foreach (var prod in candidates)
                {
                    if (prod.IsDeleted)
                    {
                        throw new InvalidOperationException($"El producto '{prod.Name}' (ID {prod.Id}) está eliminado.");
                    }
                    if (prod.IsGroupHeader)
                    {
                        throw new ArgumentException($"El producto '{prod.Name}' (ID {prod.Id}) es un producto padre y no puede ser vinculado como variante.");
                    }
                    if (prod.IsCashAdvance)
                    {
                        throw new ArgumentException($"El producto '{prod.Name}' (ID {prod.Id}) es de avance de efectivo y no puede ser variante.");
                    }
                    if (prod.Id == parentId)
                    {
                        throw new ArgumentException("Un producto no puede ser variante de sí mismo.");
                    }
                    if (parent.IsStockShared && (prod.StockQuantity != 0m || prod.ReservedQuantity > 0m))
                    {
                        throw new InvalidOperationException(
                            $"No se puede vincular el producto '{prod.Name}' (SKU {prod.SKU}) al grupo con stock compartido '{parent.Name}' porque tiene stock propio ({prod.StockQuantity:G29}) o reservas activas ({prod.ReservedQuantity:G29}). Ajuste el stock a 0 y cancele las reservas primero.");
                    }
                }

                foreach (var child in candidates)
            {
                child.ParentProductId = parent.Id;
                child.GroupKey = parent.GroupKey;

                if (!parent.HasIndependentPricing)
                {
                    child.CostPriceUSD = parent.CostPriceUSD;
                    child.Cost = parent.CostPriceUSD;
                    child.ProfitMarginRetail = parent.ProfitMarginRetail;
                    child.ProfitPercentage = parent.ProfitMarginRetail;
                    child.PriceRetailUSD = parent.PriceRetailUSD;
                    child.ProfitMarginWholesale = parent.ProfitMarginWholesale;
                    child.PriceWholesaleUSD = parent.PriceWholesaleUSD;
                    child.HasWholesale = parent.HasWholesale;
                    child.MinWholesaleQuantity = parent.MinWholesaleQuantity;
                    child.PriceUSD = parent.PriceUSD;
                    child.PriceBsS = parent.PriceBsS;
                }

                if (parent.IsStockShared)
                {
                    child.StockQuantity = 0m;
                    if (child.ConversionFactor <= 0m)
                    {
                        child.ConversionFactor = 1.0000m;
                    }
                }
            }

            await _context.SaveChangesAsync(token);
            if (tx != null)
            {
                await tx.CommitAsync(token);
            }

            InvalidateAllProductCaches();
            Core.Logging.AppLogger.LogSecurityAudit($"[Catalog] Vinculación masiva de variantes al padre ID {parentId} ({parent.SKU}): {string.Join(", ", candidates.Select(c => $"{c.Id}:{c.SKU}"))} por usuario: {_currentUserService?.UserId ?? "System"}");

            return await GetVariantOptionsAsync(parentId, token);
            }
            catch (Exception)
            {
                if (tx != null)
                {
                    await tx.RollbackAsync(token);
                }
                throw;
            }
        });
    }

    public async Task<Core.DTOs.ProductDto> UnlinkVariantAsync(int parentId, int variantId, System.Threading.CancellationToken token = default)
    {
        EnsureCatalogMutationPermission();

        bool isRetry = false;
        var (parent, variant) = await _context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (isRetry)
            {
                _context.ChangeTracker.Clear();
            }
            isRetry = true;

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(token)
                : null;

            if (_context.Database.IsNpgsql())
            {
                await _context.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock({0}, {1})",
                    new object[] { VariantUnlinkAdvisoryLockClass, variantId },
                    token);
            }

            var loadedParent = await _context.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == parentId, token);
            if (loadedParent == null || loadedParent.IsDeleted)
            {
                throw new KeyNotFoundException($"Producto padre con ID {parentId} no encontrado.");
            }

            var loadedVariant = await _context.Products.FirstOrDefaultAsync(p => p.Id == variantId, token);
            if (loadedVariant == null || loadedVariant.IsDeleted)
            {
                throw new KeyNotFoundException($"Variante con ID {variantId} no encontrada.");
            }

            if (loadedVariant.ParentProductId != parentId)
            {
                throw new ArgumentException($"El producto '{loadedVariant.Name}' (ID {variantId}) no pertenece al producto padre ID {parentId}.");
            }

            // A shared-stock group keeps the reserved amount on the parent, so the variant's own
            // ReservedQuantity stays 0; an active source reservation is the authoritative signal.
            bool hasActiveSourceReservation = await _context.StockReservations
                .AsNoTracking()
                .AnyAsync(
                    r => r.SourceProductId == variantId
                        && !r.IsConfirmed
                        && r.ExpiryDate > DateTime.UtcNow,
                    token);

            if (loadedVariant.ReservedQuantity > 0 || hasActiveSourceReservation)
            {
                var warnMsg = $"Intento de desvincular variante '{loadedVariant.Name}' (ID {loadedVariant.Id}, SKU {loadedVariant.SKU}) con reserva activa (ReservedQuantity={loadedVariant.ReservedQuantity}, SourceReservation={hasActiveSourceReservation}). Padre ID: {parentId}. Usuario: {_currentUserService?.UserId ?? "Unknown"}";
                Core.Logging.AppLogger.LogWarn(warnMsg, "InventoryService.UnlinkVariant");
                throw new InvalidOperationException($"No se puede desvincular la variante '{loadedVariant.Name}' porque tiene una reserva de stock activa. Complete o cancele la reserva antes de desvincular.");
            }

            loadedVariant.ParentProductId = null;
            loadedVariant.ConversionFactor = 1.0000m;
            if (loadedParent.IsStockShared)
            {
                loadedVariant.StockQuantity = 0m;
                if (loadedVariant.LowStockThreshold <= 0m)
                {
                    loadedVariant.LowStockThreshold = 5.000m;
                }
            }
            else if (loadedVariant.LowStockThreshold <= 0m)
            {
                loadedVariant.LowStockThreshold = 5.000m;
            }

            await _context.SaveChangesAsync(token);
            if (transaction != null)
            {
                await transaction.CommitAsync(token);
            }

            return (loadedParent, loadedVariant);
        });

        InvalidateProductSkuCache(variant.SKU);
        InvalidateProductSkuCache(parent.SKU);
        _cache?.Remove($"variant_options_{parentId}");

        Core.Logging.AppLogger.LogSecurityAudit($"[Catalog] Desvinculación de variante ID {variant.Id} ({variant.SKU}) del padre ID {parentId} ({parent.SKU}) por usuario: {_currentUserService?.UserId ?? "System"} en {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");

        return new Core.DTOs.ProductDto
        {
            Id = variant.Id,
            Name = variant.Name,
            SKU = variant.SKU,
            Description = variant.Description,
            PriceUSD = variant.PriceUSD,
            PriceRetailUSD = variant.PriceRetailUSD,
            PriceWholesaleUSD = variant.PriceWholesaleUSD,
            CostPriceUSD = variant.CostPriceUSD,
            ProfitMarginRetail = variant.ProfitMarginRetail,
            ProfitMarginWholesale = variant.ProfitMarginWholesale,
            MinWholesaleQuantity = variant.MinWholesaleQuantity,
            HasWholesale = variant.HasWholesale,
            IsFractional = variant.IsFractional,
            PriceBsS = variant.PriceBsS,
            Cost = variant.Cost,
            StockQuantity = variant.StockQuantity,
            ProfitPercentage = variant.ProfitPercentage,
            UnitOfMeasure = variant.UnitOfMeasure,
            LowStockThreshold = variant.LowStockThreshold,
            IsCashAdvance = variant.IsCashAdvance,
            IsActive = variant.IsActive,
            IsDeleted = variant.IsDeleted,
            ReservedQuantity = variant.ReservedQuantity,
            ParentProductId = variant.ParentProductId,
            ParentIsStockShared = false,
            IsGroupHeader = variant.IsGroupHeader,
            IsStockShared = variant.IsStockShared,
            HasIndependentPricing = variant.HasIndependentPricing,
            ConversionFactor = variant.ConversionFactor,
            GroupKey = variant.GroupKey,
            ConsolidatedStock = variant.StockQuantity,
        };
    }
}
