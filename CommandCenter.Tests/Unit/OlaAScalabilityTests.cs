using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Jobs;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class OlaAScalabilityTests
{
    [Fact]
    public async Task AuthorizationService_PurgeResolvedOlderThanAsync_DeletesOnlyOldResolved_AndKeepsAudits()
    {
        await using var db = TestDatabaseFactory.CreateSalesDbContext();
        var now = DateTime.UtcNow;
        var cutoff = now.AddDays(-60);

        db.AuthorizationRequests.AddRange(
            new AuthorizationRequest
            {
                Id = 1,
                RequestedByUserId = 1,
                RequestedByName = "Cashier",
                Status = AuthorizationStatus.Expired,
                CreatedAt = now.AddDays(-90),
                ExpiresAt = now.AddDays(-89),
                ResolvedAt = now.AddDays(-89)
            },
            new AuthorizationRequest
            {
                Id = 2,
                RequestedByUserId = 1,
                RequestedByName = "Cashier",
                Status = AuthorizationStatus.Rejected,
                CreatedAt = now.AddDays(-75),
                ExpiresAt = now.AddDays(-74),
                ResolvedAt = now.AddDays(-74)
            },
            new AuthorizationRequest
            {
                Id = 3,
                RequestedByUserId = 1,
                RequestedByName = "Cashier",
                Status = AuthorizationStatus.Approved,
                CreatedAt = now.AddDays(-10),
                ExpiresAt = now.AddDays(-9),
                ResolvedAt = now.AddDays(-9)
            },
            new AuthorizationRequest
            {
                Id = 4,
                RequestedByUserId = 1,
                RequestedByName = "Cashier",
                Status = AuthorizationStatus.Pending,
                CreatedAt = now.AddDays(-120),
                ExpiresAt = now.AddDays(-119)
            });

        db.AuthorizationAudits.Add(new AuthorizationAudit
        {
            Id = 10,
            RequestId = 1,
            RequestedByUserId = 1,
            RequestedByName = "Cashier",
            Status = AuthorizationStatus.Expired,
            RequestedAt = now.AddDays(-90),
            ResolvedAt = now.AddDays(-89)
        });
        await db.SaveChangesAsync();

        int purged = await AuthorizationService.PurgeResolvedOlderThanAsync(db, cutoff, batchSize: 1);

        Assert.Equal(2, purged);
        var remainingIds = await db.AuthorizationRequests.AsNoTracking().Select(r => r.Id).OrderBy(id => id).ToListAsync();
        Assert.Equal(new[] { 3, 4 }, remainingIds);
        Assert.Equal(1, await db.AuthorizationAudits.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task AuthorizationExpiryJob_PurgeBackupLogsOlderThanAsync_DeletesOnlyOldLogs()
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase("backup-purge-" + Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new InventoryDbContext(options);

        var now = DateTime.UtcNow;
        var cutoff = now.AddDays(-180);

        db.BackupExecutionLogs.AddRange(
            new BackupExecutionLog
            {
                Id = 1,
                OperationType = BackupOperationType.ScheduledBackup,
                Status = BackupExecutionStatus.Succeeded,
                StartedAtUtc = now.AddDays(-220),
                CompletedAtUtc = now.AddDays(-220)
            },
            new BackupExecutionLog
            {
                Id = 2,
                OperationType = BackupOperationType.ManualBackup,
                Status = BackupExecutionStatus.Failed,
                StartedAtUtc = now.AddDays(-190),
                CompletedAtUtc = now.AddDays(-190)
            },
            new BackupExecutionLog
            {
                Id = 3,
                OperationType = BackupOperationType.ScheduledBackup,
                Status = BackupExecutionStatus.Succeeded,
                StartedAtUtc = now.AddDays(-30),
                CompletedAtUtc = now.AddDays(-30)
            });
        await db.SaveChangesAsync();

        int purged = await AuthorizationExpiryJob.PurgeBackupLogsOlderThanAsync(db, cutoff, batchSize: 1);

        Assert.Equal(2, purged);
        var remaining = await db.BackupExecutionLogs.AsNoTracking().Select(l => l.Id).ToListAsync();
        Assert.Equal(new[] { 3 }, remaining);
    }

    [Fact]
    public async Task CustomerCreditService_GetCustomerCreditDetailAsync_PaginatesLotsAndMovements_PreservingTotalBalances()
    {
        await using var context = TestDatabaseFactory.CreateSalesDbContext();
        var now = DateTime.UtcNow;

        context.Users.Add(new User
        {
            Id = 1,
            Username = "admin",
            PasswordHash = "hash",
            Name = "Admin Test",
            Role = UserRole.Admin,
            IsActive = true
        });
        context.Customers.Add(new Customer
        {
            Id = 50,
            Name = "Paginado",
            CedulaOrRif = "V-50505050",
            IsActive = true
        });

        for (int i = 1; i <= 4; i++)
        {
            context.CustomerCreditLots.Add(new CustomerCreditLot
            {
                Id = 500 + i,
                ReceiptNumber = $"ANT-0050{i}",
                CustomerId = 50,
                Currency = "USD",
                OriginalAmount = 10m,
                RemainingAmount = 10m,
                Status = CustomerCreditLotStatus.Active,
                CreatedAtUtc = now.AddMinutes(i),
                CreatedByUserId = 1
            });
            context.CustomerCreditMovements.Add(new CustomerCreditMovement
            {
                Id = 600 + i,
                CustomerId = 50,
                LotId = 500 + i,
                Currency = "USD",
                MovementType = CustomerCreditMovementType.AdvanceDeposit,
                AmountSigned = 10m,
                BalanceBefore = (i - 1) * 10m,
                BalanceAfter = i * 10m,
                ExchangeRateApplied = 50m,
                UserId = 1,
                CreatedAtUtc = now.AddMinutes(i)
            });
        }
        await context.SaveChangesAsync();

        var inventory = new Mock<IInventoryService>();
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(SettingKeys.CustomerCredit.AdvanceExpirationDays)).ReturnsAsync("30");
        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(p => p.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "VES",
            SecondaryCurrencySymbol = "Bs.S",
            IsConfigured = true
        });

        var service = new CustomerCreditService(context, new CashDrawerService(context), inventory.Object, settings.Object, profile.Object);

        var detail = await service.GetCustomerCreditDetailAsync(50, lotsPage: 1, lotsPageSize: 2, movementsPage: 2, movementsPageSize: 2);

        Assert.Equal(40m, detail.BalanceUsd);
        Assert.Equal(4, detail.LotsTotalCount);
        Assert.Equal(1, detail.LotsPage);
        Assert.Equal(2, detail.LotsPageSize);
        Assert.Equal(new[] { 504, 503 }, detail.Lots.Select(l => l.Id).ToArray());

        Assert.Equal(4, detail.MovementsTotalCount);
        Assert.Equal(2, detail.MovementsPage);
        Assert.Equal(2, detail.MovementsPageSize);
        Assert.Equal(new[] { 602, 601 }, detail.Movements.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task CreditService_GetPaidReceivablesAsync_NumericInvoiceSearch_MatchesExactAndPrefixOnly()
    {
        await using var context = TestDatabaseFactory.CreateSalesDbContext();
        var now = DateTime.UtcNow;

        context.Customers.Add(new Customer { Id = 1, Name = "Cliente Uno", CedulaOrRif = "V-10000001", IsActive = true });
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo", Currency = "USD", IsCash = true, IsActive = true });
        context.Sales.AddRange(
            new Sale { Id = 1, InvoiceNumber = 12, Date = now, Status = SaleStatus.Completed, TotalUSD = 10m, TotalBsS = 500m, AppliedRate = 50m },
            new Sale { Id = 2, InvoiceNumber = 125, Date = now, Status = SaleStatus.Completed, TotalUSD = 10m, TotalBsS = 500m, AppliedRate = 50m },
            new Sale { Id = 3, InvoiceNumber = 212, Date = now, Status = SaleStatus.Completed, TotalUSD = 10m, TotalBsS = 500m, AppliedRate = 50m });
        context.Receivables.AddRange(
            new Receivable { Id = 1, SaleId = 1, CustomerId = 1, OriginalUSD = 10m, BalanceUSD = 0m, OriginalBsS = 500m, HistoricalRate = 50m, IssuedAtUtc = now, DueDateUtc = now, Status = ReceivableStatus.Pagada },
            new Receivable { Id = 2, SaleId = 2, CustomerId = 1, OriginalUSD = 10m, BalanceUSD = 0m, OriginalBsS = 500m, HistoricalRate = 50m, IssuedAtUtc = now, DueDateUtc = now, Status = ReceivableStatus.Pagada },
            new Receivable { Id = 3, SaleId = 3, CustomerId = 1, OriginalUSD = 10m, BalanceUSD = 0m, OriginalBsS = 500m, HistoricalRate = 50m, IssuedAtUtc = now, DueDateUtc = now, Status = ReceivableStatus.Pagada });
        context.ReceivablePayments.AddRange(
            new ReceivablePayment { Id = 1, CustomerId = 1, PaymentMethodId = 1, AmountUSD = 10m, AmountBsS = 500m, PaymentRate = 50m, ReceivedAtUtc = now },
            new ReceivablePayment { Id = 2, CustomerId = 1, PaymentMethodId = 1, AmountUSD = 10m, AmountBsS = 500m, PaymentRate = 50m, ReceivedAtUtc = now },
            new ReceivablePayment { Id = 3, CustomerId = 1, PaymentMethodId = 1, AmountUSD = 10m, AmountBsS = 500m, PaymentRate = 50m, ReceivedAtUtc = now });
        context.CreditPaymentAllocations.AddRange(
            new CreditPaymentAllocation { Id = 1, ReceivablePaymentId = 1, ReceivableId = 1, AmountUSD = 10m, AmountBsS = 500m },
            new CreditPaymentAllocation { Id = 2, ReceivablePaymentId = 2, ReceivableId = 2, AmountUSD = 10m, AmountBsS = 500m },
            new CreditPaymentAllocation { Id = 3, ReceivablePaymentId = 3, ReceivableId = 3, AmountUSD = 10m, AmountBsS = 500m });
        await context.SaveChangesAsync();

        var service = new CreditService(context);

        var result = await service.GetPaidReceivablesAsync(new PaidReceivablesFilterDto { Search = "12" });

        Assert.Equal(2, result.TotalCount);
        Assert.Equal(
            new int?[] { 12, 125 },
            result.Items.Select(i => i.InvoiceNumber).OrderBy(n => n).ToArray());
    }

    [Fact]
    public void DailyClosureService_BuildReceiptDirectories_ReturnsSingleCanonicalDirectory_AndPrunesExpiredFiles()
    {
        var dirs = DailyClosureService.BuildReceiptDirectories();
        var canonical = Assert.Single(dirs);
        Assert.EndsWith(Path.Combine("CommandCenterPOS", "Closures"), canonical);

        var tempDir = Path.Combine(Path.GetTempPath(), "cc-pos-prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var oldPdf = Path.Combine(tempDir, "Cierre_old_1.pdf");
            var recentTxt = Path.Combine(tempDir, "Cierre_recent_2.txt");
            var unrelated = Path.Combine(tempDir, "keep_me.pdf");

            File.WriteAllText(oldPdf, "old");
            File.WriteAllText(recentTxt, "recent");
            File.WriteAllText(unrelated, "unrelated");
            File.SetLastWriteTimeUtc(oldPdf, DateTime.UtcNow.AddDays(-400));
            File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-400));

            DailyClosureService.PruneExpiredReceiptsBestEffort(tempDir, retentionDays: 365);

            Assert.False(File.Exists(oldPdf));
            Assert.True(File.Exists(recentTxt));
            Assert.True(File.Exists(unrelated));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
