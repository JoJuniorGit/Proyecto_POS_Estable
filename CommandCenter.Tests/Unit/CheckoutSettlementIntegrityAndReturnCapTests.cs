using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Block A: method-aware checkout settlement integrity (no universal USD tolerance, no split
/// rounding exploit, real rounding adjustment) and return payouts capped at actual net paid.
/// </summary>
public sealed class CheckoutSettlementIntegrityAndReturnCapTests
{
    private const decimal Rate = 940m;
    private const int UsdCashMethodId = 1;
    private const int BsSCashMethodId = 2;
    private const int PosMethodId = 3;
    private const int PagoMovilMethodId = 4;

    // ─────────────────────────────────────────────────────────────────────────
    // Checkout harness (real SQLite + CashDrawerService)
    // ─────────────────────────────────────────────────────────────────────────

    private sealed class CheckoutHarness : IDisposable
    {
        public SalesDbContext Context { get; }
        public SalesService Sales { get; }
        public CheckoutCalculationService Preview { get; }
        public CashDrawerService Drawer { get; }
        public Mock<IInventoryService> Inventory { get; } = new();
        public Mock<ISystemSettingsService> Settings { get; } = new();

        private CheckoutHarness(SalesDbContext context)
        {
            Context = context;
            Inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
            Inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<SaleProductInfoDto>());
            Inventory.Setup(i => i.EnrollInTransactionAsync(It.IsAny<System.Data.Common.DbTransaction>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Inventory.Setup(i => i.DetachFromTransactionAsync(It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Inventory.Setup(i => i.UpdateStockBatchAsync(
                    It.IsAny<IEnumerable<StockDeductionRequest>>(),
                    It.IsAny<string?>(),
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            Settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
            Drawer = new CashDrawerService(context);
            Sales = new SalesService(
                context,
                Inventory.Object,
                Mock.Of<IDomainEventDispatcher>(),
                Drawer,
                Settings.Object);
            Preview = new CheckoutCalculationService(Sales, Settings.Object);
        }

        public static async Task<CheckoutHarness> CreateAsync()
        {
            var context = TestDatabaseFactory.CreateSalesDbContext();
            await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
            var harness = new CheckoutHarness(context);
            await harness.Drawer.OpenSessionAsync(100000m, Rate, openingBalanceUsd: 1000m);
            return harness;
        }

        public async Task<int> Seed763SaleAsync(CancellationToken cancellationToken = default)
        {
            var sale = new Sale
            {
                Id = 701,
                Status = SaleStatus.Pending,
                AppliedRate = Rate,
                TotalUSD = 0.81m,
                Subtotal = 0.8117m,
                TotalBsS = 763m,
                SubtotalBsS = 763m,
                Items =
                {
                    new SaleItem
                    {
                        ProductId = 1001,
                        ProductName = "Producto 763",
                        Quantity = 1m,
                        DeliveredQuantity = 1m,
                        UnitPrice = 0.8117m,
                        UnitPriceBsS = 763m,
                        Subtotal = 0.8117m,
                        SubtotalBsS = 763m,
                        IsCustomPrice = true,
                        UnitCostUSD = 0.40m
                    }
                }
            };
            Context.Sales.Add(sale);
            await Context.SaveChangesAsync(cancellationToken);
            return sale.Id;
        }

        public void Dispose() => Context.Dispose();
    }

    private static CheckoutPreviewRequest PreviewRequest(decimal rate, params SalePaymentDto[] payments)
        => new() { ExchangeRate = rate, Payments = payments.ToList() };

    [Theory]
    [InlineData(757)]
    [InlineData(762)]
    public async Task ElectronicBsSPayment_ShortByAnyAmount_IsRejectedWithZeroTolerance(decimal paidBsS)
    {
        using var h = await CheckoutHarness.CreateAsync();
        int saleId = await h.Seed763SaleAsync();

        var preview = await h.Preview.CalculatePreviewAsync(
            saleId,
            PreviewRequest(Rate, new SalePaymentDto { PaymentMethodId = PosMethodId, Amount = 0m, AmountBsS = paidBsS }));

        Assert.False(preview.IsFullyPaid);
        Assert.Equal(763m - paidBsS, preview.RemainingBalanceBsS);

        await Assert.ThrowsAsync<ArgumentException>(() => h.Sales.CompleteSaleAsync(
            saleId,
            Rate,
            new[] { new PaymentInfo(PosMethodId, 0m, paidBsS, null) }));
    }

    [Fact]
    public async Task PhysicalBsSCash_ShortBySixBsS_IsRejected()
    {
        using var h = await CheckoutHarness.CreateAsync();
        int saleId = await h.Seed763SaleAsync();

        var preview = await h.Preview.CalculatePreviewAsync(
            saleId,
            PreviewRequest(Rate, new SalePaymentDto { PaymentMethodId = BsSCashMethodId, Amount = 0m, AmountBsS = 757m }));

        Assert.False(preview.IsFullyPaid);
        Assert.Equal(6m, preview.RemainingBalanceBsS);

        await Assert.ThrowsAsync<ArgumentException>(() => h.Sales.CompleteSaleAsync(
            saleId,
            Rate,
            new[] { new PaymentInfo(BsSCashMethodId, 0m, 757m, null) }));
    }

    [Theory]
    [InlineData(762.00, -1.00)]
    [InlineData(762.50, -0.50)]
    public async Task PhysicalBsSCash_WithinOneBsSTolerance_IsAcceptedAndPersistsNominalTotal(
        decimal paidBsS,
        decimal expectedRoundingAdjustment)
    {
        using var h = await CheckoutHarness.CreateAsync();
        int saleId = await h.Seed763SaleAsync();

        var preview = await h.Preview.CalculatePreviewAsync(
            saleId,
            PreviewRequest(Rate, new SalePaymentDto { PaymentMethodId = BsSCashMethodId, Amount = 0m, AmountBsS = paidBsS }));

        Assert.True(preview.IsFullyPaid);
        Assert.Equal(763m, preview.TotalBsS);
        Assert.Equal(paidBsS, preview.TotalPaidBsS);
        Assert.Equal(expectedRoundingAdjustment, preview.RoundingAdjustment);

        await h.Sales.CompleteSaleAsync(
            saleId,
            Rate,
            new[] { new PaymentInfo(BsSCashMethodId, 0m, paidBsS, null) });

        var saved = await h.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Completed, saved.Status);
        Assert.Equal(763m, saved.TotalBsS);
        Assert.Equal(763m, saved.SubtotalBsS);
        Assert.Equal(paidBsS, saved.FinalPaidAmountBsS);
        Assert.Equal(expectedRoundingAdjustment, saved.RoundingAdjustment);
    }

    [Fact]
    public async Task PhysicalUsdCash_ShortByFiveCents_IsRejected()
    {
        using var h = await CheckoutHarness.CreateAsync();
        int saleId = await h.Seed763SaleAsync();

        // Venta $0.81 / Bs.S 763. Pago físico USD $0.76 (0.05 USD corto en moneda nativa).
        var preview = await h.Preview.CalculatePreviewAsync(
            saleId,
            PreviewRequest(Rate, new SalePaymentDto { PaymentMethodId = UsdCashMethodId, Amount = 0.76m, AmountBsS = 0m }));

        Assert.False(preview.IsFullyPaid);
        Assert.Equal(0.05m, preview.RemainingBalanceUSD);

        await Assert.ThrowsAsync<ArgumentException>(() => h.Sales.CompleteSaleAsync(
            saleId,
            Rate,
            new[] { new PaymentInfo(UsdCashMethodId, 0.76m, 0m, null) }));
    }

    [Fact]
    public void UsdNativeSettlement_Rejects0806On763BsS_AndPreservesExactOneDollarSale()
    {
        // Audit 1 P2-1: 0.806 USD rounds to 0.81 USD, leaving 763.00 - 757.64 = 5.36 Bs.S unpaid.
        var shortUsdResult = CheckoutCalculationService.EvaluateCheckoutSettlement(new CheckoutSettlementRequest
        {
            TotalBsS = 763m,
            TotalUsd = 0.81m,
            ExchangeRate = Rate,
            CashBsSSettlementToleranceBsS = 1.00m,
            Payments = new[]
            {
                new CheckoutSettlementTender(
                    AmountUsd: 0.806m,
                    AmountBsS: 757.64m,
                    IsCash: true,
                    IsWallet: false,
                    IsPhysicalBsSCash: false,
                    IsUsdNative: true)
            }
        });

        Assert.True(shortUsdResult.UsedUsdSettlement);
        Assert.Equal(0m, shortUsdResult.RemainingBalanceUsd);
        Assert.Equal(5.36m, shortUsdResult.RemainingBalanceBsS);
        Assert.False(shortUsdResult.IsFullyPaid);

        var exactDollarResult = CheckoutCalculationService.EvaluateCheckoutSettlement(new CheckoutSettlementRequest
        {
            TotalBsS = 940m,
            TotalUsd = 1.00m,
            ExchangeRate = Rate,
            CashBsSSettlementToleranceBsS = 1.00m,
            Payments = new[]
            {
                new CheckoutSettlementTender(
                    AmountUsd: 1.00m,
                    AmountBsS: 940m,
                    IsCash: true,
                    IsWallet: false,
                    IsPhysicalBsSCash: false,
                    IsUsdNative: true)
            }
        });

        Assert.True(exactDollarResult.UsedUsdSettlement);
        Assert.True(exactDollarResult.IsFullyPaid);
        Assert.Equal(0m, exactDollarResult.RemainingBalanceUsd);
        Assert.Equal(0m, exactDollarResult.RemainingBalanceBsS);
    }

    [Fact]
    public async Task SplitTender_81LegsOf470BsS_CannotLiquidate763Sale()
    {
        using var h = await CheckoutHarness.CreateAsync();
        int saleId = await h.Seed763SaleAsync();

        // 81 x 4.70 = 380.70 Bs.S; la suma de conversiones USD redondeadas por pierna inflaba
        // el pago a $0.81 (el exploit histórico). Debe permanecer impago y rechazarse.
        var payments = Enumerable.Range(0, 81)
            .Select(_ => new SalePaymentDto { PaymentMethodId = PosMethodId, Amount = 0m, AmountBsS = 4.70m })
            .ToList();

        var preview = await h.Preview.CalculatePreviewAsync(saleId, new CheckoutPreviewRequest
        {
            ExchangeRate = Rate,
            Payments = payments
        });

        Assert.Equal(380.70m, preview.TotalPaidBsS);
        Assert.Equal(382.30m, preview.RemainingBalanceBsS);
        Assert.False(preview.IsFullyPaid);

        var completePayments = Enumerable.Range(0, 81)
            .Select(_ => new PaymentInfo(PosMethodId, 0m, 4.70m, null))
            .ToList();
        await Assert.ThrowsAsync<ArgumentException>(() => h.Sales.CompleteSaleAsync(saleId, Rate, completePayments));
    }

    [Fact]
    public async Task SplitTender_81DualSuppliedLegsWithUsdRoundingSkew_CannotLiquidate763Sale()
    {
        using var h = await CheckoutHarness.CreateAsync();
        int saleId = await h.Seed763SaleAsync();

        // Cada pierna declara 0.01 USD + 4.70 Bs.S (0.01 USD = 9.40 Bs.S a tasa 940): la
        // consistencia estricta normaliza al ancla local y no permite inflar cobertura.
        var payments = Enumerable.Range(0, 81)
            .Select(_ => new SalePaymentDto { PaymentMethodId = PosMethodId, Amount = 0.01m, AmountBsS = 4.70m })
            .ToList();

        var preview = await h.Preview.CalculatePreviewAsync(saleId, new CheckoutPreviewRequest
        {
            ExchangeRate = Rate,
            Payments = payments
        });

        Assert.Equal(380.70m, preview.TotalPaidBsS);
        Assert.False(preview.IsFullyPaid);

        var completePayments = Enumerable.Range(0, 81)
            .Select(_ => new PaymentInfo(PosMethodId, 0.01m, 4.70m, null))
            .ToList();
        await Assert.ThrowsAsync<ArgumentException>(() => h.Sales.CompleteSaleAsync(saleId, Rate, completePayments));
    }

    [Fact]
    public async Task OverpaidSale_DoesNotRetain47BsSOfChange_AndElectronicChangeMustBeExact()
    {
        using var h = await CheckoutHarness.CreateAsync();
        int saleId = await h.Seed763SaleAsync();

        // Pago 810 en efectivo Bs.S -> vuelto real 47.00 Bs.S (no se retiene por la vieja tolerancia).
        var preview = await h.Preview.CalculatePreviewAsync(
            saleId,
            PreviewRequest(Rate, new SalePaymentDto { PaymentMethodId = BsSCashMethodId, Amount = 0m, AmountBsS = 810m }));
        Assert.True(preview.IsFullyPaid);
        Assert.Equal(47.00m, preview.ChangeDueBsS);
        Assert.Equal(0m, preview.RoundingAdjustment);

        // Vuelto electrónico por 45.99 (1.01 corto, fuera de ChangeShortfallToleranceBsS default 1.00) debe rechazarse.
        await Assert.ThrowsAsync<ArgumentException>(() => h.Sales.CompleteSaleAsync(
            saleId,
            Rate,
            new[] { new PaymentInfo(BsSCashMethodId, 0m, 810m, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = PagoMovilMethodId, Amount = 45.99m, ReferenceNumber = "PM-12345" }
            }));
    }

    [Fact]
    public async Task PhysicalBsSChange_AllowsAtMostOneBsSRoundingShortfall()
    {
        using var h = await CheckoutHarness.CreateAsync();
        int saleId = await h.Seed763SaleAsync();

        await h.Sales.CompleteSaleAsync(
            saleId,
            Rate,
            new[] { new PaymentInfo(BsSCashMethodId, 0m, 810m, null) },
            changeLegs: new List<CheckoutChangeLegRequest>
            {
                new() { PaymentMethodId = BsSCashMethodId, Amount = 46.00m }
            });

        var saved = await h.Context.Sales.AsNoTracking().SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Completed, saved.Status);
        Assert.Equal(1.00m, saved.RoundingAdjustment);

        var changeTx = await h.Context.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.SaleId == saleId && t.Type == CashTransactionType.Expense);
        Assert.Equal(46.00m, changeTx.AmountLocal);
        Assert.True(changeTx.IsPhysicalCash);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Return cap harness (legacy 763.00 sale with 757.00 actually paid)
    // ─────────────────────────────────────────────────────────────────────────

    private sealed class ReturnCapHarness : IDisposable
    {
        private readonly SqliteConnection _salesConnection;
        public SalesDbContext SalesDb { get; }
        public InventoryDbContext InventoryDb { get; }
        public CashDrawerService Drawer { get; }
        public CustomerCreditService CreditService { get; }
        public SalesReturnService ReturnService { get; }
        public Mock<ISystemSettingsService> Settings { get; } = new();
        public Mock<IMonetaryProfileService> MonetaryProfile { get; } = new();
        public Customer Customer { get; private set; } = null!;
        public User Admin { get; private set; } = null!;
        public Product Product { get; private set; } = null!;

        public ReturnCapHarness()
        {
            (SalesDb, _salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            InventoryDb = TestDatabaseFactory.CreateInventoryDbContext("cap_inv_" + Guid.NewGuid().ToString("N"));
            InventoryDb.Database.EnsureCreated();

            var settingsStore = new Dictionary<string, string?>
            {
                ["Returns.ReturnWindowDays"] = "0",
                ["CustomerCredit.AdvanceExpirationDays"] = "0",
                ["Inventory.AllowNegativeStock"] = "False"
            };
            Settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
                .ReturnsAsync((string key) => settingsStore.GetValueOrDefault(key));
            Settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(key => key, key => settingsStore.GetValueOrDefault(key)));

            MonetaryProfile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S",
                IsConfigured = true
            });

            var today = TimeZoneHelper.GetVenezuelaDate();
            InventoryDb.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = today,
                Rate = Rate,
                UpdatedAt = DateTime.UtcNow
            });
            InventoryDb.SaveChanges();

            var inventory = new InventoryService(
                InventoryDb,
                cache: new MemoryCache(new MemoryCacheOptions()));
            Drawer = new CashDrawerService(SalesDb, MonetaryProfile.Object);
            CreditService = new CustomerCreditService(SalesDb, Drawer, inventory, Settings.Object, MonetaryProfile.Object);
            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
            ReturnService = new SalesReturnService(
                SalesDb,
                inventory,
                Drawer,
                CreditService,
                Settings.Object,
                MonetaryProfile.Object,
                todayRateProvider: rateProvider.Object);
        }

        public async Task SeedAsync(decimal quantity = 1m)
        {
            Product = new Product
            {
                SKU = "CAP-" + Guid.NewGuid().ToString("N")[..5],
                Name = "Producto Cap",
                CostPriceUSD = 0.40m,
                PriceUSD = 0.8117m,
                PriceRetailUSD = 0.8117m,
                PriceBsS = 763m,
                StockQuantity = 50m,
                IsActive = true
            };
            InventoryDb.Products.Add(Product);
            await InventoryDb.SaveChangesAsync();

            Customer = new Customer
            {
                CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
                Name = "Cliente Cap",
                Phone = "04141112233",
                IsDefault = false,
                IsActive = true,
                IsCreditEnabled = true,
                CreditLimitUSD = 500m
            };
            Admin = new User
            {
                Name = "Admin Cap",
                FullName = "Admin Cap",
                Cedula = "ADM-" + Random.Shared.Next(1000, 9999),
                PasswordHash = "x",
                Role = UserRole.Admin
            };
            SalesDb.Customers.Add(Customer);
            SalesDb.Users.Add(Admin);
            await SalesDb.SaveChangesAsync();

            var sale = new Sale
            {
                InvoiceNumber = 763,
                CustomerId = Customer.Id,
                CustomerName = Customer.Name,
                CustomerCedula = Customer.CedulaOrRif,
                CashierId = Admin.Id,
                Date = DateTime.UtcNow,
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                DeliveryStatus = SaleDeliveryStatus.Delivered,
                AppliedRate = Rate,
                Subtotal = 0.8117m,
                TotalUSD = 0.81m,
                SubtotalBsS = 763m,
                TotalBsS = 763m,
                FinalPaidAmountBsS = 757m,
                Items =
                {
                    new SaleItem
                    {
                        ProductId = Product.Id,
                        ProductName = Product.Name,
                        Quantity = quantity,
                        DeliveredQuantity = quantity,
                        UnitPrice = Math.Round(0.8117m / quantity, 4, MidpointRounding.AwayFromZero),
                        UnitPriceBsS = Math.Round(763m / quantity, 4, MidpointRounding.AwayFromZero),
                        Subtotal = 0.8117m,
                        SubtotalBsS = 763m,
                        UnitCostUSD = 0.40m,
                        UnitCostLocal = 0.40m * Rate
                    }
                },
                Payments =
                {
                    // Legacy row: 2-dp USD anchor (0.81) with real local leg 757.00 (the old
                    // formula 0.81 * 940 inflated the cap to 761.40).
                    new SalePayment
                    {
                        PaymentMethodId = 1,
                        Amount = 0.81m,
                        AmountBsS = 757m,
                        ExchangeRate = Rate,
                        CurrencyCode = "Bs.S",
                        CreatedAt = DateTime.UtcNow
                    }
                }
            };
            SalesDb.Sales.Add(sale);
            await SalesDb.SaveChangesAsync();
        }

        public async Task<Sale> GetSaleAsync() => await SalesDb.Sales
            .AsNoTracking()
            .Include(s => s.Items)
            .SingleAsync();

        public void Dispose()
        {
            SalesDb.Dispose();
            InventoryDb.Dispose();
            _salesConnection.Dispose();
        }
    }

    private static CreateSalesReturnRequest StoreCreditRequest(Sale sale, decimal qty) => new()
    {
        ResolutionType = SalesReturnResolutionType.StoreCredit,
        ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
        Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale.Items.Single().Id, GoodConditionQty = qty } }
    };

    [Fact]
    public async Task StoreCredit_PreviewAndExecute_CapCreditAtActualNetPaid757()
    {
        using var h = new ReturnCapHarness();
        await h.SeedAsync();
        var sale = await h.GetSaleAsync();
        int saleItemId = sale.Items.Single().Id;

        var preview = await h.ReturnService.PreviewReturnAsync(sale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 1m } }
        });

        Assert.Equal(763m, preview.TotalReturnedBsS);
        Assert.Equal(757m, preview.RefundableCapBsS);
        Assert.Equal(6m, preview.UnpaidSettlementShortfallBsS);
        Assert.Equal(757m, preview.AvailableCreditBsS);

        var result = await h.ReturnService.ExecuteReturnAsync(
            sale.Id,
            StoreCreditRequest(sale, 1m),
            h.Admin.Id,
            h.Admin.Id);

        Assert.Equal(763m, result.TotalReturnedBsS);
        Assert.Equal(757m, result.CreditNoteGeneratedBsS);
        Assert.Equal(757m, result.RefundableCapBsS);
        Assert.Equal(6m, result.UnpaidSettlementShortfallBsS);

        var balances = await h.CreditService.GetCustomerBalancesAsync(h.Customer.Id);
        Assert.Equal(757m, balances.BalanceLocal);
    }

    [Fact]
    public async Task CashRefund_CapsPayoutAtActualNetPaid757()
    {
        using var h = new ReturnCapHarness();
        await h.SeedAsync();
        var sale = await h.GetSaleAsync();
        int saleItemId = sale.Items.Single().Id;
        await h.Drawer.OpenSessionAsync(2000m, Rate);

        var preview = await h.ReturnService.PreviewReturnAsync(sale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 1m } }
        });

        Assert.True(preview.CanRefundMoney);
        Assert.Equal(757m, preview.EligibleCashRefundBsS);
        Assert.Equal(0.8053m, preview.EligibleCashRefundUsd);
        Assert.Equal(757m, preview.RefundableCapBsS);
        Assert.Equal(6m, preview.UnpaidSettlementShortfallBsS);

        var result = await h.ReturnService.ExecuteReturnAsync(
            sale.Id,
            new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                RefundPayoutMethodId = 1,
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 1m } }
            },
            h.Admin.Id,
            h.Admin.Id);

        Assert.Equal(763m, result.TotalReturnedBsS);
        Assert.Equal(757m, result.CashRefundedBsS);
        Assert.Equal(757m, result.RefundedLocal);
        Assert.Equal(0.8053m, result.CashRefundedUsd);
        Assert.Equal(757m, result.RefundableCapBsS);
        Assert.Equal(6m, result.UnpaidSettlementShortfallBsS);

        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.Id == result.CashTransactionId!.Value);
        Assert.Equal(CashTransactionSource.CreditRefund, cashTx.Source);
        Assert.Equal(757m, cashTx.AmountLocal);
    }

    [Fact]
    public async Task MultiplePartialStoreCredits_NeverExceedCumulativeNetPaid757()
    {
        using var h = new ReturnCapHarness();
        await h.SeedAsync(quantity: 3m);
        var sale = await h.GetSaleAsync();
        int saleItemId = sale.Items.Single().Id;

        CreateSalesReturnRequest OneUnit() => new()
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 1m } }
        };

        var first = await h.ReturnService.ExecuteReturnAsync(sale.Id, OneUnit(), h.Admin.Id, h.Admin.Id);
        var second = await h.ReturnService.ExecuteReturnAsync(sale.Id, OneUnit(), h.Admin.Id, h.Admin.Id);
        var third = await h.ReturnService.ExecuteReturnAsync(sale.Id, OneUnit(), h.Admin.Id, h.Admin.Id);

        Assert.Equal(763m, first.TotalReturnedBsS + second.TotalReturnedBsS + third.TotalReturnedBsS);
        Assert.Equal(254.33m, first.CreditNoteGeneratedBsS);
        Assert.Equal(254.33m, second.CreditNoteGeneratedBsS);
        Assert.Equal(248.34m, third.CreditNoteGeneratedBsS);
        Assert.Equal(757m, first.CreditNoteGeneratedBsS + second.CreditNoteGeneratedBsS + third.CreditNoteGeneratedBsS);
        Assert.Equal(6m, third.UnpaidSettlementShortfallBsS);

        var balances = await h.CreditService.GetCustomerBalancesAsync(h.Customer.Id);
        Assert.Equal(757m, balances.BalanceLocal);
    }

    [Fact]
    public async Task MerchandiseExchange_CapsAppliedCreditAt757_AndRejects47UnpaidDifference()
    {
        using var h = new ReturnCapHarness();
        await h.SeedAsync();
        var sale = await h.GetSaleAsync();
        int saleItemId = sale.Items.Single().Id;

        CreateSalesReturnRequest ExchangeRequest(decimal cartLocal) => new()
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 1m } },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items =
                {
                    new ReturnExchangeCartItemRequest
                    {
                        ProductId = h.Product.Id,
                        Quantity = 1m,
                        IsCustomPrice = true,
                        CustomUnitPriceUsd = Math.Round(cartLocal / Rate, 4, MidpointRounding.AwayFromZero),
                        CustomUnitPriceLocal = cartLocal
                    }
                }
            }
        };

        // Cart 804 vs credit capped at 757 -> 47.00 Bs.S diff; no payment -> rejected (old
        // 0.05 USD * 940 tolerance would have swallowed the 47.00 shortfall).
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                ExchangeRequest(804m),
                h.Admin.Id,
                h.Admin.Id,
                isPriceOverrideAuthorized: true));
        Assert.Contains("insuficiente", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await h.SalesDb.SalesReturns.AsNoTracking().CountAsync());

        // Cart 757: applied credit capped at 757 exactly; nominal return stays 763.
        var result = await h.ReturnService.ExecuteReturnAsync(
            sale.Id,
            ExchangeRequest(757m),
            h.Admin.Id,
            h.Admin.Id,
            isPriceOverrideAuthorized: true);

        Assert.Equal(763m, result.TotalReturnedBsS);
        Assert.Equal(757m, result.ExchangeTotalBsS!.Value);
        Assert.Equal(757m, result.RefundableCapBsS);
        Assert.Equal(6m, result.UnpaidSettlementShortfallBsS);

        var persistedReturn = await h.SalesDb.SalesReturns.AsNoTracking().SingleAsync(r => r.Id == result.Id);
        Assert.Equal(757m, persistedReturn.ExchangeAppliedBsS);
        Assert.Equal(0m, persistedReturn.CreditNoteGeneratedBsS);
        Assert.Equal(763m, persistedReturn.TotalReturnedBsS);

        var exchangeOrder = await h.SalesDb.Sales.AsNoTracking().SingleAsync(s => s.Id == result.ExchangeOrderId!.Value);
        Assert.Equal(757m, exchangeOrder.TotalBsS);
        Assert.Equal(0m, exchangeOrder.RoundingAdjustment);
    }
}
