using System.Data.Common;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class SupplierInvoiceVariantBatchPropagationTests
{
    [Fact]
    public async Task ConfirmAsync_SharedPricingMultipleSiblingVariants_InheritsOverridesAndPropagatesOnceInBatch()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var interceptor = new PropagationQueryCountingInterceptor();
        await using var context = await CreateSqliteContextAsync(connection, interceptor);
        var service = CreateService(context);

        var parent = new Product
        {
            Name = "Refresco 2L Base",
            SKU = "PAR-SHARE-01",
            CostPriceUSD = 2m,
            Cost = 2m,
            StockQuantity = 10m,
            ProfitMarginRetail = 20m,
            ProfitMarginWholesale = 20m,
            ProfitPercentage = 20m,
            HasWholesale = false,
            MinWholesaleQuantity = 6m,
            IsGroupHeader = true,
            IsStockShared = true,
            HasIndependentPricing = false
        };
        context.Products.Add(parent);
        await context.SaveChangesAsync();

        var variantA = CreateVariant("VAR-A-6PK", parent, conversionFactor: 6m);
        var variantB = CreateVariant("VAR-B-12PK", parent, conversionFactor: 12m);
        var unbilledSibling = CreateVariant("VAR-C-3PK", parent, conversionFactor: 3m);
        context.Products.AddRange(variantA, variantB, unbilledSibling);
        await context.SaveChangesAsync();

        var supplier = new Supplier
        {
            RifOrNit = "J-900001",
            NormalizedRifOrNit = "J900001",
            CommercialName = "Distribuidora Variantes",
            NormalizedCommercialName = "DISTRIBUIDORA VARIANTES"
        };
        context.Suppliers.Add(supplier);
        await context.SaveChangesAsync();

        var line1 = new SupplierInvoiceLine
        {
            Name = variantA.Name,
            Quantity = 5m,
            UnitCostDocument = 18m,
            UnitCostUSD = 18m,
            Status = SupplierInvoiceLineStatus.Update,
            ResolvedProductId = variantA.Id,
            MatchMethod = MatchMethod.Barcode,
            IsApproved = true
        };
        var line2 = new SupplierInvoiceLine
        {
            Name = variantB.Name,
            Quantity = 5m,
            UnitCostDocument = 48m,
            UnitCostUSD = 48m,
            Status = SupplierInvoiceLineStatus.Update,
            ResolvedProductId = variantB.Id,
            MatchMethod = MatchMethod.Barcode,
            IsApproved = true
        };
        var invoice = new SupplierInvoice
        {
            SupplierId = supplier.Id,
            Status = SupplierInvoiceStatus.Draft,
            Lines = new List<SupplierInvoiceLine> { line1, line2 }
        };
        context.SupplierInvoices.Add(invoice);
        await context.SaveChangesAsync();

        interceptor.Reset();

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line1.Id, true, MarginRetailOverride: 30m, MarginWholesaleOverride: 15m),
            new ConfirmLineDto(line2.Id, true, MarginRetailOverride: null, MarginWholesaleOverride: null)
        }));

        // Batched propagation must query sibling variants by ParentProductId only ONCE for the whole invoice.
        Assert.Equal(1, interceptor.VariantPropagationSelectCount);

        context.ChangeTracker.Clear();
        var savedParent = await context.Products.AsNoTracking().SingleAsync(p => p.Id == parent.Id);
        var savedA = await context.Products.AsNoTracking().SingleAsync(p => p.Id == variantA.Id);
        var savedB = await context.Products.AsNoTracking().SingleAsync(p => p.Id == variantB.Id);
        var savedC = await context.Products.AsNoTracking().SingleAsync(p => p.Id == unbilledSibling.Id);

        // Line 1: 10@2 + 30@3 = 110 / 40 = 2.75. Line 2: 40@2.75 + 60@4 = 350 / 100 = 3.50.
        Assert.Equal(100m, savedParent.StockQuantity);
        Assert.Equal(3.5m, savedParent.CostPriceUSD);
        Assert.Equal(30m, savedParent.ProfitMarginRetail);
        Assert.Equal(15m, savedParent.ProfitMarginWholesale);
        Assert.True(savedParent.HasWholesale);

        foreach (var variant in new[] { savedA, savedB, savedC })
        {
            Assert.Equal(savedParent.CostPriceUSD, variant.CostPriceUSD);
            Assert.Equal(savedParent.Cost, variant.Cost);
            Assert.Equal(savedParent.PriceRetailUSD, variant.PriceRetailUSD);
            Assert.Equal(savedParent.PriceWholesaleUSD, variant.PriceWholesaleUSD);
            Assert.Equal(30m, variant.ProfitMarginRetail);
            Assert.Equal(15m, variant.ProfitMarginWholesale);
            Assert.True(variant.HasWholesale);
            Assert.Equal(savedParent.MinWholesaleQuantity, variant.MinWholesaleQuantity);
            Assert.Equal(savedParent.PriceRetailUSD, variant.PriceUSD);
            Assert.Equal(savedParent.PriceBsS, variant.PriceBsS);
            Assert.Equal(30m, variant.ProfitPercentage);
        }
    }

    [Fact]
    public async Task ConfirmAsync_SharedStockIndependentPricingVariants_DoesNotPropagateToSiblings()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var interceptor = new PropagationQueryCountingInterceptor();
        await using var context = await CreateSqliteContextAsync(connection, interceptor);
        var service = CreateService(context);

        var parent = new Product
        {
            Name = "Aceite Base",
            SKU = "PAR-IND-01",
            CostPriceUSD = 2m,
            Cost = 2m,
            StockQuantity = 10m,
            ProfitMarginRetail = 20m,
            ProfitMarginWholesale = 10m,
            ProfitPercentage = 20m,
            PriceRetailUSD = 2.40m,
            PriceUSD = 2.40m,
            IsGroupHeader = true,
            IsStockShared = true,
            HasIndependentPricing = true
        };
        context.Products.Add(parent);
        await context.SaveChangesAsync();

        var billedVariant = CreateVariant("VAR-IND-A", parent, conversionFactor: 6m);
        var siblingVariant = CreateVariant("VAR-IND-B", parent, conversionFactor: 12m);
        siblingVariant.CostPriceUSD = 24m;
        siblingVariant.Cost = 24m;
        siblingVariant.PriceRetailUSD = 30m;
        siblingVariant.PriceUSD = 30m;
        siblingVariant.ProfitMarginRetail = 25m;
        context.Products.AddRange(billedVariant, siblingVariant);
        await context.SaveChangesAsync();

        var supplier = new Supplier
        {
            RifOrNit = "J-900002",
            NormalizedRifOrNit = "J900002",
            CommercialName = "Proveedor Independiente",
            NormalizedCommercialName = "PROVEEDOR INDEPENDIENTE"
        };
        context.Suppliers.Add(supplier);
        await context.SaveChangesAsync();

        var line = new SupplierInvoiceLine
        {
            Name = billedVariant.Name,
            Quantity = 5m,
            UnitCostDocument = 18m,
            UnitCostUSD = 18m,
            Status = SupplierInvoiceLineStatus.Update,
            ResolvedProductId = billedVariant.Id,
            MatchMethod = MatchMethod.Barcode,
            IsApproved = true
        };
        var invoice = new SupplierInvoice
        {
            SupplierId = supplier.Id,
            Status = SupplierInvoiceStatus.Draft,
            Lines = new List<SupplierInvoiceLine> { line }
        };
        context.SupplierInvoices.Add(invoice);
        await context.SaveChangesAsync();

        interceptor.Reset();

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, MarginRetailOverride: 40m, MarginWholesaleOverride: null)
        }));

        Assert.Equal(0, interceptor.VariantPropagationSelectCount);

        context.ChangeTracker.Clear();
        var savedBilled = await context.Products.AsNoTracking().SingleAsync(p => p.Id == billedVariant.Id);
        var savedSibling = await context.Products.AsNoTracking().SingleAsync(p => p.Id == siblingVariant.Id);

        Assert.Equal(18m, savedBilled.CostPriceUSD);
        Assert.Equal(40m, savedBilled.ProfitMarginRetail);
        Assert.Equal(24m, savedSibling.CostPriceUSD);
        Assert.Equal(30m, savedSibling.PriceRetailUSD);
        Assert.Equal(25m, savedSibling.ProfitMarginRetail);
    }

    private static Product CreateVariant(string sku, Product parent, decimal conversionFactor) => new()
    {
        Name = sku,
        SKU = sku,
        ParentProductId = parent.Id,
        ConversionFactor = conversionFactor,
        CostPriceUSD = 2m,
        Cost = 2m,
        ProfitMarginRetail = 20m,
        ProfitMarginWholesale = 20m,
        ProfitPercentage = 20m,
        PriceRetailUSD = 2.40m,
        PriceUSD = 2.40m,
        HasWholesale = false,
        MinWholesaleQuantity = 6m
    };

    private static async Task<InventoryDbContext> CreateSqliteContextAsync(
        SqliteConnection connection,
        PropagationQueryCountingInterceptor interceptor)
    {
        var setupOptions = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseSqlite(connection)
            .Options;
        await using (var setupContext = new InventoryDbContext(setupOptions))
        {
            await setupContext.Database.EnsureCreatedAsync();
        }

        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;
        return new InventoryDbContext(options);
    }

    private static SupplierInvoiceService CreateService(InventoryDbContext context) => new(
        context,
        Mock.Of<ISystemSettingsService>(),
        Mock.Of<ISupplierProductSimilaritySearch>(),
        Mock.Of<ICurrentUserService>(),
        Mock.Of<IProductManagementService>());

    private sealed class PropagationQueryCountingInterceptor : DbCommandInterceptor
    {
        private int _variantPropagationSelectCount;

        public int VariantPropagationSelectCount => Volatile.Read(ref _variantPropagationSelectCount);

        public void Reset() => Interlocked.Exchange(ref _variantPropagationSelectCount, 0);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Inspect(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Inspect(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Inspect(DbCommand command)
        {
            var sql = command.CommandText;
            var whereIndex = sql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
            if (sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && whereIndex >= 0
                && sql[whereIndex..].Contains("ParentProductId", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _variantPropagationSelectCount);
            }
        }
    }
}
