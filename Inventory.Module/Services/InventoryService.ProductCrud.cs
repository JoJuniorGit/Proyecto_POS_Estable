using Core.DTOs;
using Core.Entities;
using Core.Extensions;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Inventory.Module.Services;

public partial class InventoryService : IProductManagementService, IReservationService
{
    public async Task<ProductDto> CreateProductFromDtoAsync(CreateProductDto request, System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureCatalogMutationPermission();

        // 8.184-T2 (S5): whitelist zero-trust de las reglas de redondeo por artículo ANTES de crear
        // (los enums viajan como enteros; un valor fuera del catálogo no debe llegar a la columna).
        ValidateRoundingRuleValue(request.RoundingRuleUsd, nameof(request.RoundingRuleUsd));
        ValidateRoundingRuleValue(request.RoundingRuleCashBs, nameof(request.RoundingRuleCashBs));

        // 8.179-T1 (S3): validar las categorías ANTES de crear para no dejar un producto a medias.
        var categoryIds = await ValidateCategoryIdsAsync(request.CategoryIds, cancellationToken);

        decimal retailUsd = request.PriceRetailUSD > 0 ? request.PriceRetailUSD : request.PriceUSD;
        decimal todayRate = await GetTodayExchangeRateAsync(cancellationToken);
        decimal canonicalPriceBsS = todayRate > 0
            ? Core.Helpers.PricingCalculator.ToBsSCeiling(retailUsd, todayRate)
            : Core.Helpers.PricingCalculator.RoundPriceUp(request.PriceBsS);

        var product = request.ToEntity(canonicalPriceBsS);
        var created = await CreateProductAsync(product, cancellationToken);

        if (categoryIds.Count > 0)
        {
            await ReplaceProductCategoriesAsync(created.Id, categoryIds, cancellationToken);
        }

        // Handoff 02: el alta local se publica como cambio Product (incluye la versión 1) para
        // que cualquier dispositivo la reciba por pull sin esperar un snapshot.
        var categorySyncIds = await _context.Categories
            .AsNoTracking()
            .Where(category => categoryIds.Contains(category.Id))
            .Select(category => category.SyncId)
            .ToListAsync(cancellationToken);
        CatalogSyncJournal.EnqueueProduct(
            _context,
            created,
            SyncOperation.Upsert,
            ProductPriceVersionWriter.ParseUserId(_currentUserService?.UserId),
            categorySyncIds,
            created.ActivePriceVersion);
        await _context.SaveChangesAsync(cancellationToken);

        return created.ToDto(canViewCost: true, await LoadCategoryRefsAsync(created.Id, cancellationToken));
    }

    public async Task UpdateProductFromDtoAsync(int id, UpdateProductDto request, System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureCatalogMutationPermission();

        var existing = await _context.Products.FindAsync(new object[] { id }, cancellationToken);
        if (existing == null) throw new KeyNotFoundException($"Producto con ID {id} no encontrado.");

        // 8.179-T1 (S3): null = no tocar las asignaciones actuales; lista vacía = quitar todas;
        // lista con IDs = reemplazar el set completo por esa lista (validada).
        List<int>? categoryIds = request.CategoryIds != null
            ? await ValidateCategoryIdsAsync(request.CategoryIds, cancellationToken)
            : null;

        decimal todayRate = await GetTodayExchangeRateAsync(cancellationToken);
        decimal canonicalPriceBsS = (request.PriceRetailUSD > 0 && todayRate > 0)
            ? Core.Helpers.PricingCalculator.ToBsSCeiling(request.PriceRetailUSD, todayRate)
            : (request.PriceBsS > 0 ? Core.Helpers.PricingCalculator.RoundPriceUp(request.PriceBsS) : existing.PriceBsS);

        existing.UpdateFromDto(request, canonicalPriceBsS);
        await UpdateProductAsync(existing, cancellationToken);

        if (categoryIds != null)
        {
            await ReplaceProductCategoriesAsync(id, categoryIds, cancellationToken);
        }

        // Handoff 02: el maestro se replica aparte de las versiones de precio (el writer ya
        // publicó la versión cuando correspondía). categoryIds null = no tocar asignaciones.
        IReadOnlyCollection<Guid>? categorySyncIds = null;
        if (categoryIds != null)
        {
            categorySyncIds = await _context.Categories
                .AsNoTracking()
                .Where(category => categoryIds.Contains(category.Id))
                .Select(category => category.SyncId)
                .ToListAsync(cancellationToken);
        }

        await CatalogSyncJournal.EnqueueProductAsync(
            _context,
            existing,
            SyncOperation.Upsert,
            ProductPriceVersionWriter.ParseUserId(_currentUserService?.UserId),
            categorySyncIds,
            cancellationToken: cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task<ProductDto?> GetProductDtoByIdAsync(int id, System.Threading.CancellationToken cancellationToken = default)
    {
        var product = await _context.Products
            .AsNoTracking()
            .AsSplitQuery()
            .Include(p => p.ParentProduct)
            .Include(p => p.Variants)
            .FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (product == null) return null;

        // 8.179-T1 (S3): Product no tiene navegación inversa al junction (molde SupplierProductCode);
        // las referencias de categoría se cargan con una consulta dedicada.
        return product.ToDto(canViewCost: true, await LoadCategoryRefsAsync(id, cancellationToken));
    }

    // 8.179-T1 (S3): valida que TODOS los CategoryIds existan y deduplica. Null/vacía → sin categorías.
    private async Task<List<int>> ValidateCategoryIdsAsync(IReadOnlyList<int>? categoryIds, System.Threading.CancellationToken cancellationToken)
    {
        if (categoryIds == null || categoryIds.Count == 0)
        {
            return new List<int>();
        }

        var distinctIds = categoryIds.Distinct().ToList();
        var existingIds = await _context.Categories.AsNoTracking()
            .Where(c => distinctIds.Contains(c.Id))
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);

        var missingIds = distinctIds.Except(existingIds).ToList();
        if (missingIds.Count > 0)
        {
            throw new ArgumentException($"Las categorías con ID {string.Join(", ", missingIds)} no existen.");
        }

        return distinctIds;
    }

    // 8.179-T1 (S3): el set provisto reemplaza por completo las asignaciones previas del producto.
    private async Task ReplaceProductCategoriesAsync(int productId, IReadOnlyList<int> categoryIds, System.Threading.CancellationToken cancellationToken)
    {
        var current = await _context.ProductCategories
            .Where(pc => pc.ProductId == productId)
            .ToListAsync(cancellationToken);
        _context.ProductCategories.RemoveRange(current);

        foreach (var categoryId in categoryIds)
        {
            _context.ProductCategories.Add(new ProductCategory { ProductId = productId, CategoryId = categoryId });
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    private async Task<List<CategoryRefDto>> LoadCategoryRefsAsync(int productId, System.Threading.CancellationToken cancellationToken)
    {
        return await _context.ProductCategories.AsNoTracking()
            .Where(pc => pc.ProductId == productId)
            .OrderBy(pc => pc.Category.Name)
            .Select(pc => new CategoryRefDto(pc.CategoryId, pc.Category.Name))
            .ToListAsync(cancellationToken);
    }

    private async Task<Product> CreateProductAsync(Product product, System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureCatalogMutationPermission();
        return await CreateProductCoreAsync(product, cancellationToken);
    }

    // System-internal provisioning (e.g. the cash-advance infrastructure product) must not require the acting user's catalog permission.
    public async Task<int> CreateSystemProductAsync(CreateSystemProductRequest request, System.Threading.CancellationToken cancellationToken = default)
    {
        var product = new Product
        {
            Name = request.Name,
            SKU = request.SKU,
            Description = request.Description ?? string.Empty,
            PriceRetailUSD = request.PriceRetailUSD,
            PriceUSD = request.PriceRetailUSD,
            StockQuantity = request.StockQuantity,
            IsCashAdvance = request.IsCashAdvance,
            IsActive = request.IsActive
        };

        var created = await CreateProductCoreAsync(product, cancellationToken);
        return created.Id;
    }

    private async Task<Product> CreateProductCoreAsync(Product product, System.Threading.CancellationToken cancellationToken)
    {
        if (product.IsCashAdvance)
        {
            ApplyCashAdvanceProductRules(product);
        }
        else if (product.IsGroupHeader)
        {
            ApplyGroupHeaderCreateRules(product);
        }
        else if (product.ParentProductId.HasValue)
        {
            await ApplyVariantCreateRulesAsync(product, cancellationToken);
        }
        else
        {
            ApplyStandaloneProductRules(product);
        }

        ValidateProductSku(product.SKU, product.IsGroupHeader);

        if (await _context.Products.AnyAsync(p => p.SKU == product.SKU && !p.IsDeleted, cancellationToken))
        {
            throw new InvalidOperationException($"Product with SKU {product.SKU} already exists.");
        }

        ValidateAndCalculateProductPrices(product);

        _context.Products.Add(product);
        AddInitialStockMovement(product);
        // Handoff 02 (D5): primero se persiste el producto (Id real) y luego su versión 1. EF no
        // puede ordenar dos entidades Added con FK circular (Product <-> ProductPriceVersion).
        await _context.SaveChangesAsync(cancellationToken);

        await ProductPriceVersionWriter.AppendAsync(
            _context,
            product,
            ProductPriceVersionSource.Manual,
            createdBy: ProductPriceVersionWriter.ParseUserId(_currentUserService?.UserId),
            resolveVersionNumberFromDatabase: false,
            cancellationToken: cancellationToken);
        await _context.SaveChangesAsync(cancellationToken);
        InvalidateProductSkuCache(product.SKU);
        if (product.ParentProduct != null) InvalidateProductSkuCache(product.ParentProduct.SKU);
        return product;
    }

    private static void ApplyCashAdvanceProductRules(Product product)
    {
        if (product.IsGroupHeader)
        {
            throw new ArgumentException("Un producto configurado como Servicio de Adelanto de Efectivo no puede ser un grupo de variantes.");
        }
        if (product.ParentProductId.HasValue)
        {
            throw new ArgumentException("Un producto configurado como Servicio de Adelanto de Efectivo no puede ser variante de un producto padre.");
        }

        product.IsFractional = false;
        product.UnitOfMeasure = UnitOfMeasureType.Und;
        product.StockQuantity = 0m;
        product.ReservedQuantity = 0m;
        product.LowStockThreshold = 0m;
        product.IsStockShared = false;
        product.HasIndependentPricing = false;
        product.ConversionFactor = 1.0000m;
    }

    private static void ApplyGroupHeaderCreateRules(Product product)
    {
        product.ConversionFactor = 1.0000m;
        if (string.IsNullOrWhiteSpace(product.SKU))
        {
            product.SKU = $"GRP-{DateTime.UtcNow.Ticks}";
        }
        product.ParentProductId = null;
        product.ReservedQuantity = 0m;
        if (!product.IsStockShared)
        {
            product.StockQuantity = 0m;
            product.LowStockThreshold = 0m;
        }
        if (string.IsNullOrWhiteSpace(product.GroupKey))
        {
            product.GroupKey = product.Name.Trim();
        }
        if (product.HasIndependentPricing)
        {
            ZeroIndependentPricingFields(product);
        }
    }

    private async Task ApplyVariantCreateRulesAsync(Product product, System.Threading.CancellationToken cancellationToken)
    {
        var parent = await _context.Products.FindAsync(new object[] { product.ParentProductId!.Value }, cancellationToken);
        if (parent == null || parent.IsDeleted)
        {
            throw new KeyNotFoundException($"Producto padre con ID {product.ParentProductId.Value} no encontrado.");
        }

        product.IsGroupHeader = false;
        product.IsStockShared = false;
        product.HasIndependentPricing = false;

        if (parent.IsStockShared)
        {
            product.StockQuantity = 0m;
            product.ReservedQuantity = 0m;
            product.LowStockThreshold = 0m;
            if (product.ConversionFactor < 0.0001m || product.ConversionFactor > 1_000_000m)
            {
                throw new ArgumentException(Core.Constants.InventoryMessages.ConversionFactorOutOfRange);
            }
        }
        else
        {
            product.ConversionFactor = 1.0000m;
        }

        if (!parent.HasIndependentPricing)
        {
            CopyPricingFromParent(product, parent);
        }
    }

    private static void ApplyStandaloneProductRules(Product product)
    {
        product.IsStockShared = false;
        product.HasIndependentPricing = false;
        product.ConversionFactor = 1.0000m;
    }

    private static void CopyPricingFromParent(Product product, Product parent)
    {
        product.PriceRetailUSD = parent.PriceRetailUSD;
        product.PriceWholesaleUSD = parent.PriceWholesaleUSD;
        product.CostPriceUSD = parent.CostPriceUSD;
        product.ProfitMarginRetail = parent.ProfitMarginRetail;
        product.ProfitMarginWholesale = parent.ProfitMarginWholesale;
        product.HasWholesale = parent.HasWholesale;
        product.IsFractional = parent.IsFractional;
        product.UnitOfMeasure = parent.UnitOfMeasure;
        product.MinWholesaleQuantity = parent.MinWholesaleQuantity;
        product.PriceUSD = parent.PriceRetailUSD;
        product.Cost = parent.CostPriceUSD;
        product.ProfitPercentage = parent.ProfitMarginRetail;
    }

    private static void ZeroIndependentPricingFields(Product product)
    {
        product.CostPriceUSD = 0m;
        product.Cost = 0m;
        product.ProfitMarginRetail = 0m;
        product.ProfitPercentage = 0m;
        product.PriceRetailUSD = 0m;
        product.PriceUSD = 0m;
        product.PriceBsS = 0m;
        product.HasWholesale = false;
        product.ProfitMarginWholesale = 0m;
        product.PriceWholesaleUSD = 0m;
    }

    private void AddInitialStockMovement(Product product)
    {
        if (product.StockQuantity > 0)
        {
            _context.StockMovements.Add(new StockMovement
            {
                Product = product,
                QuantityChange = product.StockQuantity,
                NewStockLevel = product.StockQuantity,
                Reason = "Carga inicial",
                SaleId = null,
                MovementDate = DateTime.UtcNow,
                UserId = _currentUserService?.UserId,
                // 8.177-T1: alta de catálogo = movimiento de Sistema con motivo Carga inicial y
                // snapshot del costo del producto en el momento del movimiento.
                OriginType = StockMovementOriginType.System,
                ReasonCode = StockMovementReason.InitialLoad,
                UnitCostUSD = product.CostPriceUSD
            });
        }
    }

    public async Task SetProductStatusAsync(int id, bool isActive, bool isDeleted, System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureCatalogMutationPermission();
        var product = await _context.Products.FindAsync(new object[] { id }, cancellationToken);
        if (product != null)
        {
            product.IsActive = isActive;
            product.IsDeleted = isDeleted;
            product.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
            CatalogSyncJournal.EnqueueProduct(
                _context,
                product,
                isDeleted ? SyncOperation.Delete : SyncOperation.Upsert,
                ProductPriceVersionWriter.ParseUserId(_currentUserService?.UserId));
            await _context.SaveChangesAsync(cancellationToken);
            InvalidateProductSkuCache(product.SKU);
            if (product.IsGroupHeader) InvalidateAllProductCaches();
        }
    }

    public async Task RestoreProductAsync(int id, System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureCatalogMutationPermission();
        await SetProductStatusAsync(id, isActive: true, isDeleted: false, cancellationToken);
    }

    public async Task<string> DeleteProductAsync(int id, bool forceHardDelete = false, System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureCatalogMutationPermission();
        var product = await _context.Products.FindAsync(new object[] { id }, cancellationToken);
        if (product == null) return "not_found";

        if (product.IsGroupHeader)
        {
            int activeVariants = await _context.Products.CountAsync(p => p.ParentProductId == id && !p.IsDeleted, cancellationToken);
            if (activeVariants > 0)
            {
                throw new InvalidOperationException($"No se puede eliminar el producto padre '{product.Name}' porque contiene {activeVariants} variantes asociadas. Desvincule o elimine primero las variantes.");
            }
        }

        string result = "archived";
        if (forceHardDelete)
        {
            try
            {
                _context.Products.Remove(product);
                await _context.SaveChangesAsync(cancellationToken);
                result = "hard_deleted";
            }
            catch (DbUpdateException ex)
            {
                Core.Logging.AppLogger.LogWarn($"[DeleteProductAsync] Hard delete del producto {product.Id}/{product.SKU} degradado a archivo por restricción referencial: {ex.Message}", "Inventory");
                _context.Entry(product).State = Microsoft.EntityFrameworkCore.EntityState.Unchanged;
                product.IsActive = false;
                product.IsDeleted = true;
                product.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync(cancellationToken);
                result = "archived";
            }
        }
        else
        {
            product.IsActive = false;
            product.IsDeleted = true;
            product.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(cancellationToken);
            result = "archived";
        }

        InvalidateProductSkuCache(product.SKU);
        if (product.IsGroupHeader || product.ParentProductId != null) InvalidateAllProductCaches();

        CatalogSyncJournal.EnqueueProduct(
            _context,
            product,
            SyncOperation.Delete,
            ProductPriceVersionWriter.ParseUserId(_currentUserService?.UserId));
        await _context.SaveChangesAsync(cancellationToken);

        return result;
    }

    public async Task<int> GetActiveReservationsCountAsync(string referenceId, System.Threading.CancellationToken cancellationToken = default)
    {
        return await _context.StockReservations
            .AsNoTracking()
            .CountAsync(r => !r.IsConfirmed && r.ExpiryDate > DateTime.UtcNow && r.ReferenceId == referenceId, cancellationToken);
    }

    public async Task<bool?> ValidateReservationOwnershipAsync(int reservationId, string userRef, System.Threading.CancellationToken cancellationToken = default)
    {
        var reservation = await _context.StockReservations
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == reservationId, cancellationToken);

        if (reservation == null) return null;
        return reservation.ReferenceId != null && reservation.ReferenceId == userRef;
    }
}
