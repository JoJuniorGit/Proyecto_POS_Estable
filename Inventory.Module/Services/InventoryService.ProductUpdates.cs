using Core.DTOs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using System;
using System.Threading.Tasks;

namespace Inventory.Module.Services;

public partial class InventoryService
{
    private async Task UpdateProductAsync(Product product, System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureCatalogMutationPermission();

        // 8.184-T2 (S5): whitelist zero-trust de las reglas de redondeo por artículo (las reglas
        // reemplazan por completo; null = heredar la política global) antes de persistir.
        ValidateRoundingRuleValue(product.RoundingRuleUsd, nameof(Product.RoundingRuleUsd));
        ValidateRoundingRuleValue(product.RoundingRuleCashBs, nameof(Product.RoundingRuleCashBs));

        var existing = await _context.Products.FindAsync(new object[] { product.Id }, cancellationToken);
        if (existing == null) throw new KeyNotFoundException($"Product {product.Id} not found");

        var entry = _context.Entry(existing);
        bool originalIsGroupHeader = entry.OriginalValues.GetValue<bool>(nameof(Product.IsGroupHeader));
        bool originalIsStockShared = entry.OriginalValues.GetValue<bool>(nameof(Product.IsStockShared));
        bool originalHasIndependentPricing = entry.OriginalValues.GetValue<bool>(nameof(Product.HasIndependentPricing));
        decimal originalConversionFactor = entry.OriginalValues.GetValue<decimal>(nameof(Product.ConversionFactor));

        EnsureGroupFlagsUnchanged(product, originalIsGroupHeader, originalIsStockShared, originalHasIndependentPricing);
        await EnsureUnmarkingGroupWithoutVariantsAsync(product, cancellationToken);
        await ApplyUpdateProductRulesAsync(product, existing, originalConversionFactor, cancellationToken);

        ValidateProductSku(product.SKU, product.IsGroupHeader);
        ValidateAndCalculateProductPrices(product);

        await PersistProductUpdateAsync(existing, product, cancellationToken);

        InvalidateProductSkuCache(product.SKU);
        if (product.IsGroupHeader || product.ParentProductId != null)
        {
            InvalidateAllProductCaches();
        }
    }

    private static void EnsureGroupFlagsUnchanged(Product product, bool originalIsGroupHeader, bool originalIsStockShared, bool originalHasIndependentPricing)
    {
        if (originalIsGroupHeader && (product.IsStockShared != originalIsStockShared || product.HasIndependentPricing != originalHasIndependentPricing))
        {
            throw new InvalidOperationException("No se permite cambiar las banderas de Stock Compartido o Precios Independientes en un grupo existente.");
        }
    }

    private async Task EnsureUnmarkingGroupWithoutVariantsAsync(Product product, System.Threading.CancellationToken cancellationToken)
    {
        if (product.IsGroupHeader)
        {
            return;
        }

        int activeVariants = await _context.Products.CountAsync(p => p.ParentProductId == product.Id && !p.IsDeleted, cancellationToken);
        if (activeVariants > 0)
        {
            throw new InvalidOperationException($"No se puede desmarcar el grupo '{product.Name}' porque tiene {activeVariants} variantes asociadas. Desvincule o elimine las variantes primero.");
        }
        product.IsStockShared = false;
        product.HasIndependentPricing = false;
    }

    private async Task ApplyUpdateProductRulesAsync(Product product, Product existing, decimal originalConversionFactor, System.Threading.CancellationToken cancellationToken)
    {
        if (product.IsCashAdvance)
        {
            ApplyCashAdvanceProductRules(product);
        }
        else if (product.IsGroupHeader)
        {
            ApplyGroupHeaderUpdateRules(product, existing);
        }
        else if (product.ParentProductId.HasValue)
        {
            await ApplyVariantUpdateRulesAsync(product, originalConversionFactor, cancellationToken);
        }
        else
        {
            product.ConversionFactor = 1.0000m;
        }
    }

    private static void ApplyGroupHeaderUpdateRules(Product product, Product existing)
    {
        product.ConversionFactor = 1.0000m;
        if (string.IsNullOrWhiteSpace(product.SKU))
        {
            product.SKU = existing.SKU;
        }
        product.ParentProductId = null;
        if (!product.IsStockShared)
        {
            product.StockQuantity = 0m;
            product.ReservedQuantity = 0m;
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

    private async Task ApplyVariantUpdateRulesAsync(Product product, decimal originalConversionFactor, System.Threading.CancellationToken cancellationToken)
    {
        var parent = await _context.Products.FindAsync(new object[] { product.ParentProductId!.Value }, cancellationToken);
        if (parent != null && !parent.IsDeleted)
        {
            product.IsGroupHeader = false;
            product.IsStockShared = false;
            product.HasIndependentPricing = false;

            if (parent.IsStockShared)
            {
                product.StockQuantity = 0m;
                product.ReservedQuantity = 0m;
                product.LowStockThreshold = 0m;
                decimal factor = product.ConversionFactor > 0 ? product.ConversionFactor : (originalConversionFactor > 0 ? originalConversionFactor : 1.0000m);
                if (factor < 0.0001m || factor > 1_000_000m)
                {
                    throw new ArgumentException(Core.Constants.InventoryMessages.ConversionFactorOutOfRange);
                }
                product.ConversionFactor = factor;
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
        else
        {
            product.ConversionFactor = 1.0000m;
        }
    }

    private async Task PersistProductUpdateAsync(Product existing, Product product, System.Threading.CancellationToken cancellationToken)
    {
        await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            await using var tx = _context.Database.IsRelational() ? await _context.Database.BeginTransactionAsync(cancellationToken) : null;

            // Handoff 02 (D5): la entidad ya llega mutada desde UpdateFromDto; los valores
            // originales del change tracker son la única fuente del "antes" para decidir si hay
            // una versión nueva. El puntero/counter de versiones no participan del diff.
            var before = CaptureOriginalPriceState(_context.Entry(existing));
            _context.Entry(existing).CurrentValues.SetValues(product);
            existing.UpdatedAt = DateTime.UtcNow;

            Guid? batchSyncId = null;
            if (ProductPriceVersionWriter.HasPriceChanged(before, existing))
            {
                batchSyncId = Guid.CreateVersion7();
                await ProductPriceVersionWriter.AppendAsync(
                    _context,
                    existing,
                    ProductPriceVersionSource.Manual,
                    batchSyncId: batchSyncId,
                    createdBy: ProductPriceVersionWriter.ParseUserId(_currentUserService?.UserId),
                    journal: true,
                    cancellationToken: cancellationToken);
            }

            await _context.SaveChangesAsync(cancellationToken);

            if (existing.IsGroupHeader && !existing.HasIndependentPricing)
            {
                await PropagateGroupPricingToVariantsAsync(existing, batchSyncId, cancellationToken);
            }

            if (tx != null)
            {
                await tx.CommitAsync(cancellationToken);
            }
        }, cancellationToken);
    }

    private static Product CaptureOriginalPriceState(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<Product> entry)
    {
        var original = entry.OriginalValues;
        return new Product
        {
            PriceUSD = original.GetValue<decimal>(nameof(Product.PriceUSD)),
            PriceRetailUSD = original.GetValue<decimal>(nameof(Product.PriceRetailUSD)),
            PriceWholesaleUSD = original.GetValue<decimal>(nameof(Product.PriceWholesaleUSD)),
            ProfitMarginRetail = original.GetValue<decimal>(nameof(Product.ProfitMarginRetail)),
            ProfitMarginWholesale = original.GetValue<decimal>(nameof(Product.ProfitMarginWholesale)),
            RoundingRuleUsd = original.GetValue<RoundingRuleType?>(nameof(Product.RoundingRuleUsd)),
            RoundingRuleCashBs = original.GetValue<RoundingRuleType?>(nameof(Product.RoundingRuleCashBs))
        };
    }

    private async Task PropagateGroupPricingToVariantsAsync(
        Product product,
        Guid? batchSyncId,
        System.Threading.CancellationToken cancellationToken)
    {
        var variants = await _context.Products
            .Where(p => p.ParentProductId == product.Id && !p.IsDeleted)
            .ToListAsync(cancellationToken);

        var createdBy = ProductPriceVersionWriter.ParseUserId(_currentUserService?.UserId);
        foreach (var variant in variants)
        {
            var before = ProductPriceVersionWriter.CapturePriceState(variant);
            ProductPriceVersionWriter.CopyPricingFields(product, variant);
            variant.UpdatedAt = DateTime.UtcNow;

            if (ProductPriceVersionWriter.HasPriceChanged(before, variant))
            {
                await ProductPriceVersionWriter.AppendAsync(
                    _context,
                    variant,
                    ProductPriceVersionSource.Manual,
                    batchSyncId: batchSyncId,
                    createdBy: createdBy,
                    journal: true,
                    cancellationToken: cancellationToken);
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
    }

    // 8.184-T2 (S5): las reglas de redondeo viajan como enteros desde el cliente (el API no usa
    // JsonStringEnumConverter); un valor fuera del catálogo se rechaza (400 vía ArgumentException,
    // molde de la política de redondeo del bulk y del confirm de facturas). null = heredar global.
    private static void ValidateRoundingRuleValue(RoundingRuleType? value, string parameterName)
    {
        if (value.HasValue && !Enum.IsDefined(value.Value))
        {
            throw new ArgumentException("La regla de redondeo contiene un valor no reconocido.", parameterName);
        }
    }
}
