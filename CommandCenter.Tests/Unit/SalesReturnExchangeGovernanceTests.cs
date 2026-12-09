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
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 14A (S7): merchandise exchange must use the existing
/// SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor toggle (never the removed "NeverRoundDown"
/// key), keep the effective rate un-ceiled for non-VES/BCV pairs and persist the real rate source.
/// </summary>
public sealed class SalesReturnExchangeGovernanceTests
{
    private sealed class ExchangeHarness : IDisposable
    {
        private readonly SqliteConnection _salesConnection;

        public SalesDbContext SalesDb { get; }
        public InventoryDbContext InventoryDb { get; }
        public SalesReturnService ReturnService { get; }
        public Mock<ISystemSettingsService> Settings { get; } = new();
        public Mock<IMonetaryProfileService> MonetaryProfile { get; } = new();

        private readonly Dictionary<string, string?> _settingsStore = new();

        public ExchangeHarness(MonetaryProfileDto profile, decimal rate)
        {
            (SalesDb, _salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            InventoryDb = TestDatabaseFactory.CreateInventoryDbContext("s7_inv_" + Guid.NewGuid().ToString("N"));
            InventoryDb.Database.EnsureCreated();

            _settingsStore[SettingKeys.Returns.ReturnWindowDays] = "0";
            _settingsStore[SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0";
            _settingsStore[SettingKeys.AllowNegativeStock] = "False";
            _settingsStore["CompanyLegalName"] = "FARMACIA PRUEBA CA";
            _settingsStore[SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor] = "False";
            _settingsStore[SettingKeys.Pricing.DefaultCashBsRoundingRule] = "ExactMath";

            Settings.Setup(service => service.GetSettingAsync(It.IsAny<string>()))
                .ReturnsAsync((string key) => _settingsStore.GetValueOrDefault(key));
            Settings.Setup(service => service.GetSettingsAsync(
                    It.IsAny<IReadOnlyCollection<string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(key => key, key => _settingsStore.GetValueOrDefault(key)));
            Settings.Setup(service => service.SetSettingAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string>((key, value) => _settingsStore[key] = value)
                .Returns(Task.CompletedTask);

            MonetaryProfile.Setup(service => service.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(profile);

            var admin = new Mock<ICurrentUserService>();
            admin.Setup(user => user.CanMutateCatalog).Returns(true);
            admin.Setup(user => user.UserId).Returns("s7-admin");
            var inventoryService = new InventoryService(
                InventoryDb,
                admin.Object,
                new MemoryCache(new MemoryCacheOptions()));

            var drawer = new CashDrawerService(SalesDb, MonetaryProfile.Object);
            var creditService = new CustomerCreditService(
                SalesDb,
                drawer,
                inventoryService,
                Settings.Object,
                MonetaryProfile.Object);

            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(provider => provider.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(rate);
            var currencyRateService = new Mock<ICurrencyRateService>();
            currencyRateService.Setup(service => service.GetRateAsync(
                    profile.PrimaryCurrencyCode,
                    profile.SecondaryCurrencyCode!,
                    It.IsAny<DateOnly?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CurrencyRateQuote(
                    rate,
                    CurrencyRateSource.Manual,
                    TimeZoneHelper.GetVenezuelaDate(),
                    profile.PrimaryCurrencyCode,
                    profile.SecondaryCurrencyCode!));

            ReturnService = new SalesReturnService(
                SalesDb,
                inventoryService,
                drawer,
                creditService,
                Settings.Object,
                MonetaryProfile.Object,
                currencyRateService.Object,
                rateProvider.Object);

            InventoryDb.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = TimeZoneHelper.GetVenezuelaDate(),
                Rate = rate,
                UpdatedAt = DateTime.UtcNow
            });
            InventoryDb.SaveChanges();
        }

        public async Task<(Product Product, Sale Sale, User Admin)> SeedExchangeAsync(decimal rate)
        {
            var product = new Product
            {
                SKU = "S7-" + Guid.NewGuid().ToString("N")[..8],
                Name = "S7 Exchange Product",
                CostPriceUSD = 6m,
                PriceUSD = 10m,
                PriceRetailUSD = 10m,
                PriceBsS = Core.Helpers.PricingCalculator.ToBsSCeiling(10m, rate),
                StockQuantity = 10m,
                IsActive = true
            };
            InventoryDb.Products.Add(product);
            await InventoryDb.SaveChangesAsync();

            var customer = new Customer
            {
                CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
                Name = "S7 Customer",
                Phone = "04140000000",
                IsDefault = false,
                IsActive = true,
                IsCreditEnabled = true,
                CreditLimitUSD = 500m
            };
            var admin = new User
            {
                Name = "S7 Admin",
                FullName = "S7 Admin",
                Cedula = "S7-ADMIN",
                PasswordHash = "x",
                Role = UserRole.Admin
            };
            SalesDb.Customers.Add(customer);
            SalesDb.Users.Add(admin);
            await SalesDb.SaveChangesAsync();

            decimal unitBsS = Core.Helpers.PricingCalculator.ToBsSCeiling(10m, rate);
            var sale = new Sale
            {
                InvoiceNumber = 1,
                CustomerId = customer.Id,
                CustomerName = customer.Name,
                CustomerCedula = customer.CedulaOrRif,
                CashierId = admin.Id,
                Date = DateTime.UtcNow,
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                DeliveryStatus = SaleDeliveryStatus.Delivered,
                AppliedRate = rate,
                Subtotal = 10m,
                TotalUSD = 10m,
                SubtotalBsS = unitBsS,
                TotalBsS = unitBsS,
                FinalPaidAmountBsS = unitBsS,
                Items =
                {
                    new SaleItem
                    {
                        ProductId = product.Id,
                        ProductName = product.Name,
                        Quantity = 1m,
                        DeliveredQuantity = 1m,
                        UnitPrice = 10m,
                        UnitPriceBsS = unitBsS,
                        Subtotal = 10m,
                        SubtotalBsS = unitBsS,
                        UnitCostUSD = 6m,
                        UnitCostLocal = 6m * rate
                    }
                }
            };
            SalesDb.Sales.Add(sale);
            await SalesDb.SaveChangesAsync();
            return (product, sale, admin);
        }

        public void Dispose()
        {
            SalesDb.Dispose();
            InventoryDb.Dispose();
            _salesConnection.Dispose();
        }
    }

    private static CreateSalesReturnRequest ExchangeRequest(Product product, Sale sale) => new()
    {
        ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
        ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
        Items =
        {
            new SalesReturnLineRequest
            {
                OriginalOrderItemId = sale.Items.Single().Id,
                GoodConditionQty = 1m
            }
        },
        ExchangeOrder = new ReturnExchangeOrderRequest
        {
            PriceListType = "Retail",
            Items =
            {
                new ReturnExchangeCartItemRequest
                {
                    ProductId = product.Id,
                    Quantity = 1m
                }
            }
        }
    };

    [Fact]
    public async Task ExecuteReturn_Exchange_UsesMinimumMarginFloorSettingAndNeverRoundDownKey()
    {
        const decimal rate = 50m;
        using var harness = new ExchangeHarness(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "VES",
            SecondaryCurrencySymbol = "Bs.S",
            IsConfigured = true
        }, rate);
        var (product, sale, admin) = await harness.SeedExchangeAsync(rate);

        var result = await harness.ReturnService.ExecuteReturnAsync(
            sale.Id,
            ExchangeRequest(product, sale),
            admin.Id,
            admin.Id);

        Assert.NotNull(result.ExchangeOrderId);
        var exchangeOrder = await harness.SalesDb.Sales.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == result.ExchangeOrderId!.Value);
        Assert.Equal("Bcv", exchangeOrder.AppliedRateSource);
        Assert.Equal(rate, exchangeOrder.AppliedRate);

        harness.Settings.Verify(
            service => service.GetSettingAsync(SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor),
            Times.AtLeastOnce);
        harness.Settings.Verify(
            service => service.GetSettingAsync("NeverRoundDown"),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteReturn_Exchange_NonBcvPair_KeepsFourDecimalRateAndManualSource()
    {
        // A manual USD/COP quote with 4 decimals: the historical Bcv path would ceil it to 4000.13.
        const decimal rate = 4000.1257m;
        using var harness = new ExchangeHarness(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "COP",
            SecondaryCurrencySymbol = "COP$",
            IsConfigured = true
        }, rate);
        var (product, sale, admin) = await harness.SeedExchangeAsync(rate);

        var result = await harness.ReturnService.ExecuteReturnAsync(
            sale.Id,
            ExchangeRequest(product, sale),
            admin.Id,
            admin.Id);

        Assert.NotNull(result.ExchangeOrderId);
        var exchangeOrder = await harness.SalesDb.Sales.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == result.ExchangeOrderId!.Value);
        Assert.Equal("Manual", exchangeOrder.AppliedRateSource);
        Assert.Equal(4000.1257m, exchangeOrder.AppliedRate);
        Assert.Equal("COP", exchangeOrder.SecondaryCurrencyCode);

        harness.Settings.Verify(
            service => service.GetSettingAsync("NeverRoundDown"),
            Times.Never);
    }
}
