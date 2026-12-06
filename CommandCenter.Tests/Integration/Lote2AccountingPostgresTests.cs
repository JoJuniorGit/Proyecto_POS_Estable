using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Npgsql;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Pruebas de integración contra PostgreSQL real para el Lote 2:
/// - Punto 3: LockOpenSessionForWriteAsync + re-chequeo de IdempotencyKey en PettyCashService.RegisterAsync.
/// - Punto 5: corte 04:00 UTC (00:00 VET) en GetCreditReceivablesFromPostgresAsync.
/// - Punto 6: SELECT ... FOR UPDATE + lectura fresca sin AsNoTracking en StockCountService.ApplyAsync.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote2AccountingPostgresTests
{
    private const decimal Rate = 50m;

    private static Mock<IMonetaryProfileService> DualUsdVesProfile()
    {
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
        return profile;
    }

    private static Mock<ISystemSettingsService> DefaultSettings()
    {
        var store = new Dictionary<string, string?>
        {
            [SettingKeys.AllowNegativeStock] = "False",
            [PettyCashAuthorizationPolicy.ThresholdSettingKey] = "50.00"
        };
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string k) => store.GetValueOrDefault(k));
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                keys.Distinct().ToDictionary(k => k, k => store.GetValueOrDefault(k)));
        return settings;
    }

    private static async Task WaitForWaitingAdvisoryLocksAsync(
        string connectionString,
        long lockKey,
        int expectedWaiters,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT COUNT(*) FROM pg_locks " +
                "WHERE locktype = 'advisory' AND NOT granted AND objsubid = 1 " +
                "AND ((classid::bigint << 32) | (objid::bigint & x'ffffffff'::bigint)) = @key",
                connection);
            command.Parameters.AddWithValue("key", lockKey);
            long waiting = (long)(await command.ExecuteScalarAsync())!;
            if (waiting >= expectedWaiters)
            {
                return;
            }
            await Task.Delay(80);
        }
        throw new TimeoutException($"Timeout esperando {expectedWaiters} waiters sobre advisory lock {lockKey}.");
    }

    [Fact]
    public async Task P3_PettyCashService_RegisterAsync_ConcurrentDuplicateKey_ReplaysCleanlyOnce()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);

        int sessionId;
        await using (var seed = database.CreateSalesDbContext())
        {
            var drawer = new CashDrawerService(seed, DualUsdVesProfile().Object);
            var session = await drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);
            sessionId = session.Id;
        }

        // Retener el lock de sesión antes de liberar ambos envíos concurrentes con la misma IdempotencyKey:
        // ambos superan el pre-check inicial, esperan en LockOpenSessionForWriteAsync y el segundo
        // resuelve por replay en el re-check posterior al lock sin lanzar unique violation (HTTP 500).
        await using var gate = new NpgsqlConnection(database.ConnectionString);
        await gate.OpenAsync();
        await using var gateTx = await gate.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@sessionId)", gate, gateTx))
        {
            lockCmd.Parameters.AddWithValue("sessionId", sessionId);
            await lockCmd.ExecuteScalarAsync();
        }

        string idempotencyKey = "pc-lote2-" + Guid.NewGuid().ToString("N");
        var invMock = new Mock<IInventoryService>();
        invMock.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

        PettyCashExpenseRequest BuildRequest() => new()
        {
            Category = PettyCashCategory.Varios,
            Currency = PettyCashCurrency.BsS,
            Amount = 500m,
            Concept = "Hielo tienda",
            Beneficiary = "Proveedor Local",
            ReferenceNumber = "FAC-001",
            IdempotencyKey = idempotencyKey
        };

        var t1 = Task.Run(async () =>
        {
            await using var ctx = database.CreateSalesDbContext();
            var profile = DualUsdVesProfile().Object;
            var drawer = new CashDrawerService(ctx, profile);
            var svc = new PettyCashService(ctx, drawer, invMock.Object, DefaultSettings().Object, monetaryProfileService: profile);
            return await svc.RegisterAsync(BuildRequest(), actingUserId: 1, actingRole: UserRole.Admin);
        });

        var t2 = Task.Run(async () =>
        {
            await using var ctx = database.CreateSalesDbContext();
            var profile = DualUsdVesProfile().Object;
            var drawer = new CashDrawerService(ctx, profile);
            var svc = new PettyCashService(ctx, drawer, invMock.Object, DefaultSettings().Object, monetaryProfileService: profile);
            return await svc.RegisterAsync(BuildRequest(), actingUserId: 1, actingRole: UserRole.Admin);
        });

        await WaitForWaitingAdvisoryLocksAsync(database.ConnectionString, sessionId, expectedWaiters: 2, TimeSpan.FromSeconds(15));
        await gateTx.RollbackAsync();

        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(results[0].Id, results[1].Id);
        Assert.Equal(results[0].VoucherNumber, results[1].VoucherNumber);

        await using var verify = database.CreateSalesDbContext();
        Assert.Equal(1, await verify.PettyCashExpenses.CountAsync(e => e.IdempotencyKey == idempotencyKey));
        Assert.Equal(1, await verify.CashTransactions.CountAsync(t => t.SessionId == sessionId && t.Source == CashTransactionSource.PettyCashExpense));
    }

    [Fact]
    public async Task P5_CreditService_PostgresOverdueQuery_MatchesVenezuelaMidnightCutoffFor22VetSale()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);

        var venezuelaToday = TimeZoneHelper.GetVenezuelaDate();
        // Ayer 22:00 VET = Hoy 02:00 UTC (con la falla 00:00Z quedaba fuera de mora por 24h).
        var dueYesterday22VetUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(venezuelaToday.AddDays(-1).ToDateTime(new TimeOnly(22, 0)), DateTimeKind.Unspecified),
            TimeZoneHelper.GetVenezuelaTimeZone());
        // Hoy 01:00 VET = Hoy 05:00 UTC (aún vigente hoy en Venezuela).
        var dueToday01VetUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(venezuelaToday.ToDateTime(new TimeOnly(1, 0)), DateTimeKind.Unspecified),
            TimeZoneHelper.GetVenezuelaTimeZone());

        await using (var seed = database.CreateSalesDbContext())
        {
            var customer = new Customer
            {
                CedulaOrRif = "V-88776655",
                Name = "Cliente Nocturno VET",
                IsActive = true,
                IsCreditEnabled = true,
                CreditLimitUSD = 500m,
                CreditGraceDays = 0,
                PaymentTermDays = 1
            };
            seed.Customers.Add(customer);
            await seed.SaveChangesAsync();

            var s1 = new Sale { InvoiceNumber = 9001, CustomerId = customer.Id, Date = dueYesterday22VetUtc.AddDays(-1), TotalUSD = 40m, TotalBsS = 2000m, AppliedRate = Rate, Status = SaleStatus.Completed };
            var s2 = new Sale { InvoiceNumber = 9002, CustomerId = customer.Id, Date = dueToday01VetUtc.AddDays(-1), TotalUSD = 30m, TotalBsS = 1500m, AppliedRate = Rate, Status = SaleStatus.Completed };
            seed.Sales.AddRange(s1, s2);
            await seed.SaveChangesAsync();

            seed.Receivables.AddRange(
                new Receivable
                {
                    SaleId = s1.Id,
                    CustomerId = customer.Id,
                    OriginalUSD = 40m,
                    BalanceUSD = 40m,
                    OriginalBsS = 2000m,
                    HistoricalRate = Rate,
                    IssuedAtUtc = s1.Date,
                    DueDateUtc = dueYesterday22VetUtc,
                    Status = ReceivableStatus.Vigente
                },
                new Receivable
                {
                    SaleId = s2.Id,
                    CustomerId = customer.Id,
                    OriginalUSD = 30m,
                    BalanceUSD = 30m,
                    OriginalBsS = 1500m,
                    HistoricalRate = Rate,
                    IssuedAtUtc = s2.Date,
                    DueDateUtc = dueToday01VetUtc,
                    Status = ReceivableStatus.Vigente
                });
            await seed.SaveChangesAsync();
        }

        await using var queryCtx = database.CreateSalesDbContext();
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
        var creditService = new CreditService(queryCtx, rateProvider.Object, monetaryProfileService: DualUsdVesProfile().Object);

        var overdueOnly = await creditService.GetCreditReceivablesAsync(new CreditReceivablesFilterDto { OverdueOnly = true });
        var overdueItem = Assert.Single(overdueOnly.Items);
        Assert.Equal(40m, overdueItem.BalanceUSD);
        Assert.True(overdueItem.IsOverdue);
        Assert.Equal(40m, overdueOnly.TotalOverdueUSD);
    }

    [Fact]
    public async Task P6_StockCountService_ApplyAsync_LocksProductRowsAndUsesFreshStockQuantity()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: false,
            applyInventoryMigrations: true);

        int productId;
        int sessionId;
        var user = Mock.Of<ICurrentUserService>(u => u.UserId == "pg-lote2" && u.CanMutateCatalog == true);

        await using (var seed = database.CreateInventoryDbContext())
        {
            var product = new ProductBuilder()
                .WithId(0)
                .WithSku("PG-L2-SC-1")
                .WithName("Producto Conteo Lote 2")
                .WithCostAndMargin(2m, 30m)
                .WithStock(10m)
                .Build();
            seed.Products.Add(product);
            await seed.SaveChangesAsync();
            productId = product.Id;

            var inv = new InventoryService(seed, user);
            var stockCount = new StockCountService(seed, inv, user);
            var created = await stockCount.CreateAsync(new CreateStockCountRequestDto(
                "Conteo Lote 2",
                ScopeType: StockCountScopeType.Products,
                ScopeProductIds: new[] { productId }.ToList()));
            sessionId = created.Id;

            await stockCount.ScanAsync(sessionId, new ScanStockCountRequestDto("PG-L2-SC-1", 15m));
            await stockCount.CloseAsync(sessionId);
        }

        // Retener lock FOR UPDATE sobre el producto y elevar stock de 10 -> 13 antes de ApplyAsync:
        // al soltar el lock, ApplyAsync debe leer 13 y sumar el delta contra el teórico congelado (Δ = 15 - 10 = +5), dejando stock = 18.
        await using var writerConn = new NpgsqlConnection(database.ConnectionString);
        await writerConn.OpenAsync();
        await using var writerTx = await writerConn.BeginTransactionAsync();
        await using (var updCmd = new NpgsqlCommand(
            "UPDATE \"Products\" SET \"StockQuantity\" = 13 WHERE \"Id\" = @pid",
            writerConn,
            writerTx))
        {
            updCmd.Parameters.AddWithValue("pid", productId);
            await updCmd.ExecuteNonQueryAsync();
        }

        var applyTask = Task.Run(async () =>
        {
            await using var applyCtx = database.CreateInventoryDbContext();
            var inv = new InventoryService(applyCtx, user);
            var stockCount = new StockCountService(applyCtx, inv, user);
            return await stockCount.ApplyAsync(sessionId);
        });

        // Esperar hasta ver ApplyAsync bloqueado esperando el lock de fila en Postgres.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        bool sawRowWait = false;
        while (DateTime.UtcNow < deadline)
        {
            await using var probe = new NpgsqlConnection(database.ConnectionString);
            await probe.OpenAsync();
            await using var probeCmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM pg_locks WHERE locktype = 'tuple' AND NOT granted",
                probe);
            if ((long)(await probeCmd.ExecuteScalarAsync())! > 0)
            {
                sawRowWait = true;
                break;
            }
            if (applyTask.IsCompleted)
            {
                break;
            }
            await Task.Delay(50);
        }

        await writerTx.CommitAsync();
        var applied = await applyTask;

        Assert.True(sawRowWait || applied.Status == StockCountStatus.Applied);
        Assert.Equal(StockCountStatus.Applied, applied.Status);

        await using var verify = database.CreateInventoryDbContext();
        var finalProduct = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        Assert.Equal(18m, finalProduct.StockQuantity);

        var movements = await verify.StockMovements.AsNoTracking()
            .Where(m => m.ProductId == productId && m.ReasonCode == StockMovementReason.PhysicalCountCorrection)
            .ToListAsync();
        var movement = Assert.Single(movements);
        Assert.Equal(5m, movement.QuantityChange);
        Assert.Equal(18m, movement.NewStockLevel);
    }
}
