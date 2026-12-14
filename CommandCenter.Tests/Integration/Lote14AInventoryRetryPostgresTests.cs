using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 14A (S2): a transient failure AFTER SaveChangesAsync must trigger a real execution-strategy
/// retry. ProductUpdates and BulkPrices clear the failed attempt's tracker state and reload from the
/// database, so the retry persists the parent and its variants instead of confirming UpdatedCount=0
/// or leaving orphaned children.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote14AInventoryRetryPostgresTests
{
    private sealed class SimulatedTransientException : Exception
    {
        public SimulatedTransientException() : base("simulated transient failure after save") { }
    }

    /// <summary>Retries only the simulated transient failure, like NpgsqlRetryingExecutionStrategy does.</summary>
    private sealed class RetryOnceExecutionStrategy : ExecutionStrategy
    {
        public RetryOnceExecutionStrategy(ExecutionStrategyDependencies dependencies)
            : base(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(1))
        {
        }

        protected override bool ShouldRetryOn(Exception exception) => exception is SimulatedTransientException;
    }

    private sealed class RetryOnceExecutionStrategyFactory : IExecutionStrategyFactory
    {
        private readonly ExecutionStrategyDependencies _dependencies;

        public RetryOnceExecutionStrategyFactory(ExecutionStrategyDependencies dependencies)
        {
            _dependencies = dependencies;
        }

        public IExecutionStrategy Create() => new RetryOnceExecutionStrategy(_dependencies);
    }

    /// <summary>Fails exactly once, after a save has completed, to force the strategy to retry.</summary>
    private sealed class FailOnceAfterSaveInterceptor : SaveChangesInterceptor
    {
        private int _failures;

        public int SaveAttempts { get; private set; }
        public int FailuresThrown { get; private set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            SaveAttempts++;
            if (Interlocked.Exchange(ref _failures, 1) == 0)
            {
                FailuresThrown++;
                throw new SimulatedTransientException();
            }

            return new ValueTask<int>(result);
        }
    }

    private static Mock<ICurrentUserService> CreateAdminUser()
    {
        var mock = new Mock<ICurrentUserService>();
        mock.Setup(user => user.CanMutateCatalog).Returns(true);
        mock.Setup(user => user.UserId).Returns("l14a-retry-admin");
        return mock;
    }

    private static InventoryDbContext CreateRetryContext(
        IsolatedPostgresDatabase database,
        FailOnceAfterSaveInterceptor interceptor)
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseNpgsql(database.ConnectionString)
            .ReplaceService<IExecutionStrategyFactory, RetryOnceExecutionStrategyFactory>()
            .AddInterceptors(interceptor)
            .Options;
        return new InventoryDbContext(options);
    }

    private static async Task<(int ParentId, int[] VariantIds)> SeedPricedGroupAsync(IsolatedPostgresDatabase database)
    {
        await using var seed = database.CreateInventoryDbContext();
        seed.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = TimeZoneHelper.GetVenezuelaDate(),
            Rate = 50m,
            UpdatedAt = DateTime.UtcNow
        });

        var parent = new Product
        {
            SKU = "L14A-GRP",
            Name = "L14A Group",
            IsGroupHeader = true,
            IsStockShared = true,
            HasIndependentPricing = false,
            CostPriceUSD = 5m,
            ProfitMarginRetail = 100m,
            PriceRetailUSD = 10m,
            PriceUSD = 10m,
            IsActive = true
        };
        seed.Products.Add(parent);
        await seed.SaveChangesAsync();

        var first = new Product
        {
            SKU = "L14A-VAR-1",
            Name = "L14A Variant 1",
            ParentProductId = parent.Id,
            CostPriceUSD = 5m,
            ProfitMarginRetail = 100m,
            PriceRetailUSD = 10m,
            PriceUSD = 10m,
            IsActive = true
        };
        var second = new Product
        {
            SKU = "L14A-VAR-2",
            Name = "L14A Variant 2",
            ParentProductId = parent.Id,
            CostPriceUSD = 5m,
            ProfitMarginRetail = 100m,
            PriceRetailUSD = 10m,
            PriceUSD = 10m,
            IsActive = true
        };
        seed.Products.AddRange(first, second);
        await seed.SaveChangesAsync();

        return (parent.Id, new[] { first.Id, second.Id });
    }

    [Fact]
    public async Task UpdateProductFromDtoAsync_TransientFailureAfterSave_RetriesAndPersistsParentWithVariants()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        var (parentId, variantIds) = await SeedPricedGroupAsync(database);

        var interceptor = new FailOnceAfterSaveInterceptor();
        await using var context = CreateRetryContext(database, interceptor);
        var service = new InventoryService(context, CreateAdminUser().Object);

        await service.UpdateProductFromDtoAsync(parentId, new UpdateProductDto
        {
            Id = parentId,
            Name = "L14A Group Updated",
            SKU = "L14A-GRP",
            IsGroupHeader = true,
            IsStockShared = true,
            HasIndependentPricing = false,
            CostPriceUSD = 10m,
            ProfitMarginRetail = 50m,
            PriceRetailUSD = 15m,
            PriceWholesaleUSD = 0m,
            IsActive = true
        });

        Assert.Equal(1, interceptor.FailuresThrown);
        Assert.Equal(2, interceptor.SaveAttempts);
        Assert.All(context.ChangeTracker.Entries<Product>(), entry => Assert.Equal(EntityState.Unchanged, entry.State));

        await using var verify = database.CreateInventoryDbContext();
        var savedParent = await verify.Products.AsNoTracking().SingleAsync(product => product.Id == parentId);
        Assert.Equal("L14A Group Updated", savedParent.Name);
        Assert.Equal(15m, savedParent.PriceRetailUSD);
        Assert.Equal(10m, savedParent.CostPriceUSD);

        var variants = await verify.Products.AsNoTracking()
            .Where(product => variantIds.Contains(product.Id))
            .OrderBy(product => product.Id)
            .ToListAsync();
        Assert.Equal(2, variants.Count);
        Assert.All(variants, variant =>
        {
            Assert.Equal(parentId, variant.ParentProductId); // retry never orphaned the children
            Assert.Equal(15m, variant.PriceRetailUSD);
            Assert.Equal(15m, variant.PriceUSD);
            Assert.Equal(10m, variant.CostPriceUSD);
        });
    }

    [Fact]
    public async Task BulkUpdatePricesAsync_TransientFailureAfterSave_RetriesWithUpdatedCountAndPropagatedVariants()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyInventoryMigrations: true);
        var (parentId, variantIds) = await SeedPricedGroupAsync(database);

        var interceptor = new FailOnceAfterSaveInterceptor();
        await using var context = CreateRetryContext(database, interceptor);
        var service = new InventoryService(context, CreateAdminUser().Object);

        var result = await service.BulkUpdatePricesAsync(new BulkPriceUpdateRequestDto
        {
            ProductIds = new List<int> { parentId },
            Operations = new List<BulkPriceOperationDto>
            {
                new() { Field = BulkPriceField.RetailPrice, Mode = BulkPriceMode.SetFixed, Value = 12m }
            }
        });

        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal(1, interceptor.FailuresThrown);
        Assert.Equal(2, interceptor.SaveAttempts);
        Assert.All(context.ChangeTracker.Entries<Product>(), entry => Assert.Equal(EntityState.Unchanged, entry.State));

        await using var verify = database.CreateInventoryDbContext();
        var savedParent = await verify.Products.AsNoTracking().SingleAsync(product => product.Id == parentId);
        Assert.Equal(12m, savedParent.PriceRetailUSD);

        var variants = await verify.Products.AsNoTracking()
            .Where(product => variantIds.Contains(product.Id))
            .OrderBy(product => product.Id)
            .ToListAsync();
        Assert.Equal(2, variants.Count);
        Assert.All(variants, variant =>
        {
            Assert.Equal(parentId, variant.ParentProductId);
            Assert.Equal(12m, variant.PriceRetailUSD);
            Assert.Equal(12m, variant.PriceUSD);
        });
    }
}
