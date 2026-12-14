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
using Core.Events;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module;
using Sales.Module.Data;
using Sales.Module.DTOs.Profitability;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote6ReconciliationPostgresTests
{
    private const decimal DefaultRate = 50m;

    private static InventoryDbContext CreateInventoryDb(IsolatedPostgresDatabase database) =>
        new(new DbContextOptionsBuilder<InventoryDbContext>().UseNpgsql(database.ConnectionString).Options);

    private static async Task SeedRateAsync(InventoryDbContext invDb, decimal rate)
    {
        var today = TimeZoneHelper.GetVenezuelaDate();
        var row = await invDb.ExchangeRateHistory.FirstOrDefaultAsync(r => r.Date == today);
        if (row == null)
        {
            invDb.ExchangeRateHistory.Add(new ExchangeRateHistory { Date = today, Rate = rate, UpdatedAt = DateTime.UtcNow });
        }
        else
        {
            row.Rate = rate;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await invDb.SaveChangesAsync();
    }

    private static async Task<int> EnsureZelleMethodAsync(SalesDbContext salesDb)
    {
        var existing = await salesDb.PaymentMethods.FirstOrDefaultAsync(p => p.Name == "Zelle USD");
        if (existing != null)
        {
            existing.Currency = "USD";
            existing.IsCash = false;
            existing.IsActive = true;
            existing.IsDeleted = false;
            await salesDb.SaveChangesAsync();
            return existing.Id;
        }

        var zelle = new PaymentMethod
        {
            Name = "Zelle USD",
            IsCash = false,
            IsActive = true,
            IsDeleted = false,
            Currency = "USD",
            DisplayOrder = 55
        };
        salesDb.PaymentMethods.Add(zelle);
        await salesDb.SaveChangesAsync();
        return zelle.Id;
    }

    private static async Task<(Product Prod, Product ReplProd, Customer Customer, User Admin)> SeedCoreAsync(
        SalesDbContext salesDb,
        InventoryDbContext invDb,
        decimal priceUsd = 100m,
        decimal costUsd = 60m,
        decimal rate = DefaultRate)
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var prod = new Product
        {
            SKU = "PG6-A-" + suffix,
            Name = "Prod Orig PG6 " + suffix,
            CostPriceUSD = costUsd,
            Cost = costUsd,
            PriceUSD = priceUsd,
            PriceRetailUSD = priceUsd,
            PriceBsS = Math.Round(priceUsd * rate, 2),
            StockQuantity = 50m,
            IsActive = true
        };
        var repl = new Product
        {
            SKU = "PG6-B-" + suffix,
            Name = "Prod Repl PG6 " + suffix,
            CostPriceUSD = costUsd,
            Cost = costUsd,
            PriceUSD = priceUsd,
            PriceRetailUSD = priceUsd,
            PriceBsS = Math.Round(priceUsd * rate, 2),
            StockQuantity = 50m,
            IsActive = true
        };
        invDb.Products.AddRange(prod, repl);
        await invDb.SaveChangesAsync();

        var customer = new Customer
        {
            CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
            Name = "Cliente PG6 " + suffix,
            Phone = "04141112233",
            IsDefault = false,
            IsActive = true
        };
        var admin = new User
        {
            Name = "adm6_" + suffix,
            Username = "adm6_" + suffix,
            FullName = "Admin PG6",
            Cedula = "A-" + suffix,
            PasswordHash = "x",
            Role = UserRole.Admin,
            IsActive = true
        };
        salesDb.Customers.Add(customer);
        salesDb.Users.Add(admin);
        await salesDb.SaveChangesAsync();
        return (prod, repl, customer, admin);
    }

    private sealed class MutableRateHolder(decimal initialRate)
    {
        public decimal Rate { get; set; } = initialRate;
    }

    private static (
        SalesService Sales,
        SalesReturnService Returns,
        CashDrawerService Drawer,
        ProfitabilityService Profitability,
        DailyClosureService Closure,
        MutableRateHolder RateHolder) BuildStack(
            SalesDbContext salesDb,
            InventoryDbContext invDb,
            decimal initialRate = DefaultRate)
    {
        var holder = new MutableRateHolder(initialRate);
        var invService = new InventoryService(invDb);

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                keys.Distinct().ToDictionary(k => k, _ => (string?)null));

        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "VES",
            SecondaryCurrencySymbol = "Bs.S",
            IsConfigured = true
        });

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => holder.Rate);

        var tzProvider = new Mock<ITimeZoneProvider>();
        tzProvider.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(TimeZoneHelper.GetVenezuelaTimeZone());

        var drawer = new CashDrawerService(salesDb, profile.Object);
        var credit = new CustomerCreditService(salesDb, drawer, invService, settings.Object, profile.Object);
        var sales = new SalesService(salesDb, invService, Mock.Of<IDomainEventDispatcher>(), drawer, settings.Object, customerCreditService: credit, creditService: new CreditService(salesDb), monetaryProfileService: profile.Object);
        var returns = new SalesReturnService(salesDb, invService, drawer, credit, settings.Object, profile.Object, todayRateProvider: rateProvider.Object);
        var profitability = new ProfitabilityService(salesDb, tzProvider.Object, profile.Object, invService);
        var closure = new DailyClosureService(salesDb, rateProvider.Object, drawer, settings.Object, profile.Object);
        return (sales, returns, drawer, profitability, closure, holder);
    }

    private static ProfitabilityFilterDto TodayFilter()
    {
        DateOnly todayVe = TimeZoneHelper.GetVenezuelaDate();
        return new ProfitabilityFilterDto
        {
            Preset = ProfitabilityPeriodPreset.Custom,
            FromDate = todayVe,
            ToDate = todayVe
        };
    }

    [Fact]
    public async Task CashChangeAndPhase2ExchangeAndStoreCredit_ReconcileEndToEndOnPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);

        // Escenario A: Venta $20 (costo $10) con billete $100 (vuelto $80) -> Realized $20 / $10 COGS / $10 Prof
        await using (var sDb = database.CreateSalesDbContext())
        await using (var iDb = CreateInventoryDb(database))
        {
            await SeedRateAsync(iDb, DefaultRate);
            var (prod, _, _, admin) = await SeedCoreAsync(sDb, iDb, priceUsd: 20m, costUsd: 10m);
            var (sales, _, drawer, profit, _, _) = BuildStack(sDb, iDb);
            await drawer.OpenSessionAsync(50000m, DefaultRate, openingBalanceUsd: 200m);

            var s = await sales.StartSaleAsync(admin.Id);
            await sales.AddItemAsync(s.Id, prod.Id, 1m, DefaultRate);
            await sales.CompleteSaleAsync(s.Id, DefaultRate, new[] { new PaymentInfo(2, 100m, 5000m, null) });

            var summary = await profit.GetSummaryAsync(TodayFilter());
            Assert.Equal(20m, summary.Realized.CollectedRevenue);
            Assert.Equal(10m, summary.Realized.RealizedCogs);
            Assert.Equal(10m, summary.Realized.RealizedGrossProfit);
            Assert.Equal(20m, Assert.Single(summary.Breakdown.PaymentMethods, m => m.PaymentMethodId == 2).CollectedAmount);
        }

        // Escenario B: Nuevo DB aislado para Devolución Fase 2 Saldo a Favor (Merma) + Recompra + Cambio + Coverage
        await using var db2 = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using (var sDb = db2.CreateSalesDbContext())
        await using (var iDb = CreateInventoryDb(db2))
        {
            await SeedRateAsync(iDb, DefaultRate);
            var (prod, repl, customer, admin) = await SeedCoreAsync(sDb, iDb, priceUsd: 100m, costUsd: 60m);
            var (sales, returns, drawer, profit, _, _) = BuildStack(sDb, iDb);
            await drawer.OpenSessionAsync(10000m, DefaultRate, openingBalanceUsd: 100m);

            // 1. Venta $100 -> Merma a Saldo a Favor -> Recompra $100
            var s1 = await sales.StartSaleAsync(admin.Id);
            await sales.UpdateSaleCustomerAsync(s1.Id, customer.Id);
            await sales.AddItemAsync(s1.Id, prod.Id, 1m, DefaultRate);
            await sales.CompleteSaleAsync(s1.Id, DefaultRate, new[] { new PaymentInfo(2, 100m, 5000m, null) });
            int item1Id = (await sDb.SaleItems.AsNoTracking().SingleAsync(i => i.SaleId == s1.Id)).Id;

            await returns.ExecuteReturnAsync(s1.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
                Notes = "Merma verificada PG",
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = item1Id, DamagedMermaQty = 1m } }
            }, admin.Id, authorizedByUserId: admin.Id);

            var s2 = await sales.StartSaleAsync(admin.Id);
            await sales.UpdateSaleCustomerAsync(s2.Id, customer.Id);
            await sales.AddItemAsync(s2.Id, repl.Id, 1m, DefaultRate);
            await sales.CompleteSaleAsync(s2.Id, DefaultRate, new[] { new PaymentInfo(0, 100m, 5000m, null) { CustomerCreditCurrency = "VES" } });

            // 2. Sobre la venta 2 ($100 Good), ejecutar Cambio Fase 2 ($100 -> $100)
            int item2Id = (await sDb.SaleItems.AsNoTracking().SingleAsync(i => i.SaleId == s2.Id)).Id;
            await returns.ExecuteReturnAsync(s2.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
                ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = item2Id, GoodConditionQty = 1m } },
                ExchangeOrder = new ReturnExchangeOrderRequest
                {
                    Items = { new ReturnExchangeCartItemRequest { ProductId = repl.Id, Quantity = 1m } }
                }
            }, admin.Id, authorizedByUserId: admin.Id);

            var summary = await profit.GetSummaryAsync(TodayFilter());
            // Net final: Sale1($100, COGS$60) - Merma($100, COGS$0) + Sale2($100, COGS$60) - ExchRet($100, COGS$60) + ExchOrder($100, COGS$60)
            // => Revenue = $100, COGS = $120, GrossProfit = -$20 (tanto Accrued, Realized y Series)
            Assert.Equal(100m, summary.Accrued.NetSales);
            Assert.Equal(120m, summary.Accrued.Cogs);
            Assert.Equal(-20m, summary.Accrued.GrossProfit);

            Assert.Equal(100m, summary.Realized.CollectedRevenue);
            Assert.Equal(120m, summary.Realized.RealizedCogs);
            Assert.Equal(-20m, summary.Realized.RealizedGrossProfit);

            var bucket = Assert.Single(summary.Breakdown.Series);
            Assert.Equal(100m, bucket.RealizedCollectedRevenue);
            Assert.Equal(-20m, bucket.RealizedNetProfit);

            Assert.Equal(0, summary.Coverage.UnknownFeePaymentsCount);
            Assert.Equal(0m, summary.Coverage.UnknownFeePaymentAmount);
        }
    }

    [Fact]
    public async Task DailyClosure_NativeUsdComparisonOnPostgres_EliminatesPhantomDifferenceOnRateChange()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var sDb = database.CreateSalesDbContext();
        await using var iDb = CreateInventoryDb(database);

        await SeedRateAsync(iDb, 50m);
        int zelleMethodId = await EnsureZelleMethodAsync(sDb);
        var (prod, _, _, admin) = await SeedCoreAsync(sDb, iDb, priceUsd: 100m, costUsd: 60m, rate: 50m);
        var (sales, _, drawer, _, closure, rateHolder) = BuildStack(sDb, iDb, initialRate: 50m);
        await drawer.OpenSessionAsync(0m, 50m, openingBalanceUsd: 0m);

        var s = await sales.StartSaleAsync(admin.Id);
        await sales.AddItemAsync(s.Id, prod.Id, 1m, 50m);
        await sales.CompleteSaleAsync(s.Id, 50m, new[] { new PaymentInfo(zelleMethodId, 100m, 5000m, "PG-ZELLE-1") });

        // Cambio de tasa BCV antes del cierre: 50 -> 55
        rateHolder.Rate = 55m;
        await SeedRateAsync(iDb, 55m);

        var result = await closure.CreateClosureFromCommandAsync(
            new CreateClosureCommand(
                DateTime.UtcNow,
                admin.Id.ToString(),
                "Cierre PG tasa 55",
                new List<DeclaredPaymentAmount>
                {
                    new(zelleMethodId, 100m)
                }),
            CancellationToken.None);

        var zelle = Assert.Single(result.Details, d => d.PaymentMethodId == zelleMethodId);
        Assert.Equal("USD", zelle.Currency);
        Assert.Equal(100m, zelle.SystemAmount);
        Assert.Equal(100m, zelle.DeclaredAmount);
        Assert.Equal(0m, zelle.Difference);
        Assert.Equal(ClosureStatus.Balanced, zelle.Status);
    }
}
