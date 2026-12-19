using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Constants;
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
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Wave 4 (#9): per-method physical cash validation on the four remaining cash-out paths.
/// Method A holds 1000 and Method B holds 0 in the same currency; withdrawing from Method B
/// must be rejected instead of driving Method B negative, while legacy sessions without
/// per-method balance rows keep falling back to the currency aggregate.
/// </summary>
public sealed class Wave4PerMethodCashOutSiblingTests
{
    private const decimal Rate = 50m;
    private const int LocalMethodId = 2;
    private const int SecondLocalCashMethodId = 9;

    private static Mock<IMonetaryProfileService> CreateDualUsdVesProfileMock()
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

    private static Mock<ISystemSettingsService> CreateSettingsMock()
    {
        var store = new Dictionary<string, string?>
        {
            [SettingKeys.Returns.ReturnWindowDays] = "0",
            [SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0",
            [SettingKeys.AllowNegativeStock] = "False",
            [SettingKeys.Pricing.DefaultCashBsRoundingRule] = "ExactMath",
            [SettingKeys.CashAdvanceTransferCommissionPct] = "10",
            [SettingKeys.CashAdvanceCashCommissionPct] = "10"
        };
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string key) => store.GetValueOrDefault(key));
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                keys.Distinct().ToDictionary(key => key, key => store.GetValueOrDefault(key)));
        settings.Setup(s => s.SetSettingAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string>((key, value) => store[key] = value)
            .Returns(Task.CompletedTask);
        return settings;
    }

    private static Mock<IInventoryService> CreateInventoryRateMock()
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
        return inventory;
    }

    private static async Task AddSecondLocalCashMethodAsync(SalesDbContext db)
    {
        db.PaymentMethods.Add(new PaymentMethod
        {
            Id = SecondLocalCashMethodId,
            Name = "Efectivo Bs.S Caja 2",
            IsCash = true,
            AllowsRefundPayout = true,
            RequiresReference = false,
            IsActive = true,
            IsDeleted = false,
            Currency = "Bs.S",
            DisplayOrder = SecondLocalCashMethodId
        });
        await db.SaveChangesAsync();
    }

    private static Task<CashDrawerSessionResponseDto> OpenSessionWithSplitAsync(
        CashDrawerService drawer,
        decimal methodABalance,
        int methodAId = LocalMethodId,
        int methodBId = SecondLocalCashMethodId)
        => drawer.OpenSessionAsync(
            openingBalanceLocal: methodABalance,
            currentExchangeRate: Rate,
            openingBalanceUsd: 0m,
            requestedMethodBalances: new List<OpenSessionMethodBalanceRequest>
            {
                new() { PaymentMethodId = methodAId, OpeningAmount = methodABalance },
                new() { PaymentMethodId = methodBId, OpeningAmount = 0m }
            });

    // ------------------------------------------------------------------
    // 1. VoidAdvanceAsync: chosen cash method B has 0; the prior shift received the advance.
    // ------------------------------------------------------------------

    [Fact]
    public async Task VoidAdvanceAsync_ChosenMethodWithoutBalance_IsRejectedWithoutNegativeMethodBalance()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("wave4_void_advance_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);
        await AddSecondLocalCashMethodAsync(db);

        var profile = CreateDualUsdVesProfileMock();
        var settings = CreateSettingsMock();
        var inventory = CreateInventoryRateMock();
        var drawer = new CashDrawerService(db, profile.Object);
        var credit = new CustomerCreditService(db, drawer, inventory.Object, settings.Object, profile.Object);

        var customer = new Customer
        {
            CedulaOrRif = "V-21111222",
            Name = "Cliente Anticipo Wave4",
            Phone = "0414",
            IsDefault = false,
            IsActive = true
        };
        var admin = new User
        {
            Name = "Admin Wave4",
            FullName = "Admin Wave4",
            Cedula = "ADM-W4-1",
            PasswordHash = "x",
            Role = UserRole.Admin
        };
        db.Customers.Add(customer);
        db.Users.Add(admin);
        await db.SaveChangesAsync();

        // Prior shift: the advance entered through method B (9), then the drawer closed.
        var priorSession = await drawer.OpenSessionAsync(
            openingBalanceLocal: 0m,
            currentExchangeRate: Rate,
            openingBalanceUsd: 0m,
            requestedMethodBalances: new List<OpenSessionMethodBalanceRequest>
            {
                new() { PaymentMethodId = LocalMethodId, OpeningAmount = 0m },
                new() { PaymentMethodId = SecondLocalCashMethodId, OpeningAmount = 0m }
            });
        var advance = await credit.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = SecondLocalCashMethodId,
            Amount = 100m
        }, admin.Id);
        db.DailyClosures.Add(new DailyClosure
        {
            SessionId = priorSession.Id,
            ClosureDate = DateTime.UtcNow,
            ExchangeRate = Rate
        });
        await db.SaveChangesAsync();
        await drawer.CloseSessionAsync(actualClosingBalanceLocal: 100m, currentExchangeRate: Rate, actualClosingBalanceUsd: 0m);

        // Current shift: method A (2) = 1000, method B (9) = 0.
        var session = await OpenSessionWithSplitAsync(drawer, methodABalance: 1000m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credit.VoidAdvanceAsync(advance.Lot.Id, new VoidCustomerAdvanceRequest { Reason = "Error de captura" }, admin.Id));

        Assert.Contains("insuficiente", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("isponible", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("anular el anticipo", ex.Message, StringComparison.OrdinalIgnoreCase);

        var balances = await drawer.GetPhysicalMethodBalancesAsync(session.Id);
        Assert.Equal(1000m, balances.Single(balance => balance.PaymentMethodId == LocalMethodId).CurrentBalance);
        Assert.Equal(0m, balances.Single(balance => balance.PaymentMethodId == SecondLocalCashMethodId).CurrentBalance);
        Assert.False(await db.CashTransactions.AsNoTracking().AnyAsync(tx =>
            tx.SessionId == session.Id && tx.Source == CashTransactionSource.CustomerAdvanceVoid));
        var persistedLot = await db.CustomerCreditLots.AsNoTracking().SingleAsync(lot => lot.Id == advance.Lot.Id);
        Assert.Equal(CustomerCreditLotStatus.Active, persistedLot.Status);
        Assert.Equal(100m, persistedLot.RemainingAmount);
    }

    // ------------------------------------------------------------------
    // 2. SalesReturnService.CreateRefundPayoutAsync: explicit physical method B has 0.
    // ------------------------------------------------------------------

    private sealed class ReturnRefundHarness : IDisposable
    {
        private readonly SqliteConnection _salesConnection;

        public SalesDbContext SalesDb { get; }
        public InventoryDbContext InventoryDb { get; }
        public CashDrawerService Drawer { get; }
        public SalesReturnService ReturnService { get; }
        public Mock<ISystemSettingsService> Settings { get; } = new();
        public Mock<IMonetaryProfileService> MonetaryProfile { get; } = new();
        private readonly Dictionary<string, string?> _settingsStore = new();

        public ReturnRefundHarness()
        {
            (SalesDb, _salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            InventoryDb = TestDatabaseFactory.CreateInventoryDbContext("wave4_returns_inv_" + Guid.NewGuid().ToString("N"));
            InventoryDb.Database.EnsureCreated();

            _settingsStore[SettingKeys.Returns.ReturnWindowDays] = "0";
            _settingsStore[SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0";
            _settingsStore[SettingKeys.AllowNegativeStock] = "False";
            _settingsStore[SettingKeys.Pricing.DefaultCashBsRoundingRule] = "ExactMath";

            Settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
                .ReturnsAsync((string key) => _settingsStore.GetValueOrDefault(key));
            Settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(key => key, key => _settingsStore.GetValueOrDefault(key)));
            Settings.Setup(s => s.SetSettingAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string>((key, value) => _settingsStore[key] = value)
                .Returns(Task.CompletedTask);

            MonetaryProfile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
                new MonetaryProfileDto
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

            var inventoryService = new InventoryService(
                InventoryDb,
                cache: new MemoryCache(new MemoryCacheOptions()));
            Drawer = new CashDrawerService(SalesDb, MonetaryProfile.Object);
            var creditService = new CustomerCreditService(SalesDb, Drawer, inventoryService, Settings.Object, MonetaryProfile.Object);

            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

            ReturnService = new SalesReturnService(
                SalesDb,
                inventoryService,
                Drawer,
                creditService,
                Settings.Object,
                MonetaryProfile.Object,
                todayRateProvider: rateProvider.Object);
        }

        public async Task<(Sale Sale, User Admin)> SeedFullyPaidCreditSaleAsync()
        {
            var product = new Product
            {
                SKU = "W4-" + Guid.NewGuid().ToString("N")[..5],
                Name = "Producto Wave4 Reembolso",
                CostPriceUSD = 6m,
                PriceUSD = 10m,
                PriceRetailUSD = 10m,
                PriceBsS = 10m * Rate,
                StockQuantity = 10m,
                IsActive = true
            };
            InventoryDb.Products.Add(product);
            await InventoryDb.SaveChangesAsync();

            var customer = new Customer
            {
                CedulaOrRif = "V-21111333",
                Name = "Cliente Wave4 Reembolso",
                Phone = "04141112233",
                IsCreditEnabled = true,
                CreditLimitUSD = 500m,
                IsActive = true
            };
            var admin = new User
            {
                Name = "Admin Wave4 Return",
                FullName = "Admin Wave4 Return",
                Cedula = "ADM-W4-2",
                PasswordHash = "x",
                Role = UserRole.Admin,
                IsActive = true
            };
            SalesDb.Customers.Add(customer);
            SalesDb.Users.Add(admin);
            await SalesDb.SaveChangesAsync();

            var sale = new Sale
            {
                InvoiceNumber = await SalesDb.Sales.CountAsync() + 900,
                CustomerId = customer.Id,
                CustomerName = customer.Name,
                CustomerCedula = customer.CedulaOrRif,
                CashierId = admin.Id,
                Date = DateTime.UtcNow,
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                DeliveryStatus = SaleDeliveryStatus.Delivered,
                AppliedRate = Rate,
                Subtotal = 30m,
                TotalUSD = 30m,
                SubtotalBsS = 1500m,
                TotalBsS = 1500m,
                FinalPaidAmountBsS = 0m,
                Items =
                {
                    new SaleItem
                    {
                        ProductId = product.Id,
                        ProductName = product.Name,
                        Quantity = 3m,
                        DeliveredQuantity = 3m,
                        UnitPrice = 10m,
                        UnitPriceBsS = 500m,
                        Subtotal = 30m,
                        SubtotalBsS = 1500m,
                        UnitCostUSD = 6m,
                        UnitCostLocal = 300m
                    }
                }
            };
            SalesDb.Sales.Add(sale);
            await SalesDb.SaveChangesAsync();

            var receivable = new Receivable
            {
                SaleId = sale.Id,
                CustomerId = customer.Id,
                OriginalUSD = 30m,
                BalanceUSD = 0m,
                OriginalBsS = 1500m,
                HistoricalRate = Rate,
                IssuedAtUtc = DateTime.UtcNow.AddDays(-2),
                DueDateUtc = DateTime.UtcNow.AddDays(28),
                Status = ReceivableStatus.Parcial
            };
            SalesDb.Receivables.Add(receivable);
            await SalesDb.SaveChangesAsync();

            var payment = new ReceivablePayment
            {
                CustomerId = customer.Id,
                AmountUSD = 30m,
                AmountBsS = 30m * Rate,
                PaymentRate = Rate,
                PaymentMethodId = 1,
                ReceivedAtUtc = DateTime.UtcNow.AddDays(-1),
                ReceivedByUserId = admin.Id,
                IsVoided = false
            };
            SalesDb.ReceivablePayments.Add(payment);
            await SalesDb.SaveChangesAsync();
            SalesDb.CreditPaymentAllocations.Add(new CreditPaymentAllocation
            {
                ReceivablePaymentId = payment.Id,
                ReceivableId = receivable.Id,
                AmountUSD = 30m,
                AmountBsS = 30m * Rate,
                FxDifferenceBsS = 0m
            });
            await SalesDb.SaveChangesAsync();

            return (sale, admin);
        }

        public void Dispose()
        {
            SalesDb.Dispose();
            InventoryDb.Dispose();
            _salesConnection.Dispose();
        }
    }

    [Fact]
    public async Task ExecuteReturnAsync_CashRefundFromChosenMethodWithoutBalance_IsRejectedWithoutNegativeMethodBalance()
    {
        using var h = new ReturnRefundHarness();
        await AddSecondLocalCashMethodAsync(h.SalesDb);
        var (sale, admin) = await h.SeedFullyPaidCreditSaleAsync();
        // SQLite seed: method 1 is the local cash method; method 9 is method B with 0.
        var session = await OpenSessionWithSplitAsync(h.Drawer, methodABalance: 1000m, methodAId: 1);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                new CreateSalesReturnRequest
                {
                    ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                    ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                    RefundPayoutMethodId = SecondLocalCashMethodId,
                    Items =
                    {
                        new SalesReturnLineRequest
                        {
                            OriginalOrderItemId = sale.Items.Single().Id,
                            GoodConditionQty = 2m
                        }
                    }
                },
                admin.Id,
                admin.Id));

        Assert.Contains("insuficiente", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain("isponible", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reembolsar la devolución", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(tx => tx.Source == CashTransactionSource.CreditRefund));

        var balances = await h.Drawer.GetPhysicalMethodBalancesAsync(session.Id);
        Assert.Equal(1000m, balances.Single(balance => balance.PaymentMethodId == 1).CurrentBalance);
        Assert.Equal(0m, balances.Single(balance => balance.PaymentMethodId == SecondLocalCashMethodId).CurrentBalance);
    }

    // ------------------------------------------------------------------
    // 3. CashDrawerService manual cash-out expense branch.
    // ------------------------------------------------------------------

    [Fact]
    public async Task AddTransactionAsync_ManualCashOutExpenseFromChosenMethodWithoutBalance_IsRejectedWithoutNegativeMethodBalance()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("wave4_drawer_cashout_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);
        await AddSecondLocalCashMethodAsync(db);

        var profile = CreateDualUsdVesProfileMock();
        var drawer = new CashDrawerService(db, profile.Object);
        var session = await OpenSessionWithSplitAsync(drawer, methodABalance: 1000m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            drawer.AddTransactionAsync(
                sessionId: session.Id,
                type: CashTransactionType.Expense,
                source: CashTransactionSource.CashOut,
                amountLocal: 100m,
                amountUsd: 2m,
                exchangeRate: Rate,
                description: "Egreso desde método sin saldo",
                paymentMethodId: SecondLocalCashMethodId));

        Assert.Equal("Saldo de efectivo en caja insuficiente para realizar el egreso.", ex.Message);
        Assert.False(await db.CashTransactions.AsNoTracking().AnyAsync(tx => tx.Description == "Egreso desde método sin saldo"));

        var balances = await drawer.GetPhysicalMethodBalancesAsync(session.Id);
        Assert.Equal(1000m, balances.Single(balance => balance.PaymentMethodId == LocalMethodId).CurrentBalance);
        Assert.Equal(0m, balances.Single(balance => balance.PaymentMethodId == SecondLocalCashMethodId).CurrentBalance);

        // Cash-out from the funded method still succeeds.
        var accepted = await drawer.AddTransactionAsync(
            sessionId: session.Id,
            type: CashTransactionType.Expense,
            source: CashTransactionSource.CashOut,
            amountLocal: 100m,
            amountUsd: 2m,
            exchangeRate: Rate,
            description: "Egreso desde método con saldo",
            paymentMethodId: LocalMethodId);

        Assert.Equal(LocalMethodId, accepted.PaymentMethodId);
        var after = await drawer.GetPhysicalMethodBalancesAsync(session.Id);
        Assert.Equal(900m, after.Single(balance => balance.PaymentMethodId == LocalMethodId).CurrentBalance);
        Assert.Equal(0m, after.Single(balance => balance.PaymentMethodId == SecondLocalCashMethodId).CurrentBalance);
    }

    [Fact]
    public async Task AddTransactionAsync_LegacySessionWithoutMethodRows_FallsBackToAggregateBalance()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("wave4_drawer_legacy_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);
        var legacySession = new CashDrawerSession
        {
            OpenedAt = DateTime.UtcNow,
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = 1000m,
            OpeningBalanceUsd = 0m,
            OpeningExchangeRate = Rate
        };
        db.CashDrawerSessions.Add(legacySession);
        await db.SaveChangesAsync();

        var profile = CreateDualUsdVesProfileMock();
        var drawer = new CashDrawerService(db, profile.Object);
        Assert.Empty(await drawer.GetPhysicalMethodBalancesAsync(legacySession.Id));

        var accepted = await drawer.AddTransactionAsync(
            sessionId: legacySession.Id,
            type: CashTransactionType.Expense,
            source: CashTransactionSource.CashOut,
            amountLocal: 100m,
            amountUsd: 2m,
            exchangeRate: Rate,
            description: "Egreso legacy",
            paymentMethodId: LocalMethodId);

        Assert.Equal(100m, accepted.AmountLocal);
        Assert.Equal(LocalMethodId, accepted.PaymentMethodId);
        Assert.Equal(900m, await drawer.GetPhysicalBalanceAsync(legacySession.Id, PettyCashCurrency.BsS));
    }

    // ------------------------------------------------------------------
    // 4. SalesService.VoidCreditPaymentAsync: the reversed cash payment came from method B,
    //    whose balance is 0 after the received cash was withdrawn, while method A still has 1000.
    // ------------------------------------------------------------------

    private static async Task<(User Admin, Receivable Receivable, ReceivablePayment Payment)> SeedCreditPaymentWithCashAsync(
        SalesDbContext db,
        int sessionId,
        bool drainChosenMethod)
    {
        var customer = new Customer
        {
            CedulaOrRif = "V-21111444",
            Name = "Cliente Wave4 CxC",
            Phone = "04141112233",
            IsActive = true,
            IsCreditEnabled = true,
            CreditLimitUSD = 500m,
            CreditGraceDays = 0
        };
        var admin = new User
        {
            Name = "Admin Wave4 CxC",
            FullName = "Admin Wave4 CxC",
            Cedula = "ADM-W4-3",
            PasswordHash = "x",
            Role = UserRole.Admin,
            IsActive = true
        };
        db.Customers.Add(customer);
        db.Users.Add(admin);
        await db.SaveChangesAsync();

        var sale = new Sale
        {
            InvoiceNumber = await db.Sales.CountAsync() + 900,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CustomerCedula = customer.CedulaOrRif,
            CashierId = admin.Id,
            Date = DateTime.UtcNow.AddDays(-1),
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            DeliveryStatus = SaleDeliveryStatus.Delivered,
            AppliedRate = Rate,
            Subtotal = 20m,
            TotalUSD = 20m,
            SubtotalBsS = 1000m,
            TotalBsS = 1000m,
            FinalPaidAmountBsS = 0m
        };
        db.Sales.Add(sale);
        await db.SaveChangesAsync();

        var receivable = new Receivable
        {
            SaleId = sale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 10m,
            OriginalBsS = 1000m,
            HistoricalRate = Rate,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-1),
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Parcial
        };
        db.Receivables.Add(receivable);
        await db.SaveChangesAsync();

        var incomeTx = new CashTransaction
        {
            SessionId = sessionId,
            Type = CashTransactionType.Income,
            Source = CashTransactionSource.CreditPayment,
            AmountUsd = 10m,
            AmountLocal = 500m,
            ExchangeRate = Rate,
            IsPhysicalCash = true,
            CurrencyCode = "Bs.S",
            PaymentMethodId = SecondLocalCashMethodId,
            TransactionTime = DateTime.UtcNow.AddHours(-2),
            Description = "Abono efectivo CxC Wave4"
        };
        db.CashTransactions.Add(incomeTx);
        await db.SaveChangesAsync();

        var payment = new ReceivablePayment
        {
            CustomerId = customer.Id,
            PaymentMethodId = SecondLocalCashMethodId,
            CashTransactionId = incomeTx.Id,
            AmountUSD = 10m,
            AmountBsS = 500m,
            PaymentRate = Rate,
            ReceivedAtUtc = DateTime.UtcNow.AddHours(-2),
            IsVoided = false
        };
        db.ReceivablePayments.Add(payment);
        await db.SaveChangesAsync();

        db.CreditPaymentAllocations.Add(new CreditPaymentAllocation
        {
            ReceivablePaymentId = payment.Id,
            ReceivableId = receivable.Id,
            AmountUSD = 10m,
            AmountBsS = 500m
        });

        if (drainChosenMethod)
        {
            db.CashTransactions.Add(new CashTransaction
            {
                SessionId = sessionId,
                Type = CashTransactionType.Expense,
                Source = CashTransactionSource.CashOut,
                AmountUsd = 10m,
                AmountLocal = 500m,
                ExchangeRate = Rate,
                IsPhysicalCash = true,
                CurrencyCode = "Bs.S",
                PaymentMethodId = SecondLocalCashMethodId,
                TransactionTime = DateTime.UtcNow.AddHours(-1),
                Description = "Retiro del efectivo recibido en el método B"
            });
        }

        await db.SaveChangesAsync();
        return (admin, receivable, payment);
    }

    [Fact]
    public async Task VoidCreditPaymentAsync_ChosenMethodWithoutBalance_IsRejectedWithoutNegativeMethodBalance()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("wave4_void_cxc_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);
        await AddSecondLocalCashMethodAsync(db);

        var profile = CreateDualUsdVesProfileMock();
        var drawer = new CashDrawerService(db, profile.Object);
        var session = await OpenSessionWithSplitAsync(drawer, methodABalance: 1000m);
        var (admin, _, payment) = await SeedCreditPaymentWithCashAsync(db, session.Id, drainChosenMethod: true);

        var balancesBefore = await drawer.GetPhysicalMethodBalancesAsync(session.Id);
        Assert.Equal(1000m, balancesBefore.Single(balance => balance.PaymentMethodId == LocalMethodId).CurrentBalance);
        Assert.Equal(0m, balancesBefore.Single(balance => balance.PaymentMethodId == SecondLocalCashMethodId).CurrentBalance);

        var sales = new SalesService(
            db,
            CreateInventoryRateMock().Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            CreateSettingsMock().Object,
            creditService: new CreditService(db),
            monetaryProfileService: profile.Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sales.VoidCreditPaymentAsync(payment.Id, "Intento sobre método sin saldo", admin.Id));

        Assert.Equal($"Saldo físico insuficiente en caja (Bs.S) para anular el abono CxC #{payment.Id}.", ex.Message);

        var persistedPayment = await db.ReceivablePayments.AsNoTracking().SingleAsync(candidate => candidate.Id == payment.Id);
        Assert.False(persistedPayment.IsVoided);
        Assert.False(await db.CashTransactions.AsNoTracking().AnyAsync(tx => tx.Source == CashTransactionSource.CreditRefund));

        var balancesAfter = await drawer.GetPhysicalMethodBalancesAsync(session.Id);
        Assert.Equal(1000m, balancesAfter.Single(balance => balance.PaymentMethodId == LocalMethodId).CurrentBalance);
        Assert.Equal(0m, balancesAfter.Single(balance => balance.PaymentMethodId == SecondLocalCashMethodId).CurrentBalance);
    }

    [Fact]
    public async Task VoidCreditPaymentAsync_LegacySessionWithoutMethodRows_FallsBackToAggregateBalance()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("wave4_void_cxc_legacy_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);
        await AddSecondLocalCashMethodAsync(db);

        var legacySession = new CashDrawerSession
        {
            OpenedAt = DateTime.UtcNow,
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = 1000m,
            OpeningBalanceUsd = 0m,
            OpeningExchangeRate = Rate
        };
        db.CashDrawerSessions.Add(legacySession);
        await db.SaveChangesAsync();

        var profile = CreateDualUsdVesProfileMock();
        var drawer = new CashDrawerService(db, profile.Object);
        var (admin, receivable, payment) = await SeedCreditPaymentWithCashAsync(db, legacySession.Id, drainChosenMethod: false);
        Assert.Empty(await drawer.GetPhysicalMethodBalancesAsync(legacySession.Id));

        var sales = new SalesService(
            db,
            CreateInventoryRateMock().Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            CreateSettingsMock().Object,
            creditService: new CreditService(db),
            monetaryProfileService: profile.Object);

        await sales.VoidCreditPaymentAsync(payment.Id, "Anulación legacy sin filas por método", admin.Id);

        var persistedPayment = await db.ReceivablePayments.AsNoTracking().SingleAsync(candidate => candidate.Id == payment.Id);
        Assert.True(persistedPayment.IsVoided);
        var persistedReceivable = await db.Receivables.AsNoTracking().SingleAsync(candidate => candidate.Id == receivable.Id);
        Assert.Equal(20m, persistedReceivable.BalanceUSD);
        Assert.True(await db.CashTransactions.AsNoTracking().AnyAsync(tx =>
            tx.SessionId == legacySession.Id && tx.Source == CashTransactionSource.CreditRefund));
    }
}
