using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Jobs;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Core.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>Lote 12 (S9/S10): TTL configurado y purga por lotes con DateTime.UtcNow.</summary>
public class Lote12IdempotencyTtlTests
{
    [Fact]
    public async Task AddIdempotentRequestRecord_UsesTheProvidedTtl()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var before = DateTime.UtcNow;

        context.AddIdempotentRequestRecord("key-ttl", new byte[] { 1 }, "/api/test", "{}", null, TimeSpan.FromHours(2));
        await context.SaveChangesAsync();

        var record = await context.IdempotentRequests.AsNoTracking().SingleAsync();
        Assert.InRange(record.ExpiresAtUtc, before.AddHours(2).AddSeconds(-5), before.AddHours(2).AddSeconds(30));
    }

    [Fact]
    public void SalesService_ReceivesConfiguredIdempotencyTtl()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new SalesService(
            context,
            new Mock<IInventoryService>().Object,
            Mock.Of<IDomainEventDispatcher>(),
            new Mock<ICashDrawerService>().Object,
            new Mock<ISystemSettingsService>().Object,
            idempotencyTtl: new IdempotencyTtl(TimeSpan.FromHours(3)));

        var field = typeof(SalesService).GetField("_idempotencyTtl", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        Assert.Equal(TimeSpan.FromHours(3), (TimeSpan)field!.GetValue(service)!);
    }

    [Fact]
    public async Task IdempotencyCleanupJob_DeletesExpiredAndLegacyRowsUsingConfiguredTtl()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseSqlite(connection)
            .Options;

        using (var bootstrap = new SalesDbContext(options))
        {
            await bootstrap.Database.EnsureCreatedAsync();
            var now = DateTime.UtcNow;
            bootstrap.IdempotentRequests.AddRange(
                new IdempotentRequest
                {
                    Key = "expired-1",
                    RequestPath = "/api/a",
                    PayloadHash = new byte[] { 1 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddMinutes(-30),
                    ExpiresAtUtc = now.AddMinutes(-5)
                },
                new IdempotentRequest
                {
                    Key = "expired-2",
                    RequestPath = "/api/b",
                    PayloadHash = new byte[] { 2 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddMinutes(-40),
                    ExpiresAtUtc = now.AddMinutes(-1)
                },
                // Legacy: ExpiresAtUtc still in the future, but older than the configured TTL.
                new IdempotentRequest
                {
                    Key = "legacy-old",
                    RequestPath = "/api/c",
                    PayloadHash = new byte[] { 3 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddHours(-3),
                    ExpiresAtUtc = now.AddHours(10)
                },
                new IdempotentRequest
                {
                    Key = "valid",
                    RequestPath = "/api/d",
                    PayloadHash = new byte[] { 4 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddMinutes(-5),
                    ExpiresAtUtc = now.AddHours(5)
                });
            await bootstrap.SaveChangesAsync();
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Idempotency:TtlHours"] = "1" })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new SalesDbContext(options));
        var provider = services.BuildServiceProvider();

        var job = new IdempotencyCleanupJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<IdempotencyCleanupJob>>(),
            configuration);

        int purged = await job.RunCleanupCycleAsync();

        Assert.Equal(3, purged);

        using var verify = new SalesDbContext(options);
        var remaining = await verify.IdempotentRequests.AsNoTracking().Select(r => r.Key).ToListAsync();
        Assert.Equal(new[] { "valid" }, remaining);
    }

    [Fact]
    public async Task CashDrawerService_ConfiguredTtl_FlowsToPersistedIdempotencyRecord()
    {
        var ttl = await PersistCashDrawerIdempotencyAndGetTtlAsync(new IdempotencyTtl(TimeSpan.FromHours(4)));

        Assert.Equal(TimeSpan.FromHours(4), ttl);
    }

    [Fact]
    public async Task CashDrawerService_NullTtl_FallsBackTo24Hours()
    {
        var ttl = await PersistCashDrawerIdempotencyAndGetTtlAsync(null);

        Assert.Equal(TimeSpan.FromHours(24), ttl);
    }

    [Fact]
    public async Task DailyClosureService_ConfiguredTtl_FlowsToPersistedIdempotencyRecord()
    {
        var ttl = await PersistDailyClosureIdempotencyAndGetTtlAsync(new IdempotencyTtl(TimeSpan.FromHours(72)));

        Assert.InRange(ttl, TimeSpan.FromHours(72), TimeSpan.FromHours(72).Add(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task DailyClosureService_NullTtl_FallsBackTo24Hours()
    {
        var ttl = await PersistDailyClosureIdempotencyAndGetTtlAsync(null);

        Assert.InRange(ttl, TimeSpan.FromHours(24), TimeSpan.FromHours(24).Add(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task CashAdvanceCoordinator_ConfiguredTtl_FlowsToPersistedIdempotencyRecord()
    {
        var ttl = await PersistCashAdvanceIdempotencyAndGetTtlAsync(new IdempotencyTtl(TimeSpan.FromHours(4)));

        Assert.Equal(TimeSpan.FromHours(4), ttl);
    }

    [Fact]
    public async Task CashAdvanceCoordinator_NullTtl_FallsBackTo24Hours()
    {
        var ttl = await PersistCashAdvanceIdempotencyAndGetTtlAsync(null);

        Assert.Equal(TimeSpan.FromHours(24), ttl);
    }

    [Fact]
    public async Task ProductsController_BulkImport_ConfiguredTtl_FlowsToBulkImportIdempotency()
    {
        var captured = await CaptureBulkImportIdempotencyAsync(new IdempotencyTtl(TimeSpan.FromHours(6)));

        Assert.NotNull(captured);
        Assert.Equal(TimeSpan.FromHours(6), captured!.Ttl);
    }

    [Fact]
    public async Task ProductsController_BulkImport_NullTtl_FallsBackTo24Hours()
    {
        var captured = await CaptureBulkImportIdempotencyAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(TimeSpan.FromHours(24), captured!.Ttl);
    }

    private static async Task<TimeSpan> PersistCashDrawerIdempotencyAndGetTtlAsync(IdempotencyTtl? idempotencyTtl)
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new CashDrawerService(context, idempotencyTtl: idempotencyTtl);
        var idempotency = new CashDrawerSessionIdempotency(
            "ttl-cash-drawer",
            "/api/cashdrawer/open-session",
            new byte[] { 1, 2, 3 },
            UserId: 1,
            dto => JsonSerializer.Serialize(dto));

        await service.OpenSessionAsync(500m, 50m, CancellationToken.None, idempotency: idempotency);

        var record = await context.IdempotentRequests.AsNoTracking().SingleAsync();
        return record.ExpiresAtUtc - record.CreatedAtUtc;
    }

    private static async Task<TimeSpan> PersistDailyClosureIdempotencyAndGetTtlAsync(IdempotencyTtl? idempotencyTtl)
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(50m);
        var cashDrawer = new Mock<ICashDrawerService>();
        var service = new DailyClosureService(
            context,
            rateProvider.Object,
            cashDrawer.Object,
            idempotencyTtl: idempotencyTtl);

        var command = new CreateClosureCommand(
            DateTime.UtcNow,
            "Cajero1",
            null,
            new List<DeclaredPaymentAmount> { new(1, 10m) });

        await service.CreateClosureFromCommandAtomicAsync(
            command,
            "ttl-daily-closure",
            new byte[] { 1, 2, 3, 4 },
            "/api/dailyclosure",
            _ => "masked-response",
            CancellationToken.None);

        var record = await context.IdempotentRequests
            .AsNoTracking()
            .SingleAsync(r => r.Key == "ttl-daily-closure");
        return record.ExpiresAtUtc - record.CreatedAtUtc;
    }

    private static async Task<TimeSpan> PersistCashAdvanceIdempotencyAndGetTtlAsync(IdempotencyTtl? idempotencyTtl)
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(s => s.GetCashAdvanceProductAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleProductInfoDto
            {
                Id = 1,
                Name = "Adelanto de Efectivo",
                IsCashAdvance = true,
                PriceRetailUSD = 0m,
                PriceUSD = 0m
            });
        inventory.Setup(s => s.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(50m);

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string?)null);
        settings.Setup(s => s.GetSettingAsync(Core.Constants.SettingKeys.CashAdvanceTransferCommissionPct))
            .ReturnsAsync("7.0");
        settings.Setup(s => s.GetSettingAsync(Core.Constants.SettingKeys.CashAdvanceCashCommissionPct))
            .ReturnsAsync("10.0");

        var drawer = new CashDrawerService(context);
        var salesService = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            settings.Object);
        var coordinator = new CashAdvanceCoordinator(
            context,
            salesService,
            drawer,
            settings.Object,
            idempotencyTtl: idempotencyTtl);
        var session = await drawer.OpenSessionAsync(2000m, 50m, CancellationToken.None);

        await coordinator.ProcessAsync(
            sessionId: session.Id,
            requestedAmountLocal: 1000m,
            paymentMethodId: 2,
            paymentMethodName: "Transferencia Bancaria",
            isTransfer: true,
            exchangeRate: 50m,
            cancellationToken: CancellationToken.None,
            idempotency: new CashAdvanceIdempotency(
                "ttl-cash-advance",
                "/api/cashdrawer/cash-advance",
                SHA256.HashData("ttl-cash-advance"u8),
                UserId: 1,
                dto => JsonSerializer.Serialize(dto)));

        var record = await context.IdempotentRequests
            .AsNoTracking()
            .SingleAsync(r => r.Key == "ttl-cash-advance");
        return record.ExpiresAtUtc - record.CreatedAtUtc;
    }

    private static async Task<BulkImportIdempotency?> CaptureBulkImportIdempotencyAsync(IdempotencyTtl? idempotencyTtl)
    {
        var expectedHash = SHA256.HashData("bulk-import-payload"u8);
        BulkImportIdempotency? capturedIdempotency = null;

        var inventoryMock = new Mock<IInventoryService>();
        inventoryMock
            .Setup(s => s.BulkImportProductsAsync(
                It.IsAny<IEnumerable<ProductImportDto>>(),
                true,
                It.IsAny<CancellationToken>(),
                It.IsAny<BulkImportIdempotency?>()))
            .Callback<IEnumerable<ProductImportDto>, bool, CancellationToken, BulkImportIdempotency?>(
                (_, _, _, idem) => capturedIdempotency = idem)
            .ReturnsAsync((2, 1));

        var idempotencyMock = new Mock<IIdempotencyService>();
        idempotencyMock
            .Setup(s => s.ValidateKeyFormat(It.IsAny<string?>(), out It.Ref<string?>.IsAny))
            .Returns((string? key, out string? error) =>
            {
                error = null;
                return !string.IsNullOrWhiteSpace(key);
            });
        idempotencyMock
            .Setup(s => s.ComputePayloadHash("POST", "/api/products/bulk-import", It.IsAny<byte[]>()))
            .Returns(expectedHash);
        idempotencyMock
            .Setup(s => s.CheckAsync(
                "TTL-BULK-KEY",
                "/api/products/bulk-import",
                expectedHash,
                7,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(IdempotencyCheckResult.New());
        idempotencyMock
            .Setup(s => s.RegisterSuccessAsync(
                "TTL-BULK-KEY",
                "/api/products/bulk-import",
                expectedHash,
                StatusCodes.Status200OK,
                It.IsAny<string>(),
                7,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.CanMutateCatalog).Returns(true);
        currentUser.SetupGet(u => u.UserId).Returns("7");

        var controller = new ProductsController(
            inventoryMock.Object,
            Mock.Of<IProductManagementService>(),
            currentUser.Object,
            idempotencyMock.Object,
            idempotencyTtl)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Method = "POST";
        controller.Request.Headers["Idempotency-Key"] = "TTL-BULK-KEY";

        var result = await controller.BulkImportAsync(
            new BulkImportRequestDto
            {
                OverwriteMerge = true,
                Products = new List<ProductImportDto>
                {
                    new()
                    {
                        SKU = "TTL-SKU-1",
                        Name = "Producto TTL",
                        CostPriceUSD = 5m,
                        ProfitMarginRetail = 40m,
                        StockQuantity = 3m,
                        UnitOfMeasure = "Und"
                    }
                }
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        return capturedIdempotency;
    }
}
