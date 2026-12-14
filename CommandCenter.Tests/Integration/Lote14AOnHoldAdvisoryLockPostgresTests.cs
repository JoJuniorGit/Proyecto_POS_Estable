using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Events;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 14A (S4): item/quantity/price-list edits of an OnHold sale must acquire
/// pg_advisory_xact_lock(2, saleId) before reading the sale, matching the payment flows.
/// Pending sales keep the historical lock-free path. The lock is verified by capturing the SQL
/// sent through Npgsql (the same convention used by the Postgres lane).
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote14AOnHoldAdvisoryLockPostgresTests
{
    private const int SaleId = 714001;
    private const int ActorId = 7141;
    private const decimal Rate = 50m;

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<(string CommandText, object?[] Parameters)> Commands { get; } = new();

        private void Capture(DbCommand command)
        {
            Commands.Add((
                command.CommandText,
                command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).ToArray()));
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Capture(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            return new ValueTask<InterceptionResult<int>>(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result)
        {
            Capture(command);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            return new ValueTask<InterceptionResult<object>>(result);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Capture(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Capture(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }

    private static SalesService CreateService(SalesDbContext context, decimal officialRate = Rate)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(service => service.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(officialRate);
        inventory.Setup(service => service.GetSaleProductsByIdsAsync(
                It.IsAny<IEnumerable<int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto>
            {
                new()
                {
                    Id = 714,
                    Name = "S4 Lock Probe",
                    PriceRetailUSD = 100m,
                    PriceWholesaleUSD = 90m,
                    PriceUSD = 100m,
                    CostPriceUSD = 60m,
                    IsActive = true
                }
            });
        inventory.Setup(service => service.GetSaleProductByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleProductInfoDto
            {
                Id = 714,
                Name = "S4 Lock Probe",
                PriceRetailUSD = 100m,
                PriceWholesaleUSD = 90m,
                PriceUSD = 100m,
                CostPriceUSD = 60m,
                IsActive = true
            });

        return new SalesService(
            context,
            inventory.Object,
            new Mock<IDomainEventDispatcher>().Object,
            new Mock<ICashDrawerService>().Object,
            new Mock<ISystemSettingsService>().Object);
    }

    private static (int SaleId, int ItemId) SeedSale(SalesDbContext context, SaleStatus status)
    {
        var sale = new Sale
        {
            Id = SaleId,
            Status = status,
            TotalUSD = 100m,
            Subtotal = 100m,
            TotalBsS = 5000m,
            SubtotalBsS = 5000m,
            AppliedRate = Rate,
            CustomerId = 1,
            CustomerName = "Consumidor Final",
            ClaimedByUserId = status == SaleStatus.OnHold ? ActorId : null,
            ClaimedByUserName = status == SaleStatus.OnHold ? "S4 Actor" : null,
            ClaimAction = status == SaleStatus.OnHold ? SaleClaimAction.Editing : SaleClaimAction.None,
            ClaimedAtUtc = status == SaleStatus.OnHold ? DateTime.UtcNow : null
        };
        sale.Items.Add(new SaleItem
        {
            ProductId = 714,
            ProductName = "S4 Lock Probe",
            Quantity = 1m,
            UnitPrice = 100m,
            UnitPriceBsS = 5000m,
            Subtotal = 100m,
            SubtotalBsS = 5000m
        });
        context.Sales.Add(sale);
        context.SaveChanges();
        return (sale.Id, sale.Items.Single().Id);
    }

    private static async Task<(SalesDbContext Context, SqlCaptureInterceptor Capture)> CreateCaptureContextAsync(
        IsolatedPostgresDatabase database)
    {
        var capture = new SqlCaptureInterceptor();
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseNpgsql(database.ConnectionString)
            .AddInterceptors(capture)
            .Options;
        return (new SalesDbContext(options), capture);
    }

    private static bool HasOnHoldLock(SqlCaptureInterceptor capture)
        => capture.Commands.Any(command =>
            command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase)
            && command.Parameters.Length >= 2
            && Convert.ToInt32(command.Parameters[0]) == 2
            && Convert.ToInt32(command.Parameters[1]) == SaleId);

    [Fact]
    public async Task RemoveItemAsync_OnHold_AcquiresOnHoldAdvisoryLock()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);
        int itemId;
        await using (var seed = database.CreateSalesDbContext())
        {
            (_, itemId) = SeedSale(seed, SaleStatus.OnHold);
        }

        var (context, capture) = await CreateCaptureContextAsync(database);
        await using (context)
        {
            var sale = await CreateService(context).RemoveItemAsync(SaleId, itemId, Rate, actingUserId: ActorId);
            Assert.Empty(sale.Items);
        }

        Assert.True(HasOnHoldLock(capture), "RemoveItemAsync on an OnHold sale must acquire pg_advisory_xact_lock(2, saleId).");
    }

    [Fact]
    public async Task RemoveItemAsync_Pending_DoesNotAcquireOnHoldAdvisoryLock()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);
        int itemId;
        await using (var seed = database.CreateSalesDbContext())
        {
            (_, itemId) = SeedSale(seed, SaleStatus.Pending);
        }

        var (context, capture) = await CreateCaptureContextAsync(database);
        await using (context)
        {
            await CreateService(context).RemoveItemAsync(SaleId, itemId, Rate, actingUserId: ActorId);
        }

        Assert.False(HasOnHoldLock(capture), "Pending sales must keep the historical lock-free edit path.");
    }

    [Fact]
    public async Task UpdateItemQuantityAsync_OnHold_AcquiresOnHoldAdvisoryLock()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);
        int itemId;
        await using (var seed = database.CreateSalesDbContext())
        {
            (_, itemId) = SeedSale(seed, SaleStatus.OnHold);
        }

        var (context, capture) = await CreateCaptureContextAsync(database);
        await using (context)
        {
            var sale = await CreateService(context).UpdateItemQuantityAsync(SaleId, itemId, 2m, Rate, actingUserId: ActorId);
            Assert.Equal(2m, sale.Items.Single().Quantity);
        }

        Assert.True(HasOnHoldLock(capture), "UpdateItemQuantityAsync on an OnHold sale must acquire pg_advisory_xact_lock(2, saleId).");
    }

    [Fact]
    public async Task UpdatePriceListAsync_OnHold_AcquiresOnHoldAdvisoryLock()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);
        await using (var seed = database.CreateSalesDbContext())
        {
            SeedSale(seed, SaleStatus.OnHold);
        }

        var (context, capture) = await CreateCaptureContextAsync(database);
        await using (context)
        {
            var sale = await CreateService(context).UpdatePriceListAsync(SaleId, "Wholesale", actingUserId: ActorId);
            Assert.Equal("Wholesale", sale.PriceListType);
        }

        Assert.True(HasOnHoldLock(capture), "UpdatePriceListAsync on an OnHold sale must acquire pg_advisory_xact_lock(2, saleId).");
    }

    [Fact]
    public async Task UpdateExchangeRateAsync_OnHold_AcquiresOnHoldAdvisoryLock()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);
        await using (var seed = database.CreateSalesDbContext())
        {
            SeedSale(seed, SaleStatus.OnHold);
        }

        var (context, capture) = await CreateCaptureContextAsync(database);
        await using (context)
        {
            var sale = await CreateService(context, 60m).UpdateExchangeRateAsync(SaleId, 60m, actingUserId: ActorId);
            Assert.Equal(60m, sale.AppliedRate);
        }

        Assert.True(HasOnHoldLock(capture), "UpdateExchangeRateAsync on an OnHold sale must acquire pg_advisory_xact_lock(2, saleId).");
    }

    [Fact]
    public async Task AddItemAsync_OnHold_AcquiresOnHoldAdvisoryLock()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);
        await using (var seed = database.CreateSalesDbContext())
        {
            SeedSale(seed, SaleStatus.OnHold);
        }

        var (context, capture) = await CreateCaptureContextAsync(database);
        await using (context)
        {
            var sale = await CreateService(context).AddItemAsync(SaleId, 714, 1m, Rate, actingUserId: ActorId);
            Assert.Equal(2m, sale.Items.Single().Quantity);
        }

        Assert.True(HasOnHoldLock(capture), "AddItemAsync on an OnHold sale must acquire pg_advisory_xact_lock(2, saleId).");
    }

    [Fact]
    public async Task AddItemAsync_OnHold_TransactionalPath_AcquiresOnHoldAdvisoryLock()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);
        await using (var seed = database.CreateSalesDbContext())
        {
            SeedSale(seed, SaleStatus.OnHold);
        }

        var (context, capture) = await CreateCaptureContextAsync(database);
        await using (context)
        {
            var sale = await CreateService(context).AddItemAsync(
                SaleId,
                714,
                1m,
                Rate,
                customUnitPriceUsd: 95m,
                actingUserId: ActorId,
                consumeAuthorization: _ => Task.FromResult(new ConsumeAuthorizationResult(ConsumeAuthorizationOutcome.Consumed)));
            Assert.Equal(2, sale.Items.Count);
        }

        Assert.True(HasOnHoldLock(capture), "AddItemAsync transactional path on an OnHold sale must acquire pg_advisory_xact_lock(2, saleId).");
    }
}
