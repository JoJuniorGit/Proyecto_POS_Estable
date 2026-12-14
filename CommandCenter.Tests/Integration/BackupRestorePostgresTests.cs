using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Backend.API.Services.Backup;
using Core.Entities;
using Core.Services;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CommandCenter.Tests.Integration;

[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class BackupRestorePostgresTests
{
    [Fact]
    public async Task FullBackupAndRestoreVerifyCycle_SucceedsAndDropsTempDb_AndDetects1ByteCorruption()
    {
        await using var pgDb = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: true,
            seedStandardSalesData: true,
            applyInventoryMigrations: true);

        var tempBackupDir = Path.Combine(Path.GetTempPath(), $"cc_pg_backup_it_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBackupDir);

        try
        {
            // Seed a product so critical table Products has > 0 rows.
            await using (var invSeed = pgDb.CreateInventoryDbContext())
            {
                invSeed.Products.Add(new Product
                {
                    SKU = "IT-BK-001",
                    Name = "Producto Integracion Respaldo",
                    PriceUSD = 5m,
                    PriceRetailUSD = 5m,
                    CostPriceUSD = 3m,
                    StockQuantity = 10m,
                    IsActive = true
                });
                await invSeed.SaveChangesAsync();
            }

            await using var invDb = pgDb.CreateInventoryDbContext();
            var settingsService = new SystemSettingsService(invDb);
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = pgDb.ConnectionString,
                    ["Backup:Enabled"] = "true",
                    ["Backup:Directory"] = tempBackupDir,
                    ["Backup:RetentionDays"] = "90",
                    ["Backup:ProcessTimeoutMinutes"] = "5"
                })
                .Build();

            var runner = new BackupProcessRunner();
            var locator = new PostgresToolLocator(runner);
            var journal = new BackupHistoryJournal();
            var tzProvider = new TimeZoneProvider(settingsService);

            var service = new DatabaseBackupService(
                invDb,
                settingsService,
                config,
                tzProvider,
                locator,
                runner,
                journal,
                NullLogger<DatabaseBackupService>.Instance);

            // 1. Real pg_dump -Fc
            var backupResult = await service.RunBackupAsync(BackupOperationType.ManualBackup, triggerUserId: 1);
            Assert.Equal("Succeeded", backupResult.Status);
            Assert.NotNull(backupResult.FileName);
            Assert.True(backupResult.FileSizeBytes > 0);
            Assert.False(string.IsNullOrWhiteSpace(backupResult.Sha256Hash));

            var dumpPath = Path.Combine(tempBackupDir, backupResult.FileName!);
            Assert.True(File.Exists(dumpPath));

            var diskEntries = await journal.ReadRecentAsync(tempBackupDir);
            Assert.Contains(diskEntries, e => e.FileName == backupResult.FileName && e.Status == "Succeeded");

            // 2. Real pg_restore verification in commandcenter_restore_test
            var verifyResult = await service.RunRestoreVerificationAsync(BackupOperationType.ManualRestoreVerify, triggerUserId: 1);
            Assert.Equal("Succeeded", verifyResult.Status);
            Assert.False(string.IsNullOrWhiteSpace(verifyResult.VerifiedMigrationId));
            Assert.False(string.IsNullOrWhiteSpace(verifyResult.VerifiedTableCountsJson));

            var counts = JsonSerializer.Deserialize<Dictionary<string, long>>(verifyResult.VerifiedTableCountsJson!);
            Assert.NotNull(counts);
            Assert.True(counts!["Products"] >= 1);

            // Verify commandcenter_restore_test was dropped in finally
            var maintBuilder = new NpgsqlConnectionStringBuilder(pgDb.ConnectionString) { Database = "postgres", Pooling = false };
            await using (var conn = new NpgsqlConnection(maintBuilder.ConnectionString))
            {
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(
                    "SELECT COUNT(*) FROM pg_database WHERE datname = @name;",
                    conn);
                cmd.Parameters.AddWithValue("name", DatabaseBackupService.RestoreTestDatabaseName);
                var existsCount = Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
                Assert.Equal(0L, existsCount);
            }

            // 3. Deliberate 1-byte corruption -> must fail Layer 1 (SHA-256 mismatch)
            var bytes = await File.ReadAllBytesAsync(dumpPath);
            bytes[bytes.Length / 2] ^= 0xFF;
            await File.WriteAllBytesAsync(dumpPath, bytes);

            var corruptedVerify = await service.RunRestoreVerificationAsync(BackupOperationType.ManualRestoreVerify, triggerUserId: 1);
            Assert.Equal("Failed", corruptedVerify.Status);
            Assert.Contains("SHA-256", corruptedVerify.ErrorSummary ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempBackupDir))
            {
                Directory.Delete(tempBackupDir, recursive: true);
            }
        }
    }
}
