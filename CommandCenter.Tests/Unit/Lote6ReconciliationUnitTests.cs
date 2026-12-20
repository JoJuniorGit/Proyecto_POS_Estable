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
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module;
using Sales.Module.Data;
using Sales.Module.DTOs.Profitability;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 6: reconciliación contable de P&amp;L realizado/devengado (neteo de vuelto en efectivo,
/// devoluciones Fase 2 a Saldo a Favor / Cambio con merma, cobertura de comisiones en pagos
/// internos) y comparación nativa en USD en Cierre Diario ante cambios de tasa BCV.
/// </summary>
public sealed class Lote6ReconciliationUnitTests
{
    private const decimal DefaultRate = 50m;

    private sealed class Lote6Harness : IDisposable
    {
        private readonly SqliteConnection _salesConnection;
        public SalesDbContext SalesDb { get; }
        public InventoryDbContext InventoryDb { get; }
        public InventoryService InventoryService { get; }
        public CashDrawerService Drawer { get; }
        public CustomerCreditService CreditService { get; }
        public SalesService SalesService { get; }
        public SalesReturnService ReturnService { get; }
        public ProfitabilityService Profitability { get; }
        public DailyClosureService ClosureService { get; }
        public Mock<ITodayExchangeRateProvider> RateProvider { get; } = new();
        private decimal _currentRate;

        public Lote6Harness(decimal initialRate = DefaultRate)
        {
            _currentRate = initialRate;
            (SalesDb, _salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            InventoryDb = TestDatabaseFactory.CreateInventoryDbContext("inv_lote6_" + Guid.NewGuid().ToString("N"));
            InventoryService = new InventoryService(InventoryDb);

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

            RateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => _currentRate);

            var today = TimeZoneHelper.GetVenezuelaDate();
            InventoryDb.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = today,
                Rate = _currentRate,
                UpdatedAt = DateTime.UtcNow
            });
            InventoryDb.SaveChanges();

            TestDatabaseFactory.SeedStandardSalesDataAsync(SalesDb).GetAwaiter().GetResult();
            EnsureCanonicalMethods();

            var tzProvider = new Mock<ITimeZoneProvider>();
            tzProvider.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(TimeZoneHelper.GetVenezuelaTimeZone());

            Drawer = new CashDrawerService(SalesDb, profile.Object);
            CreditService = new CustomerCreditService(SalesDb, Drawer, InventoryService, settings.Object, profile.Object);
            SalesService = new SalesService(
                SalesDb,
                InventoryService,
                Mock.Of<IDomainEventDispatcher>(),
                Drawer,
                settings.Object,
                customerCreditService: CreditService,
                creditService: new CreditService(SalesDb),
                monetaryProfileService: profile.Object);
            ReturnService = new SalesReturnService(
                SalesDb,
                InventoryService,
                Drawer,
                CreditService,
                settings.Object,
                profile.Object,
                todayRateProvider: RateProvider.Object);
            Profitability = new ProfitabilityService(SalesDb, tzProvider.Object, profile.Object, InventoryService);
            var drawerForClosureMock = new Mock<ICashDrawerService>();
            ClosureService = new DailyClosureService(
                SalesDb,
                RateProvider.Object,
                drawerForClosureMock.Object,
                settings.Object,
                profile.Object);
        }

        public async Task UpdateRateAsync(decimal newRate)
        {
            _currentRate = newRate;
            var today = TimeZoneHelper.GetVenezuelaDate();
            var row = await InventoryDb.ExchangeRateHistory.FirstAsync(r => r.Date == today);
            row.Rate = newRate;
            row.UpdatedAt = DateTime.UtcNow;
            await InventoryDb.SaveChangesAsync();
        }

        private void EnsureCanonicalMethods()
        {
            var canonical = new (int Id, string Name, bool IsCash, string Currency, int Order)[]
            {
                (1, "Efectivo USD", true, "USD", 1),
                (2, "Efectivo Bs.S", true, "Bs.S", 2),
                (3, "Punto de Venta", false, "Bs.S", 3),
                (4, "Pago Móvil", false, "Bs.S", 4),
                (5, "Zelle USD", false, "USD", 5)
            };
            foreach (var (id, name, isCash, currency, order) in canonical)
            {
                var pm = SalesDb.PaymentMethods.FirstOrDefault(m => m.Id == id);
                if (pm == null)
                {
                    SalesDb.PaymentMethods.Add(new PaymentMethod
                    {
                        Id = id,
                        Name = name,
                        IsCash = isCash,
                        IsActive = true,
                        IsDeleted = false,
                        Currency = currency,
                        DisplayOrder = order,
                        // Fixture estándar: los métodos canónicos no restringen vueltos ni reembolsos.
                        AllowForChange = true,
                        AllowForRefund = true
                    });
                }
                else
                {
                    pm.Name = name;
                    pm.IsCash = isCash;
                    pm.IsActive = true;
                    pm.IsDeleted = false;
                    pm.Currency = currency;
                    pm.DisplayOrder = order;
                    // La convergencia por Id puede convertir el seed "Card" (banderas false) en
                    // efectivo; el fixture restaura el comportamiento previo a la feature.
                    pm.AllowForChange = true;
                    pm.AllowForRefund = true;
                }
            }
            SalesDb.SaveChanges();
        }

        public async Task<(Product Prod, Product ReplProd, Customer Customer, User Admin)> SeedAsync(
            decimal priceUsd = 100m,
            decimal costUsd = 60m)
        {
            var prod = new Product
            {
                SKU = "L6-A-" + Guid.NewGuid().ToString("N")[..6],
                Name = "Prod Original L6",
                CostPriceUSD = costUsd,
                Cost = costUsd,
                PriceUSD = priceUsd,
                PriceRetailUSD = priceUsd,
                PriceBsS = Math.Round(priceUsd * _currentRate, 2),
                StockQuantity = 50m,
                IsActive = true
            };
            var replProd = new Product
            {
                SKU = "L6-B-" + Guid.NewGuid().ToString("N")[..6],
                Name = "Prod Reemplazo L6",
                CostPriceUSD = costUsd,
                Cost = costUsd,
                PriceUSD = priceUsd,
                PriceRetailUSD = priceUsd,
                PriceBsS = Math.Round(priceUsd * _currentRate, 2),
                StockQuantity = 50m,
                IsActive = true
            };
            InventoryDb.Products.AddRange(prod, replProd);
            await InventoryDb.SaveChangesAsync();

            var customer = new Customer
            {
                CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
                Name = "Cliente Lote 6",
                Phone = "04141112233",
                IsDefault = false,
                IsActive = true
            };
            var admin = new User
            {
                Name = "adm_l6_" + Guid.NewGuid().ToString("N")[..4],
                Username = "adm_l6_" + Guid.NewGuid().ToString("N")[..4],
                FullName = "Admin Lote 6",
                Cedula = "A-" + Guid.NewGuid().ToString("N")[..6],
                PasswordHash = "x",
                Role = UserRole.Admin,
                IsActive = true
            };
            SalesDb.Customers.Add(customer);
            SalesDb.Users.Add(admin);
            await SalesDb.SaveChangesAsync();
            return (prod, replProd, customer, admin);
        }

        public ProfitabilityFilterDto TodayFilter()
        {
            DateOnly todayVe = TimeZoneHelper.GetVenezuelaDate();
            return new ProfitabilityFilterDto
            {
                Preset = ProfitabilityPeriodPreset.Custom,
                FromDate = todayVe,
                ToDate = todayVe
            };
        }

        public void Dispose()
        {
            SalesDb.Dispose();
            _salesConnection.Dispose();
            InventoryDb.Dispose();
        }
    }

    // 1. Cash change netting
    [Fact]
    public async Task CashSaleWithChange_NetIncomeCogsProfitAndPaymentBreakdown_ReconcileExact()
    {
        using var harness = new Lote6Harness(DefaultRate);
        var (prod, _, _, admin) = await harness.SeedAsync(priceUsd: 20m, costUsd: 10m);
        await harness.Drawer.OpenSessionAsync(50000m, DefaultRate, openingBalanceUsd: 500m);

        var s = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.AddItemAsync(s.Id, prod.Id, 1m, DefaultRate);
        await harness.SalesService.CompleteSaleAsync(s.Id, DefaultRate, new[]
        {
            // Cliente entrega 5000 Bs.S ($100) en efectivo por una venta de $20 (vuelto 4000 Bs.S = $80)
            new PaymentInfo(2, 100m, 5000m, null)
        }, changeLegs: new[] { new Sales.Module.DTOs.CheckoutChangeLegRequest { PaymentMethodId = 2, Amount = 4000m } });

        var summary = await harness.Profitability.GetSummaryAsync(harness.TodayFilter());

        Assert.Equal(20m, summary.Realized.CollectedRevenue);
        Assert.Equal(10m, summary.Realized.RealizedCogs);
        Assert.Equal(10m, summary.Realized.RealizedGrossProfit);
        Assert.Equal(10m, summary.Realized.NetProfit);

        var cashRow = Assert.Single(summary.Breakdown.PaymentMethods, m => m.PaymentMethodId == 2);
        Assert.Equal(20m, cashRow.CollectedAmount);

        var bucket = Assert.Single(summary.Breakdown.Series);
        Assert.Equal(20m, bucket.RealizedCollectedRevenue);
        Assert.Equal(10m, bucket.RealizedNetProfit);
    }

    // 2A. Return to StoreCredit (Good Condition) -> Repurchase with StoreCredit
    [Fact]
    public async Task Phase2ReturnGoodToStoreCredit_FollowedByRepurchase_ReconcilesWithoutDoubleRevenueOrZeroCogs()
    {
        using var harness = new Lote6Harness(DefaultRate);
        var (prod, replProd, customer, admin) = await harness.SeedAsync(priceUsd: 100m, costUsd: 60m);
        await harness.Drawer.OpenSessionAsync(10000m, DefaultRate, openingBalanceUsd: 100m);

        // Sale 1: $100 (cost $60) paid Cash Bs.S
        var s1 = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.UpdateSaleCustomerAsync(s1.Id, customer.Id);
        await harness.SalesService.AddItemAsync(s1.Id, prod.Id, 1m, DefaultRate);
        await harness.SalesService.CompleteSaleAsync(s1.Id, DefaultRate, new[] { new PaymentInfo(2, 100m, 5000m, null) });

        var sale1ItemId = (await harness.SalesDb.SaleItems.AsNoTracking().SingleAsync(i => i.SaleId == s1.Id)).Id;

        // Phase 2 Return Good Condition -> $100 StoreCredit (VES pocket)
        await harness.ReturnService.ExecuteReturnAsync(s1.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale1ItemId, GoodConditionQty = 1m } }
        }, admin.Id, authorizedByUserId: admin.Id);

        // Sale 2: $100 (cost $60) paid with that StoreCredit
        var s2 = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.UpdateSaleCustomerAsync(s2.Id, customer.Id);
        await harness.SalesService.AddItemAsync(s2.Id, replProd.Id, 1m, DefaultRate);
        await harness.SalesService.CompleteSaleAsync(s2.Id, DefaultRate, new[]
        {
            new PaymentInfo(0, 100m, 5000m, null) { CustomerCreditCurrency = "VES" }
        });

        var summary = await harness.Profitability.GetSummaryAsync(harness.TodayFilter());

        Assert.Equal(100m, summary.Accrued.NetSales);
        Assert.Equal(60m, summary.Accrued.Cogs);
        Assert.Equal(40m, summary.Accrued.GrossProfit);

        Assert.Equal(100m, summary.Realized.CollectedRevenue);
        Assert.Equal(60m, summary.Realized.RealizedCogs);
        Assert.Equal(40m, summary.Realized.RealizedGrossProfit);

        var bucket = Assert.Single(summary.Breakdown.Series);
        Assert.Equal(100m, bucket.AccruedNetSales);
        Assert.Equal(40m, bucket.AccruedNetProfit);
        Assert.Equal(100m, bucket.RealizedCollectedRevenue);
        Assert.Equal(40m, bucket.RealizedNetProfit);

        Assert.Equal(0, summary.Coverage.UnknownFeePaymentsCount);
        Assert.Equal(0m, summary.Coverage.UnknownFeePaymentAmount);
    }

    // 2B. Return to StoreCredit (Damaged Merma) -> Repurchase absorbs merma loss cleanly
    [Fact]
    public async Task Phase2ReturnDamagedMermaToStoreCredit_FollowedByRepurchase_AbsorbsMermaCostInRealizedAndAccrued()
    {
        using var harness = new Lote6Harness(DefaultRate);
        var (prod, replProd, customer, admin) = await harness.SeedAsync(priceUsd: 100m, costUsd: 60m);
        await harness.Drawer.OpenSessionAsync(10000m, DefaultRate, openingBalanceUsd: 100m);

        var s1 = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.UpdateSaleCustomerAsync(s1.Id, customer.Id);
        await harness.SalesService.AddItemAsync(s1.Id, prod.Id, 1m, DefaultRate);
        await harness.SalesService.CompleteSaleAsync(s1.Id, DefaultRate, new[] { new PaymentInfo(2, 100m, 5000m, null) });
        var sale1ItemId = (await harness.SalesDb.SaleItems.AsNoTracking().SingleAsync(i => i.SaleId == s1.Id)).Id;

        await harness.ReturnService.ExecuteReturnAsync(s1.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Merma verificada en Lote 6",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale1ItemId, DamagedMermaQty = 1m } }
        }, admin.Id, authorizedByUserId: admin.Id);

        var s2 = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.UpdateSaleCustomerAsync(s2.Id, customer.Id);
        await harness.SalesService.AddItemAsync(s2.Id, replProd.Id, 1m, DefaultRate);
        await harness.SalesService.CompleteSaleAsync(s2.Id, DefaultRate, new[]
        {
            new PaymentInfo(0, 100m, 5000m, null) { CustomerCreditCurrency = "VES" }
        });

        var summary = await harness.Profitability.GetSummaryAsync(harness.TodayFilter());

        Assert.Equal(100m, summary.Accrued.NetSales);
        Assert.Equal(120m, summary.Accrued.Cogs);
        Assert.Equal(-20m, summary.Accrued.GrossProfit);

        Assert.Equal(100m, summary.Realized.CollectedRevenue);
        Assert.Equal(120m, summary.Realized.RealizedCogs);
        Assert.Equal(-20m, summary.Realized.RealizedGrossProfit);

        var bucket = Assert.Single(summary.Breakdown.Series);
        Assert.Equal(100m, bucket.RealizedCollectedRevenue);
        Assert.Equal(-20m, bucket.RealizedNetProfit);
        Assert.Equal(-20m, bucket.AccruedNetProfit);

        var mermaProd = Assert.Single(summary.Breakdown.Products, p => p.ProductId == prod.Id);
        Assert.Equal(0m, mermaProd.Revenue);
        Assert.Equal(60m, mermaProd.Cogs);
        Assert.Equal(-60m, mermaProd.GrossProfit);
    }

    // 3 & 4. Merchandise Exchange ($100 -> $100) + Exchange Credit FeeCoverage
    [Fact]
    public async Task Phase2MerchandiseExchange_RecognizesReplacementCogs_AndExcludesInternalCreditFromUnknownFees()
    {
        using var harness = new Lote6Harness(DefaultRate);
        var (prod, replProd, customer, admin) = await harness.SeedAsync(priceUsd: 100m, costUsd: 60m);
        await harness.Drawer.OpenSessionAsync(10000m, DefaultRate, openingBalanceUsd: 100m);

        var s1 = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.UpdateSaleCustomerAsync(s1.Id, customer.Id);
        await harness.SalesService.AddItemAsync(s1.Id, prod.Id, 1m, DefaultRate);
        await harness.SalesService.CompleteSaleAsync(s1.Id, DefaultRate, new[] { new PaymentInfo(2, 100m, 5000m, null) });
        var sale1ItemId = (await harness.SalesDb.SaleItems.AsNoTracking().SingleAsync(i => i.SaleId == s1.Id)).Id;

        await harness.ReturnService.ExecuteReturnAsync(s1.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale1ItemId, GoodConditionQty = 1m } },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = { new ReturnExchangeCartItemRequest { ProductId = replProd.Id, Quantity = 1m } }
            }
        }, admin.Id, authorizedByUserId: admin.Id);

        var summary = await harness.Profitability.GetSummaryAsync(harness.TodayFilter());

        Assert.Equal(100m, summary.Accrued.NetSales);
        Assert.Equal(60m, summary.Accrued.Cogs);
        Assert.Equal(40m, summary.Accrued.GrossProfit);

        Assert.Equal(100m, summary.Realized.CollectedRevenue);
        Assert.Equal(60m, summary.Realized.RealizedCogs);
        Assert.Equal(40m, summary.Realized.RealizedGrossProfit);

        Assert.Equal(0, summary.Coverage.UnknownFeePaymentsCount);
        Assert.Equal(0m, summary.Coverage.UnknownFeePaymentAmount);
    }

    // 5. Native USD comparison in DailyClosure across mid-shift BCV rate change
    [Fact]
    public async Task DailyClosure_ZelleUsdPaidAtRate50_ClosedAtRate55DeclaringExact100Usd_ProducesZeroDifference()
    {
        using var harness = new Lote6Harness(initialRate: 50m);
        var (prod, _, _, admin) = await harness.SeedAsync(priceUsd: 100m, costUsd: 60m);
        await harness.Drawer.OpenSessionAsync(0m, 50m, openingBalanceUsd: 0m);

        var s = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.AddItemAsync(s.Id, prod.Id, 1m, 50m);
        await harness.SalesService.CompleteSaleAsync(s.Id, 50m, new[] { new PaymentInfo(5, 100m, 5000m, "100001") });

        // Tasa BCV sube a 55 Bs.S/USD a mitad de turno antes del cierre
        await harness.UpdateRateAsync(55m);

        var closureResult = await harness.ClosureService.CreateClosureFromCommandAsync(
            new CreateClosureCommand(
                DateTime.UtcNow,
                admin.Id.ToString(),
                "Cierre cambio tasa",
                new List<DeclaredPaymentAmount>
                {
                    new(5, 100m)
                }),
            CancellationToken.None);

        var zelleReport = Assert.Single(closureResult.Details, d => d.PaymentMethodId == 5);
        Assert.Equal("USD", zelleReport.Currency);
        Assert.Equal(100m, zelleReport.SystemAmount);
        Assert.Equal(100m, zelleReport.DeclaredAmount);
        Assert.Equal(0m, zelleReport.Difference);
        Assert.Equal(ClosureStatus.Balanced, zelleReport.Status);

        var persisted = await harness.SalesDb.DailyClosures
            .AsNoTracking()
            .Include(c => c.Details)
            .SingleAsync(c => c.Id == closureResult.ClosureId);
        var zelleDetail = Assert.Single(persisted.Details, d => d.PaymentMethodId == 5);
        Assert.Equal(5500m, zelleDetail.ExpectedAmountBsS);
        Assert.Equal(5500m, zelleDetail.ActualAmountBsS);
        Assert.Equal(0m, zelleDetail.DifferenceBsS);
    }
}
