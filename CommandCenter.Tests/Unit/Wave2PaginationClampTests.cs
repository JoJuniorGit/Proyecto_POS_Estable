using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Services.Backup;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Interfaces;
using Inventory.Module.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Ola 2 S2 (#10): page=int.MaxValue must clamp safely (no overflow in (page-1)*pageSize)
/// and return an empty page instead of throwing / 500-equivalent.
/// </summary>
public class Wave2PaginationClampTests
{
    [Fact]
    public async Task GetMovementsAsync_PageIntMax_ReturnsEmptyPageSafely()
    {
        using var db = TestDatabaseFactory.CreateInventoryDbContext("Wave2Kardex_" + Guid.NewGuid());
        db.Products.Add(new Core.Entities.Product { Id = 1, SKU = "W2-K1", Name = "Wave2 Kardex", CostPriceUSD = 1m, PriceUSD = 2m, IsActive = true });
        db.StockMovements.Add(new Core.Entities.StockMovement
        {
            Id = 1,
            ProductId = 1,
            MovementDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            QuantityChange = 1m,
            NewStockLevel = 1m,
            Reason = "Carga inicial"
        });
        await db.SaveChangesAsync();
        var settings = new Mock<ISystemSettingsService>();
        var service = new StockKardexService(db, settings.Object);

        var result = await service.GetMovementsAsync(new StockKardexFilterDto(), int.MaxValue, 25);

        Assert.Empty(result.Items);
        Assert.Equal(1, result.TotalCount);
    }

    [Fact]
    public async Task GetCandidateVariantsPagedAsync_PageIntMax_ReturnsEmptyPageSafely()
    {
        using var db = TestDatabaseFactory.CreateInventoryDbContext("Wave2Variants_" + Guid.NewGuid());
        db.Products.Add(new Core.Entities.Product { Id = 2, SKU = "W2-V1", Name = "Wave2 Variant", CostPriceUSD = 1m, PriceUSD = 2m, IsActive = true });
        await db.SaveChangesAsync();
        var service = new InventoryService(db);

        var result = await service.GetCandidateVariantsPagedAsync(1, null, int.MaxValue, 10);

        Assert.Empty(result.Items);
        Assert.Equal(1, result.TotalCount);
    }

    [Fact]
    public async Task GetProductsPagedAsync_PageIntMax_ReturnsEmptyPageSafely()
    {
        using var db = TestDatabaseFactory.CreateInventoryDbContext("Wave2Catalog_" + Guid.NewGuid());
        db.Products.Add(new Core.Entities.Product { Id = 1, SKU = "W2-C1", Name = "Wave2 Catalog", CostPriceUSD = 1m, PriceUSD = 2m, IsActive = true });
        await db.SaveChangesAsync();
        var service = new InventoryService(db);

        var result = await service.GetProductsPagedAsync(null, int.MaxValue, 10);

        Assert.Empty(result.Items);
        Assert.Equal(1, result.TotalCount);
    }

    [Fact]
    public async Task GetOverviewAsync_PageIntMax_ClampsPageAndReturnsEmptyHistory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cc_wave2_backup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var db = TestDatabaseFactory.CreateInventoryDbContext("Wave2Backup_" + Guid.NewGuid());
            db.BackupExecutionLogs.Add(new Core.Entities.BackupExecutionLog
            {
                OperationType = Core.Entities.BackupOperationType.ManualBackup,
                Status = Core.Entities.BackupExecutionStatus.Succeeded,
                StartedAtUtc = DateTime.UtcNow,
                CompletedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Backup:Directory"] = tempDir
                })
                .Build();
            var settingsMock = new Mock<ISystemSettingsService>();
            settingsMock.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, string?>());
            var tzMock = new Mock<ITimeZoneProvider>();
            tzMock.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TimeZoneInfo.Utc);

            var service = new DatabaseBackupService(
                db,
                settingsMock.Object,
                config,
                tzMock.Object,
                new Mock<IPostgresToolLocator>().Object,
                new Mock<IBackupProcessRunner>().Object,
                new BackupHistoryJournal(),
                NullLogger<DatabaseBackupService>.Instance);

            var overview = await service.GetOverviewAsync(page: int.MaxValue, pageSize: 20, includeDiskFallback: false);

            Assert.Equal(100_000, overview.Page);
            Assert.Empty(overview.History);
            Assert.Equal(1, overview.TotalHistoryCount);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
