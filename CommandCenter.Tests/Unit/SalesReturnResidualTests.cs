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
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Wave 2 Finding #13: verifies that multi-step and mixed legacy+Phase-2 returns
/// absorb rounding residuals on the final remaining return step so line totals
/// in Bs.S and 4dp USD match a single-shot full return without double- or under-crediting.
/// </summary>
public sealed class SalesReturnResidualTests
{
    private sealed class ResidualHarness : IDisposable
    {
        private readonly SqliteConnection _salesConnection;

        public SalesDbContext SalesDb { get; }
        public InventoryDbContext InventoryDb { get; }
        public InventoryService InventoryService { get; }
        public CashDrawerService Drawer { get; }
        public CustomerCreditService CreditService { get; }
        public SalesReturnService ReturnService { get; }
        public Mock<ISystemSettingsService> Settings { get; } = new();
        public Mock<IMonetaryProfileService> MonetaryProfile { get; } = new();

        public ResidualHarness(decimal rate)
        {
            (SalesDb, _salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            InventoryDb = TestDatabaseFactory.CreateInventoryDbContext("sr_res_" + Guid.NewGuid().ToString("N"));
            InventoryDb.Database.EnsureCreated();

            var settingsStore = new Dictionary<string, string?>
            {
                [SettingKeys.Returns.ReturnWindowDays] = "0",
                [SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0",
                [SettingKeys.AllowNegativeStock] = "False",
                ["CompanyLegalName"] = "FARMACIA PRUEBA CA"
            };

            Settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
                .ReturnsAsync((string k) => settingsStore.GetValueOrDefault(k));
            Settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(k => k, k => settingsStore.GetValueOrDefault(k)));

            MonetaryProfile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
                new MonetaryProfileDto
                {
                    Mode = MonetaryMode.Dual,
                    PrimaryCurrencyCode = "USD",
                    PrimaryCurrencySymbol = "$",
                    SecondaryCurrencyCode = "VES",
                    SecondaryCurrencySymbol = "Bs.S"
                });

            var today = TimeZoneHelper.GetVenezuelaDate();
            InventoryDb.ExchangeRateHistory.Add(new ExchangeRateHistory { Date = today, Rate = rate, UpdatedAt = DateTime.UtcNow });
            InventoryDb.SaveChanges();

            InventoryService = new InventoryService(
                InventoryDb,
                cache: new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
            Drawer = new CashDrawerService(SalesDb, MonetaryProfile.Object);
            CreditService = new CustomerCreditService(SalesDb, Drawer, InventoryService, Settings.Object, MonetaryProfile.Object);

            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rate);

            ReturnService = new SalesReturnService(
                SalesDb,
                InventoryService,
                Drawer,
                CreditService,
                Settings.Object,
                MonetaryProfile.Object,
                todayRateProvider: rateProvider.Object);
        }

        public async Task<(Product Prod, Customer Cust, User Admin)> SeedCatalogAsync(decimal rate)
        {
            var prod = new Product
            {
                SKU = "RES-" + Guid.NewGuid().ToString("N")[..5],
                Name = "Producto Residual",
                CostPriceUSD = 0.50m,
                PriceUSD = Math.Round(100m / 3m / rate, 4, MidpointRounding.AwayFromZero),
                PriceRetailUSD = Math.Round(100m / 3m / rate, 4, MidpointRounding.AwayFromZero),
                PriceBsS = 33.33m,
                StockQuantity = 20m,
                IsActive = true
            };
            InventoryDb.Products.Add(prod);
            await InventoryDb.SaveChangesAsync();

            var customer = new Customer
            {
                CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
                Name = "Cliente Residual",
                Phone = "04141112233",
                IsDefault = false,
                IsActive = true,
                IsCreditEnabled = true,
                CreditLimitUSD = 500m
            };
            var admin = new User
            {
                Name = "Admin Residual",
                FullName = "Admin Residual",
                Cedula = "ADM-" + Random.Shared.Next(1000, 9999),
                PasswordHash = "x",
                Role = UserRole.Admin
            };
            SalesDb.Customers.Add(customer);
            SalesDb.Users.Add(admin);
            await SalesDb.SaveChangesAsync();
            return (prod, customer, admin);
        }

        public async Task<Sale> SeedThreeUnit100BsSSaleAsync(
            int invoiceNumber,
            Customer customer,
            User actor,
            Product product,
            decimal rate,
            decimal deliveredQty = 3m,
            bool isCustody = false)
        {
            decimal totalBsS = 100.00m;
            decimal totalUsd4dp = PricingCalculator.ToUSD(totalBsS, rate, 4);
            var sale = new Sale
            {
                InvoiceNumber = invoiceNumber,
                CustomerId = customer.Id,
                CustomerName = customer.Name,
                CustomerCedula = customer.CedulaOrRif,
                CashierId = actor.Id,
                Date = DateTime.UtcNow,
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                DeliveryStatus = isCustody
                    ? (deliveredQty == 0m ? SaleDeliveryStatus.PendingPickup : SaleDeliveryStatus.PartiallyDelivered)
                    : SaleDeliveryStatus.Delivered,
                AppliedRate = rate,
                Subtotal = totalUsd4dp,
                TotalUSD = Math.Round(totalUsd4dp, 2, MidpointRounding.AwayFromZero),
                SubtotalBsS = totalBsS,
                TotalBsS = totalBsS,
                FinalPaidAmountBsS = totalBsS,
                Items =
                {
                    new SaleItem
                    {
                        ProductId = product.Id,
                        ProductName = product.Name,
                        Quantity = 3m,
                        DeliveredQuantity = deliveredQty,
                        UnitPrice = Math.Round(totalUsd4dp / 3m, 4, MidpointRounding.AwayFromZero),
                        UnitPriceBsS = Math.Round(totalBsS / 3m, 4, MidpointRounding.AwayFromZero),
                        Subtotal = totalUsd4dp,
                        SubtotalBsS = totalBsS,
                        UnitCostUSD = product.CostPriceUSD,
                        UnitCostLocal = product.CostPriceUSD * rate
                    }
                },
                Payments =
                {
                    new SalePayment
                    {
                        PaymentMethodId = 1,
                        Amount = Math.Round(totalUsd4dp, 2, MidpointRounding.AwayFromZero),
                        AmountBsS = totalBsS,
                        ExchangeRate = rate,
                        CurrencyCode = "Bs.S",
                        CreatedAt = DateTime.UtcNow
                    }
                }
            };
            SalesDb.Sales.Add(sale);
            await SalesDb.SaveChangesAsync();
            return sale;
        }

        public void Dispose()
        {
            SalesDb.Dispose();
            InventoryDb.Dispose();
            _salesConnection.Dispose();
        }
    }

    [Fact]
    public async Task ExecuteReturn_ThreeStepSplitOn100BsSLine_CapturesCentResidualAndMatchesSingleShotUsd()
    {
        const decimal rate = 35m;
        using var h = new ResidualHarness(rate);
        var (prod, cust, admin) = await h.SeedCatalogAsync(rate);
        var multiSale = await h.SeedThreeUnit100BsSSaleAsync(101, cust, admin, prod, rate);
        var singleSale = await h.SeedThreeUnit100BsSSaleAsync(102, cust, admin, prod, rate);

        int multiItemId = multiSale.Items.Single().Id;
        int singleItemId = singleSale.Items.Single().Id;

        var singleShot = await h.ReturnService.PreviewReturnAsync(singleSale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = singleItemId, GoodConditionQty = 3m } }
        });

        static CreateSalesReturnRequest OneUnitReturn(int itemId) => new()
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemId, GoodConditionQty = 1m } }
        };

        var step1 = await h.ReturnService.ExecuteReturnAsync(multiSale.Id, OneUnitReturn(multiItemId), admin.Id, admin.Id);
        var step2 = await h.ReturnService.ExecuteReturnAsync(multiSale.Id, OneUnitReturn(multiItemId), admin.Id, admin.Id);

        var finalPreview = await h.ReturnService.PreviewReturnAsync(multiSale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = multiItemId, GoodConditionQty = 1m } }
        });
        var step3 = await h.ReturnService.ExecuteReturnAsync(multiSale.Id, OneUnitReturn(multiItemId), admin.Id, admin.Id);

        Assert.Equal(33.33m, step1.TotalReturnedBsS);
        Assert.Equal(33.33m, step2.TotalReturnedBsS);
        Assert.Equal(33.34m, finalPreview.TotalReturnedBsS);
        Assert.Equal(33.34m, step3.TotalReturnedBsS);
        Assert.Equal(100.00m, step1.TotalReturnedBsS + step2.TotalReturnedBsS + step3.TotalReturnedBsS);

        // 100 / 35 = 2.8571 USD (single-shot): 0.9524 + 0.9524 + 0.9523 = 2.8571 USD
        decimal sumUsd = step1.TotalReturnedUsd + step2.TotalReturnedUsd + step3.TotalReturnedUsd;
        Assert.Equal(singleShot.TotalReturnedUsd, sumUsd);
        Assert.Equal(singleShot.TotalReturnedBsS, step1.TotalReturnedBsS + step2.TotalReturnedBsS + step3.TotalReturnedBsS);

        var balances = await h.CreditService.GetCustomerBalancesAsync(cust.Id);
        Assert.Equal(100.00m, balances.BalanceLocal);
    }

    [Fact]
    public async Task ExecuteReturn_MixedLegacyCreditReturnAndPhase2Returns_CompletesLineWithoutDoubleOrUnderCrediting()
    {
        const decimal rate = 35m;
        using var h = new ResidualHarness(rate);
        var (prod, cust, admin) = await h.SeedCatalogAsync(rate);
        var sale = await h.SeedThreeUnit100BsSSaleAsync(201, cust, admin, prod, rate);
        var saleItem = sale.Items.Single();

        decimal fullUsd = PricingCalculator.ToUSD(100.00m, rate, 4); // 2.8571
        decimal legacyUnitUsd = Math.Round(fullUsd / 3m, 4, MidpointRounding.AwayFromZero); // 0.9524
        decimal legacyExpectedBsS = PricingCalculator.RoundToDigital(legacyUnitUsd * rate); // 33.33

        var receivable = new Receivable
        {
            SaleId = sale.Id,
            CustomerId = cust.Id,
            OriginalUSD = fullUsd,
            BalanceUSD = 0m,
            OriginalBsS = 100.00m,
            HistoricalRate = rate,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-1),
            DueDateUtc = DateTime.UtcNow.AddDays(15),
            Status = ReceivableStatus.Pagada
        };
        h.SalesDb.Receivables.Add(receivable);
        await h.SalesDb.SaveChangesAsync();

        h.SalesDb.CreditReturns.Add(new CreditReturn
        {
            SaleId = sale.Id,
            ReceivableId = receivable.Id,
            CustomerId = cust.Id,
            ReturnedUSD = legacyUnitUsd,
            RefundedUSD = 0m,
            RefundedBsS = 0m,
            CreatedAtUtc = DateTime.UtcNow.AddHours(-2),
            Reason = "Devolución legado parcial",
            CreatedByUserId = admin.Id,
            Items =
            {
                new CreditReturnItem
                {
                    SaleItemId = saleItem.Id,
                    Quantity = 1m,
                    AmountUSD = legacyUnitUsd
                }
            }
        });
        await h.SalesDb.SaveChangesAsync();

        var phase2Step1 = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItem.Id, GoodConditionQty = 1m } }
        }, admin.Id, admin.Id);

        var phase2Step2 = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItem.Id, GoodConditionQty = 1m } }
        }, admin.Id, admin.Id);

        Assert.Equal(33.33m, phase2Step1.TotalReturnedBsS);
        Assert.Equal(33.34m, phase2Step2.TotalReturnedBsS);
        Assert.Equal(100.00m, legacyExpectedBsS + phase2Step1.TotalReturnedBsS + phase2Step2.TotalReturnedBsS);
        Assert.Equal(fullUsd, legacyUnitUsd + phase2Step1.TotalReturnedUsd + phase2Step2.TotalReturnedUsd);

        var returnableAfter = await h.ReturnService.GetReturnableSaleAsync(sale.Id);
        Assert.Equal(0m, Assert.Single(returnableAfter.Items).TotalAvailableToReturnQuantity);
    }

    [Fact]
    public async Task ExecuteReturn_MixedCustodyAndDeliveredSteps_CompletesLineWithoutResidualDrift()
    {
        const decimal rate = 50m;
        using var h = new ResidualHarness(rate);
        var (prod, cust, admin) = await h.SeedCatalogAsync(rate);
        var sale = await h.SeedThreeUnit100BsSSaleAsync(
            301, cust, admin, prod, rate, deliveredQty: 2m, isCustody: true);
        int saleItemId = sale.Items.Single().Id;

        var step1Custody = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, CustodyReleasedQty = 1m } }
        }, admin.Id, admin.Id);

        var step2Delivered = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 1m } }
        }, admin.Id, admin.Id);

        var step3FinalDelivered = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 1m } }
        }, admin.Id, admin.Id);

        Assert.Equal(33.33m, step1Custody.TotalReturnedBsS);
        Assert.Equal(33.33m, step2Delivered.TotalReturnedBsS);
        Assert.Equal(33.34m, step3FinalDelivered.TotalReturnedBsS);
        Assert.Equal(100.00m, step1Custody.TotalReturnedBsS + step2Delivered.TotalReturnedBsS + step3FinalDelivered.TotalReturnedBsS);
        Assert.Equal(2.0000m, step1Custody.TotalReturnedUsd + step2Delivered.TotalReturnedUsd + step3FinalDelivered.TotalReturnedUsd);
    }
}
