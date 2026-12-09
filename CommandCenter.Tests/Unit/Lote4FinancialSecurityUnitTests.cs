using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Services;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Core.Events;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 4: pruebas unitarias para cierre de exploits de caja (vuelto desde tarjeta/billetera),
/// devolución legacy de crédito, fugas de Arqueo Ciego, bypass de Manager en Caja Chica,
/// validación estricta de pagos en Cambio de Mercancía y fail-closed/anclaje estricto BCV.
/// </summary>
public sealed class Lote4FinancialSecurityUnitTests
{
    private const decimal Rate = 50m;

    private sealed class FinancialHarness : IDisposable
    {
        private readonly SqliteConnection _salesConnection;
        public SalesDbContext SalesDb { get; }
        public InventoryDbContext InventoryDb { get; }
        public InventoryService InventoryService { get; }
        public CashDrawerService Drawer { get; }
        public CustomerCreditService CreditService { get; }
        public SalesService SalesService { get; }
        public SalesReturnService ReturnService { get; }
        public DailyClosureService DailyClosureService { get; }
        public Mock<ISystemSettingsService> Settings { get; } = new();
        public Mock<IMonetaryProfileService> MonetaryProfile { get; } = new();
        private readonly Dictionary<string, string?> _settingsStore = new();

        public FinancialHarness(MonetaryProfileDto? profile = null, bool exactCashMath = true)
        {
            (SalesDb, _salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            InventoryDb = TestDatabaseFactory.CreateInventoryDbContext("inv_lote4_" + Guid.NewGuid().ToString("N"));
            InventoryDb.Database.EnsureCreated();

            _settingsStore[SettingKeys.Returns.ReturnWindowDays] = "0";
            _settingsStore[SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0";
            _settingsStore[SettingKeys.AllowNegativeStock] = "False";
            _settingsStore[SettingKeys.Pricing.DefaultCashBsRoundingRule] = exactCashMath ? "ExactMath" : "VesCashFriendlyInteger";

            Settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
                .ReturnsAsync((string k) => _settingsStore.GetValueOrDefault(k));
            Settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(k => k, k => _settingsStore.GetValueOrDefault(k)));
            Settings.Setup(s => s.SetSettingAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string>((k, v) => _settingsStore[k] = v)
                .Returns(Task.CompletedTask);

            var resolvedProfile = profile ?? new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S",
                IsConfigured = true
            };
            MonetaryProfile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(resolvedProfile);

            var today = TimeZoneHelper.GetVenezuelaDate();
            InventoryDb.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = today,
                Rate = Rate,
                UpdatedAt = DateTime.UtcNow
            });
            InventoryDb.SaveChanges();

            TestDatabaseFactory.SeedStandardSalesDataAsync(SalesDb).GetAwaiter().GetResult();
            var canonicalMethods = new (int Id, string Name, bool IsCash, string Currency, int Order)[]
            {
                (1, "Efectivo USD", true, "USD", 1),
                (2, "Efectivo Bs.S", true, "Bs.S", 2),
                (3, "Punto de Venta", false, "Bs.S", 3),
                (4, "Pago Móvil", false, "Bs.S", 4),
                (99, "Efectivo COP", true, "COP", 99)
            };
            foreach (var (id, name, isCash, currency, order) in canonicalMethods)
            {
                var existing = SalesDb.PaymentMethods.FirstOrDefault(m => m.Id == id);
                if (existing is null)
                {
                    SalesDb.PaymentMethods.Add(new PaymentMethod
                    {
                        Id = id,
                        Name = name,
                        IsCash = isCash,
                        IsActive = true,
                        IsDeleted = false,
                        Currency = currency,
                        DisplayOrder = order
                    });
                }
                else
                {
                    existing.Name = name;
                    existing.IsCash = isCash;
                    existing.IsActive = true;
                    existing.IsDeleted = false;
                    existing.Currency = currency;
                    existing.DisplayOrder = order;
                }
            }
            SalesDb.SaveChanges();

            InventoryService = new InventoryService(
                InventoryDb,
                cache: new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));

            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

            Drawer = new CashDrawerService(SalesDb, MonetaryProfile.Object);
            CreditService = new CustomerCreditService(SalesDb, Drawer, InventoryService, Settings.Object, MonetaryProfile.Object);

            SalesService = new SalesService(
                SalesDb,
                InventoryService,
                Mock.Of<IDomainEventDispatcher>(),
                Drawer,
                Settings.Object,
                customerCreditService: CreditService,
                creditService: new CreditService(SalesDb),
                monetaryProfileService: MonetaryProfile.Object);

            ReturnService = new SalesReturnService(
                SalesDb,
                InventoryService,
                Drawer,
                CreditService,
                Settings.Object,
                MonetaryProfile.Object,
                todayRateProvider: rateProvider.Object);

            DailyClosureService = new DailyClosureService(
                SalesDb,
                rateProvider.Object,
                Drawer,
                Settings.Object,
                MonetaryProfile.Object);
        }

        public void SetSetting(string key, string? value) => _settingsStore[key] = value;

        public async Task<(Product Prod1, Product Prod2, Customer Customer, User Admin, User Manager, User Cashier)> SeedCoreEntitiesAsync()
        {
            var prod1 = new Product
            {
                SKU = "SKU-10",
                Name = "Harina PAN",
                CostPriceUSD = 6m,
                PriceUSD = 10m,
                PriceRetailUSD = 10m,
                PriceBsS = 500m,
                StockQuantity = 20m,
                IsActive = true
            };
            var prod2 = new Product
            {
                SKU = "SKU-20",
                Name = "Queso Blanco",
                CostPriceUSD = 15m,
                PriceUSD = 25m,
                PriceRetailUSD = 25m,
                PriceBsS = 1250m,
                StockQuantity = 20m,
                IsActive = true
            };
            InventoryDb.Products.AddRange(prod1, prod2);
            await InventoryDb.SaveChangesAsync();

            var customer = new Customer
            {
                CedulaOrRif = "V-12345678",
                Name = "Maria Cliente",
                Phone = "04141234567",
                IsDefault = false,
                IsActive = true,
                IsCreditEnabled = true,
                CreditLimitUSD = 500m
            };
            var admin = new User { Name = "admin", FullName = "Admin Test", Cedula = "V-1", PasswordHash = "x", Role = UserRole.Admin, IsActive = true };
            var manager = new User { Name = "manager", FullName = "Manager Test", Cedula = "V-2", PasswordHash = "x", Role = UserRole.Manager, IsActive = true };
            var cashier = new User { Name = "cashier", FullName = "Cashier Test", Cedula = "V-3", PasswordHash = "x", Role = UserRole.Cashier, IsActive = true };

            SalesDb.Customers.Add(customer);
            SalesDb.Users.AddRange(admin, manager, cashier);
            await SalesDb.SaveChangesAsync();

            return (prod1, prod2, customer, admin, manager, cashier);
        }

        public async Task<Sale> SeedCompletedSaleAsync(Customer customer, User actor, Product product, decimal qty = 2m, bool isCredit = false)
        {
            decimal totalUsd = PricingCalculator.RoundToDigital(qty * product.PriceUSD);
            decimal totalBsS = PricingCalculator.ToBsS(totalUsd, Rate);
            var sale = new Sale
            {
                InvoiceNumber = await SalesDb.Sales.CountAsync() + 500,
                CustomerId = customer.Id,
                CustomerName = customer.Name,
                CustomerCedula = customer.CedulaOrRif,
                CashierId = actor.Id,
                Date = DateTime.UtcNow,
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                DeliveryStatus = SaleDeliveryStatus.Delivered,
                AppliedRate = Rate,
                Subtotal = totalUsd,
                TotalUSD = totalUsd,
                SubtotalBsS = totalBsS,
                TotalBsS = totalBsS,
                FinalPaidAmountBsS = isCredit ? 0m : totalBsS,
                Items =
                {
                    new SaleItem
                    {
                        ProductId = product.Id,
                        ProductName = product.Name,
                        Quantity = qty,
                        DeliveredQuantity = qty,
                        UnitPrice = product.PriceUSD,
                        UnitPriceBsS = product.PriceBsS,
                        Subtotal = totalUsd,
                        SubtotalBsS = totalBsS,
                        UnitCostUSD = product.CostPriceUSD,
                        UnitCostLocal = product.CostPriceUSD * Rate
                    }
                }
            };
            SalesDb.Sales.Add(sale);
            await SalesDb.SaveChangesAsync();
            return sale;
        }

        public async Task<CustomerCreditLot> SeedCustomerCreditAsync(Customer customer, User actor, string currency, decimal amount)
        {
            var lot = new CustomerCreditLot
            {
                ReceiptNumber = "ANT-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(),
                CustomerId = customer.Id,
                Currency = currency,
                OriginType = CustomerCreditOriginType.CashAdvance,
                ExchangeRateAtCreation = Rate,
                OriginalAmount = amount,
                RemainingAmount = amount,
                Status = CustomerCreditLotStatus.Active,
                CreatedByUserId = actor.Id
            };
            SalesDb.CustomerCreditLots.Add(lot);
            await SalesDb.SaveChangesAsync();
            return lot;
        }

        public void Dispose()
        {
            SalesDb.Dispose();
            _salesConnection.Dispose();
            InventoryDb.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 1. Overpayment / Cash change origin & operational cap
    // ------------------------------------------------------------------

    [Fact]
    public async Task Checkout_ElectronicOverpayment_IsRejected_WithoutRecordingChange()
    {
        using var harness = new FinancialHarness();
        var (prod1, _, _, admin, _, _) = await harness.SeedCoreEntitiesAsync();
        await harness.Drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);

        var started = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.AddItemAsync(started.Id, prod1.Id, 1m, Rate); // $10 / 500 Bs.S

        var payments = new List<PaymentInfo> { new(4, 12m, 600m, "PM-OVER") }; // Pago Móvil ($12 > $10)

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.SalesService.CompleteSaleAsync(started.Id, Rate, payments));

        Assert.Contains("no pueden exceder", ex.Message);
        Assert.Equal(0, await harness.SalesDb.CashTransactions.CountAsync(t => t.Source == CashTransactionSource.SalePayment));
    }

    [Fact]
    public async Task Checkout_StoreCreditOverpayment_IsRejected_WithoutDebitingWallet()
    {
        using var harness = new FinancialHarness();
        var (prod1, _, customer, admin, _, _) = await harness.SeedCoreEntitiesAsync();
        var lot = await harness.SeedCustomerCreditAsync(customer, admin, "VES", 1000m);
        await harness.Drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);

        var started = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.UpdateSaleCustomerAsync(started.Id, customer.Id);
        await harness.SalesService.AddItemAsync(started.Id, prod1.Id, 1m, Rate); // 500 Bs.S

        var payments = new List<PaymentInfo>
        {
            new(0, 15m, 750m, null) { CustomerCreditCurrency = "VES" }
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.SalesService.CompleteSaleAsync(started.Id, Rate, payments));

        Assert.Contains("Saldo a Favor", ex.Message);
        var persistedLot = await harness.SalesDb.CustomerCreditLots.AsNoTracking().SingleAsync(l => l.Id == lot.Id);
        Assert.Equal(1000m, persistedLot.RemainingAmount);
    }

    [Fact]
    public async Task Checkout_MixedCardAndCashOverpayment_CapsPhysicalChangeToCashDelivered()
    {
        using var harness = new FinancialHarness();
        var (prod1, _, _, admin, _, _) = await harness.SeedCoreEntitiesAsync();
        var session = await harness.Drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);

        var started = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.AddItemAsync(started.Id, prod1.Id, 1m, Rate); // 500 Bs.S

        // 400 Bs.S card + 150 Bs.S cash = 550 Bs.S -> change = 50 Bs.S (<= 150 Bs.S cash)
        var payments = new List<PaymentInfo>
        {
            new(3, 8m, 400m, "POS-1"),
            new(2, 3m, 150m, null)
        };

        int invoice = await harness.SalesService.CompleteSaleAsync(started.Id, Rate, payments);
        Assert.True(invoice > 0);

        var changeTx = await harness.SalesDb.CashTransactions
            .AsNoTracking()
            .SingleAsync(t => t.SessionId == session.Id && t.Source == CashTransactionSource.SalePayment && t.Type == CashTransactionType.Expense);
        Assert.Equal(50m, changeTx.AmountLocal);
    }

    [Fact]
    public async Task Exchange_CardOrWalletOverpayment_AndCashOperationalCap_AreRejected()
    {
        using var harness = new FinancialHarness();
        var (prod1, prod2, customer, admin, _, _) = await harness.SeedCoreEntitiesAsync();
        var originalSale = await harness.SeedCompletedSaleAsync(customer, admin, prod1, qty: 2m);
        var originalItem = originalSale.Items.First();
        var lot = await harness.SeedCustomerCreditAsync(customer, admin, "VES", 2000m);
        await harness.Drawer.OpenSessionAsync(20000m, Rate, openingBalanceUsd: 200m);

        CreateSalesReturnRequest BuildExchangeRequest(ReturnExchangePaymentRequest payment) => new()
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Notes = "Cambio prueba",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = originalItem.Id, GoodConditionQty = 1m } }, // crédito $10 = 500 Bs.S
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = { new ReturnExchangeCartItemRequest { ProductId = prod2.Id, Quantity = 1m } }, // total $25 = 1250 Bs.S -> dif 750 Bs.S
                Payments = { payment }
            }
        };

        // Case 1: tarjeta excede diferencia (900 Bs.S > 750 Bs.S)
        var cardEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.ReturnService.ExecuteReturnAsync(originalSale.Id, BuildExchangeRequest(new ReturnExchangePaymentRequest
            {
                PaymentMethodId = 3,
                Amount = 18m,
                AmountLocal = 900m,
                Reference = "POS-900"
            }), admin.Id));
        Assert.Contains("no pueden exceder", cardEx.Message);

        // Case 2: billetera excede diferencia (900 Bs.S > 750 Bs.S)
        var walletEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.ReturnService.ExecuteReturnAsync(originalSale.Id, BuildExchangeRequest(new ReturnExchangePaymentRequest
            {
                Amount = 18m,
                AmountLocal = 900m,
                CustomerCreditCurrency = "VES"
            }), admin.Id));
        Assert.Contains("Saldo a Favor", walletEx.Message);
        Assert.Equal(2000m, (await harness.SalesDb.CustomerCreditLots.AsNoTracking().SingleAsync(l => l.Id == lot.Id)).RemainingAmount);

        // Case 3: vuelto en efectivo supera el tope operacional ($100 USD && > TotalUSD $25)
        var capEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.ReturnService.ExecuteReturnAsync(originalSale.Id, BuildExchangeRequest(new ReturnExchangePaymentRequest
            {
                PaymentMethodId = 2,
                Amount = 150m,
                AmountLocal = 7500m // dif 750 -> vuelto 6750 Bs.S = $135 USD (> $100 && > $25)
            }), admin.Id));
        Assert.Contains("límites operacionales", capEx.Message);

        Assert.Equal(0, await harness.SalesDb.SalesReturns.CountAsync());
    }

    // ------------------------------------------------------------------
    // 2. Legacy credit-return RBAC, Reason required, IsVoided excluded
    // ------------------------------------------------------------------

    [Fact]
    public async Task SalesController_RegisterCreditReturn_RequiresAdminOrManager_AndForbidsCashierOnOwnSale()
    {
        var method = typeof(SalesController).GetMethod(nameof(SalesController.RegisterCreditReturnAsync));
        Assert.NotNull(method);
        var authorize = method!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);

        var salesService = new Mock<ISalesService>(MockBehavior.Strict);
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.UserId).Returns("3");

        var controller = new SalesController(salesService.Object, currentUser.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "3"),
                        new Claim(ClaimTypes.Role, "Cashier")
                    }, "mock"))
                }
            }
        };

        var response = await controller.RegisterCreditReturnAsync(1, new CreditReturnRequest
        {
            Reason = "Intento de cajero",
            Items = { new CreditReturnItemRequest { SaleItemId = 1, Quantity = 1m } }
        }, CancellationToken.None);

        var forbidden = Assert.IsType<ObjectResult>(response.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task RegisterCreditReturn_RejectsBlankReason_AndExcludesVoidedReceivablePayments()
    {
        using var harness = new FinancialHarness();
        var (prod1, _, customer, admin, manager, _) = await harness.SeedCoreEntitiesAsync();
        await harness.Drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);

        var sale = await harness.SeedCompletedSaleAsync(customer, admin, prod1, qty: 2m, isCredit: true);
        var saleItem = sale.Items.First();
        var receivable = new Receivable
        {
            SaleId = sale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 20m,
            OriginalBsS = 1000m,
            HistoricalRate = Rate,
            IssuedAtUtc = DateTime.UtcNow,
            DueDateUtc = DateTime.UtcNow.AddDays(15),
            Status = ReceivableStatus.Vigente
        };
        harness.SalesDb.Receivables.Add(receivable);
        await harness.SalesDb.SaveChangesAsync();

        // Abono anulado: NO debe contar como pagado ni habilitar reembolso de caja
        var voidedPayment = new ReceivablePayment
        {
            CustomerId = customer.Id,
            PaymentMethodId = 2,
            AmountUSD = 15m,
            AmountBsS = 750m,
            PaymentRate = Rate,
            ReceivedAtUtc = DateTime.UtcNow,
            IsVoided = true,
            VoidedAtUtc = DateTime.UtcNow
        };
        harness.SalesDb.ReceivablePayments.Add(voidedPayment);
        await harness.SalesDb.SaveChangesAsync();

        harness.SalesDb.CreditPaymentAllocations.Add(new CreditPaymentAllocation
        {
            ReceivablePaymentId = voidedPayment.Id,
            ReceivableId = receivable.Id,
            AmountUSD = 15m,
            AmountBsS = 750m,
            FxDifferenceBsS = 0m
        });
        await harness.SalesDb.SaveChangesAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => harness.SalesService.RegisterCreditReturnAsync(
            sale.Id,
            new CreditReturnRequest
            {
                Reason = "   ",
                Items = { new CreditReturnItemRequest { SaleItemId = saleItem.Id, Quantity = 1m } }
            },
            actingUserId: manager.Id));

        var valid = await harness.SalesService.RegisterCreditReturnAsync(
            sale.Id,
            new CreditReturnRequest
            {
                Reason = "Devolución autorizada por gerencia",
                Items = { new CreditReturnItemRequest { SaleItemId = saleItem.Id, Quantity = 1m } }
            },
            actingUserId: manager.Id);

        Assert.Equal(10m, valid.ReturnedUSD);
        Assert.Equal(0m, valid.RefundedUSD);
        Assert.Equal(0m, valid.RefundedBsS);
        Assert.Null(valid.CashTransactionId);
    }

    // ------------------------------------------------------------------
    // 3. Blind Cash Count leaks closure
    // ------------------------------------------------------------------

    [Fact]
    public async Task CashDrawerController_And_DailyClosureRules_HideExpectedBalancesFromCashier()
    {
        var method = typeof(CashDrawerController).GetMethod(nameof(CashDrawerController.GetPhysicalMethodBalancesAsync));
        Assert.NotNull(method);
        var authorize = method!.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);

        using var salesDb = TestDatabaseFactory.CreateSalesDbContext();
        using var invDb = TestDatabaseFactory.CreateInventoryDbContext();
        var sessionDto = new CashDrawerSessionResponseDto
        {
            Id = 1,
            Status = CashDrawerStatus.Open,
            ClosingBalanceUsd = 123m,
            CurrencySummaries = new List<CurrencySessionSummaryDto> { new() },
            PhysicalMethodBalances = new List<PhysicalMethodBalanceDto>
            {
                new() { PaymentMethodId = 1, Name = "Efectivo USD", CurrencyCode = "USD", CurrentBalance = 123m }
            }
        };

        var drawerMock = new Mock<ICashDrawerService>();
        drawerMock.Setup(d => d.GetActiveSessionWithTransactionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(sessionDto);
        var settingsMock = new Mock<ISystemSettingsService>();
        settingsMock.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        CashDrawerController BuildController(UserRole role)
        {
            var currentUser = new Mock<ICurrentUserService>();
            currentUser.SetupGet(u => u.UserId).Returns("3");
            currentUser.SetupGet(u => u.UserRole).Returns(role);
            var controller = new CashDrawerController(
                drawerMock.Object,
                settingsMock.Object,
                new InventoryService(invDb),
                new UserService(salesDb),
                currentUser.Object,
                new TimeZoneProvider(settingsMock.Object),
                new CashAdvanceCoordinator(salesDb, Mock.Of<ISalesService>(), drawerMock.Object, settingsMock.Object),
                new IdempotencyService(salesDb));
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "3"),
                        new Claim(ClaimTypes.Role, role.ToString())
                    }, "mock"))
                }
            };
            return controller;
        }

        // Cajero en active-session: oculta ClosingBalanceUsd, CurrencySummaries y PhysicalMethodBalances
        var cashierActive = await BuildController(UserRole.Cashier).GetActiveSessionAsync(CancellationToken.None);
        var cashierOk = Assert.IsType<OkObjectResult>(cashierActive.Result);
        var sanitized = Assert.IsType<CashDrawerSessionResponseDto>(cashierOk.Value);
        Assert.Null(sanitized.ClosingBalanceUsd);
        Assert.Null(sanitized.CurrencySummaries);
        Assert.Null(sanitized.PhysicalMethodBalances);

        // Cajero en physical-method-balances: Forbid (403) sin llamar servicio
        var balancesForbidden = await BuildController(UserRole.Cashier).GetPhysicalMethodBalancesAsync(1, CancellationToken.None);
        Assert.IsType<ForbidResult>(balancesForbidden.Result);
        drawerMock.Verify(d => d.GetPhysicalMethodBalancesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

        // Supervisor ve PhysicalMethodBalances completo
        var adminActive = await BuildController(UserRole.Admin).GetActiveSessionAsync(CancellationToken.None);
        var adminOk = Assert.IsType<OkObjectResult>(adminActive.Result);
        var visible = Assert.IsType<CashDrawerSessionResponseDto>(adminOk.Value);
        Assert.NotNull(visible.PhysicalMethodBalances);
        Assert.Single(visible.PhysicalMethodBalances!);

        // DailyClosureService.Rules: método faltante con saldo esperado NO revela monto esperado en el mensaje
        using var harness = new FinancialHarness();
        var (prod1, _, customer, admin, _, _) = await harness.SeedCoreEntitiesAsync();
        await harness.Drawer.OpenSessionAsync(0m, Rate, openingBalanceUsd: 0m);
        var settled = await harness.SeedCompletedSaleAsync(customer, admin, prod1, qty: 1m);
        harness.SalesDb.SalePayments.Add(new SalePayment
        {
            SaleId = settled.Id,
            PaymentMethodId = 3,
            Amount = 17.78m,
            AmountBsS = 888.88m,
            ExchangeRate = Rate,
            CreatedAt = DateTime.UtcNow
        });
        await harness.SalesDb.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.DailyClosureService.CreateClosureFromCommandAsync(
                new CreateClosureCommand(
                    DateTime.UtcNow,
                    admin.Id.ToString(),
                    "Cierre parcial",
                    new[] { new DeclaredPaymentAmount(2, 0m) }), // Omite método 3 que tiene esperado 888.88
                CancellationToken.None));

        Assert.DoesNotContain("esperado", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("888.88", ex.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // 4. Petty Cash Manager bypass closure (Approval + Cancellation)
    // ------------------------------------------------------------------

    [Fact]
    public async Task PettyCash_AuthorizationAndCancellation_BlockManagerAboveThresholdAndAnyCancellation_AndAllowAdmin()
    {
        using var harness = new FinancialHarness();
        var (_, _, _, admin, manager, cashier) = await harness.SeedCoreEntitiesAsync();
        harness.SetSetting(PettyCashAuthorizationPolicy.ThresholdSettingKey, "50");

        var authService = new AuthorizationService(harness.SalesDb, settingsService: harness.Settings.Object);

        // Hashes distintos para alta vs anulación aunque los montos coincidan
        var regContext = new PettyCashExpenseAuthorizationContext
        {
            SessionId = 1,
            Currency = PettyCashCurrency.BsS,
            AmountBsS = 3000m,
            AmountUsd = 60m,
            Category = PettyCashCategory.FletesAcarreo,
            IsCancellation = false,
            Beneficiary = "MRW",
            Concept = "Envío prueba"
        };
        var cancelContext = new PettyCashExpenseAuthorizationContext
        {
            SessionId = 1,
            Currency = PettyCashCurrency.BsS,
            AmountBsS = 3000m,
            AmountUsd = 60m,
            Category = PettyCashCategory.FletesAcarreo,
            IsCancellation = true,
            Beneficiary = "MRW",
            Concept = "Envío prueba"
        };
        var regSameAmounts = new PettyCashExpenseAuthorizationContext
        {
            SessionId = 1,
            Currency = PettyCashCurrency.BsS,
            AmountBsS = 1000m,
            AmountUsd = 20m,
            Category = PettyCashCategory.FletesAcarreo,
            IsCancellation = false,
            Beneficiary = "MRW",
            Concept = "Envío prueba"
        };
        Assert.NotEqual(
            AuthorizationContextCanonicalizer.ComputePettyCashExpenseHash(regSameAmounts),
            AuthorizationContextCanonicalizer.ComputePettyCashExpenseHash(cancelContext));

        // 1. ContextJson malformado / sin amountUsd -> Manager rechazado (fail closed)
        var malformed = await authService.CreateAsync(new CreateAuthorizationRequestDto
        {
            ActionType = AuthorizationActionType.PettyCashExpense,
            RequestedByUserId = cashier.Id,
            RequestedByName = cashier.FullName,
            Terminal = "Caja-01",
            ContextJson = "{bad-json}",
            ContextHash = "abc",
            RequesterRole = UserRole.Cashier
        });
        var resolveMalformed = await authService.ResolveAsync(malformed.Request!.Id, manager.Id, manager.FullName, approved: true, reason: "Intento");
        Assert.Equal(ResolveAuthorizationOutcome.AlreadyResolved, resolveMalformed.Outcome);
        Assert.Equal(AuthorizationStatus.Pending, resolveMalformed.Request!.Status);

        // 2. Monto $60 > umbral $50 -> Manager rechazado, Admin permitido
        var abovePayload = AuthorizationContextCanonicalizer.BuildPettyCashExpensePayload(regContext);
        var aboveThresholdReq = await authService.CreateAsync(new CreateAuthorizationRequestDto
        {
            ActionType = AuthorizationActionType.PettyCashExpense,
            RequestedByUserId = cashier.Id,
            RequestedByName = cashier.FullName,
            Terminal = "Caja-01",
            ContextJson = abovePayload.ContextJson,
            ContextHash = abovePayload.ContextHash,
            RequesterRole = UserRole.Cashier
        });
        var managerOverThreshold = await authService.ResolveAsync(aboveThresholdReq.Request!.Id, manager.Id, manager.FullName, approved: true, reason: "Gerente");
        Assert.Equal(ResolveAuthorizationOutcome.AlreadyResolved, managerOverThreshold.Outcome);
        Assert.Equal(AuthorizationStatus.Pending, managerOverThreshold.Request!.Status);

        var adminOverThreshold = await authService.ResolveAsync(aboveThresholdReq.Request!.Id, admin.Id, admin.FullName, approved: true, reason: "Admin");
        Assert.Equal(ResolveAuthorizationOutcome.Resolved, adminOverThreshold.Outcome);

        // Consumir grants vía tracker para simular flujo ya consumido antes de invocación de servicio
        var aboveReqEntity = await harness.SalesDb.AuthorizationRequests.SingleAsync(r => r.Id == aboveThresholdReq.Request!.Id);
        aboveReqEntity.ConsumedAt = DateTime.UtcNow;
        await harness.SalesDb.SaveChangesAsync();

        // 3. Anulación ($20 <= umbral $50 pero isCancellation=true) -> Manager rechazado, Admin permitido
        var cancelPayload = AuthorizationContextCanonicalizer.BuildPettyCashExpensePayload(cancelContext);
        var cancelReq = await authService.CreateAsync(new CreateAuthorizationRequestDto
        {
            ActionType = AuthorizationActionType.PettyCashExpense,
            RequestedByUserId = manager.Id,
            RequestedByName = manager.FullName,
            Terminal = "Caja-01",
            ContextJson = cancelPayload.ContextJson,
            ContextHash = cancelPayload.ContextHash,
            RequesterRole = UserRole.Manager
        });
        var managerCancel = await authService.ResolveAsync(cancelReq.Request!.Id, manager.Id, manager.FullName, approved: true, reason: "Self");
        Assert.Equal(ResolveAuthorizationOutcome.AlreadyResolved, managerCancel.Outcome);
        Assert.Equal(AuthorizationStatus.Pending, managerCancel.Request!.Status);

        var adminCancel = await authService.ResolveAsync(cancelReq.Request!.Id, admin.Id, admin.FullName, approved: true, reason: "Admin cancel");
        Assert.Equal(ResolveAuthorizationOutcome.Resolved, adminCancel.Outcome);

        var cancelReqEntity = await harness.SalesDb.AuthorizationRequests.SingleAsync(r => r.Id == cancelReq.Request!.Id);
        cancelReqEntity.ConsumedAt = DateTime.UtcNow;
        await harness.SalesDb.SaveChangesAsync();

        // 4. Defensa en profundidad en PettyCashService: RegisterAsync (umbral + isCancellation mismatch) y CancelAsync
        var pettyCash = new PettyCashService(harness.SalesDb, harness.Drawer, harness.InventoryService, harness.Settings.Object, monetaryProfileService: harness.MonetaryProfile.Object);
        await harness.Drawer.OpenSessionAsync(10000m, Rate, openingBalanceUsd: 100m);

        // Grant de cancelación NO puede usarse para RegisterAsync (monto > umbral fuerza ResolveAuthorizerAsync)
        await Assert.ThrowsAsync<PettyCashAuthorizationRequiredException>(() =>
            pettyCash.RegisterAsync(new PettyCashExpenseRequest
            {
                Amount = 3000m,
                Currency = PettyCashCurrency.BsS,
                Category = PettyCashCategory.FletesAcarreo,
                Concept = "Intento grant incorrecto",
                Beneficiary = "MRW",
                ReferenceNumber = "REF-BAD"
            }, actingUserId: manager.Id, actingRole: UserRole.Manager, authorizedByUserId: admin.Id, authorizationRequestId: cancelReq.Request!.Id));

        // Grant legítimo de Admin sobre monto > umbral ($60 = 3000 Bs.S) SÍ permite RegisterAsync
        var expense = await pettyCash.RegisterAsync(new PettyCashExpenseRequest
        {
            Amount = 3000m,
            Currency = PettyCashCurrency.BsS,
            Category = PettyCashCategory.FletesAcarreo,
            Concept = "Envío prueba",
            Beneficiary = "MRW",
            ReferenceNumber = "REF-1"
        }, actingUserId: cashier.Id, actingRole: UserRole.Cashier, authorizedByUserId: admin.Id, authorizationRequestId: aboveThresholdReq.Request!.Id);

        // Lote 10 (S7): la anulacion liga el gasto exacto; se replica el hash que el 403 real
        // habria emitido con ExpenseId y los textos del gasto (el tracker se limpia en Register).
        string cancellationHash = AuthorizationContextCanonicalizer.ComputePettyCashExpenseHash(new PettyCashExpenseAuthorizationContext
        {
            SessionId = expense.SessionId,
            Currency = PettyCashCurrency.BsS,
            AmountBsS = expense.AmountBsS,
            AmountUsd = expense.AmountUsd,
            Category = PettyCashCategory.FletesAcarreo,
            IsCancellation = true,
            ExpenseId = expense.Id,
            Beneficiary = "MRW",
            Concept = "Envío prueba"
        });
        await harness.SalesDb.AuthorizationRequests
            .Where(request => request.Id == cancelReq.Request!.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(request => request.ContextHash, cancellationHash));

        // Manager rechazado en CancelAsync
        var mgrCancelEx = await Assert.ThrowsAsync<PettyCashAuthorizationRequiredException>(() =>
            pettyCash.CancelAsync(expense.Id, "Manager no puede", actingUserId: cashier.Id, actingRole: UserRole.Cashier, authorizedByUserId: manager.Id));
        Assert.True(mgrCancelEx.IsCancellation);

        // Grant de registro (isCancellation=false) rechazado en CancelAsync
        var wrongGrantEx = await Assert.ThrowsAsync<PettyCashAuthorizationRequiredException>(() =>
            pettyCash.CancelAsync(expense.Id, "Grant incorrecto", actingUserId: cashier.Id, actingRole: UserRole.Cashier, authorizedByUserId: admin.Id, authorizationRequestId: aboveThresholdReq.Request!.Id));
        Assert.True(wrongGrantEx.IsCancellation);

        // Grant de anulación aprobado por Admin permitido
        var cancelled = await pettyCash.CancelAsync(
            expense.Id,
            "Anulación válida",
            actingUserId: manager.Id,
            actingRole: UserRole.Manager,
            authorizedByUserId: admin.Id,
            authorizationRequestId: cancelReq.Request!.Id);
        Assert.Equal(PettyCashStatus.Cancelled, cancelled.Status);
    }

    // ------------------------------------------------------------------
    // 5. Exchange payment validation (consistency, integer cash, profile)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Exchange_ValidatesPaymentConsistency_IntegerVesCash_AndProfileCurrencies()
    {
        using var harness = new FinancialHarness();
        var (prod1, prod2, customer, admin, _, _) = await harness.SeedCoreEntitiesAsync();
        var originalSale = await harness.SeedCompletedSaleAsync(customer, admin, prod1, qty: 2m);
        var originalItem = originalSale.Items.First();
        var copLot = await harness.SeedCustomerCreditAsync(customer, admin, "COP", 50000m);
        await harness.Drawer.OpenSessionAsync(10000m, Rate, openingBalanceUsd: 100m);

        CreateSalesReturnRequest BuildRequest(ReturnExchangePaymentRequest payment) => new()
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Notes = "Cambio validación",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = originalItem.Id, GoodConditionQty = 1m } },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = { new ReturnExchangeCartItemRequest { ProductId = prod2.Id, Quantity = 1m } }, // dif $15 / 750 Bs.S
                Payments = { payment }
            }
        };

        // Case 1: Amount USD y AmountLocal inconsistentes (15 USD vs 400 Bs.S a tasa 50)
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.ReturnService.ExecuteReturnAsync(originalSale.Id, BuildRequest(new ReturnExchangePaymentRequest
            {
                PaymentMethodId = 3,
                Amount = 15m,
                AmountLocal = 400m
            }), admin.Id));

        // Case 2: Efectivo VES con decimales cuando AllowsFractionalLocalCash == false
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.ReturnService.ExecuteReturnAsync(originalSale.Id, BuildRequest(new ReturnExchangePaymentRequest
            {
                PaymentMethodId = 2,
                Amount = 0m,
                AmountLocal = 750.50m
            }), admin.Id));

        // Case 3: Método fuera del perfil activo (COP en Dual USD/VES)
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.ReturnService.ExecuteReturnAsync(originalSale.Id, BuildRequest(new ReturnExchangePaymentRequest
            {
                PaymentMethodId = 99,
                Amount = 15m,
                AmountLocal = 750m
            }), admin.Id));

        // Case 4: Billetera fuera del perfil activo (COP en Dual USD/VES)
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.ReturnService.ExecuteReturnAsync(originalSale.Id, BuildRequest(new ReturnExchangePaymentRequest
            {
                Amount = 15m,
                AmountLocal = 750m,
                CustomerCreditCurrency = "COP"
            }), admin.Id));

        Assert.Equal(50000m, (await harness.SalesDb.CustomerCreditLots.AsNoTracking().SingleAsync(l => l.Id == copLot.Id)).RemainingAmount);
        Assert.Equal(0, await harness.SalesDb.SalesReturns.CountAsync());
    }

    // ------------------------------------------------------------------
    // 6. ExchangeRateAnchorService fail-closed & strict BCV anchor
    // ------------------------------------------------------------------

    [Fact]
    public async Task ExchangeRateAnchor_DualMode_FailsClosedWhenUnavailable_AndAnchorsNegativeClientDiscount()
    {
        var dualProfile = new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "VES",
            SecondaryCurrencySymbol = "Bs.S",
            IsConfigured = true
        };
        var dualMock = new Mock<IMonetaryProfileService>();
        dualMock.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(dualProfile);

        var settingsMock = new Mock<ISystemSettingsService>();
        settingsMock.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        // 1. _inventoryService null -> fail closed
        var nullInvAnchor = new ExchangeRateAnchorService(null, settingsMock.Object, monetaryProfileService: dualMock.Object);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            nullInvAnchor.ResolveAsync(50m, "Test", 1));

        // 2. BCV <= 0 -> fail closed
        var zeroInv = new Mock<IInventoryService>();
        zeroInv.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0m);
        var zeroAnchor = new ExchangeRateAnchorService(zeroInv.Object, settingsMock.Object, monetaryProfileService: dualMock.Object);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            zeroAnchor.ResolveAsync(50m, "Test", 1));

        // 3. IInventoryService lanza -> fail closed
        var throwingInv = new Mock<IInventoryService>();
        throwingInv.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
        var throwingAnchor = new ExchangeRateAnchorService(throwingInv.Object, settingsMock.Object, monetaryProfileService: dualMock.Object);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            throwingAnchor.ResolveAsync(50m, "Test", 1));

        // 4. Desvío -9.99% (45.005 vs 50) -> ancla ESTRICTAMENTE a officialRate = 50m (cero descuento silencioso)
        var validInv = new Mock<IInventoryService>();
        validInv.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        var validAnchor = new ExchangeRateAnchorService(validInv.Object, settingsMock.Object, monetaryProfileService: dualMock.Object);

        var anchored = await validAnchor.ResolveAsync(45.005m, "Test", 1);
        Assert.Equal(ExchangeRateAnchorOutcome.Anchored, anchored.Outcome);
        Assert.Equal(50m, anchored.EffectiveRate);

        // 5. Desvío >= 100% -> Rejected
        var rejected = await validAnchor.ResolveAsync(100m, "Test", 1);
        Assert.Equal(ExchangeRateAnchorOutcome.Rejected, rejected.Outcome);

        // 6. Single mode mantiene Identity = 1m sin BCV
        var singleMock = new Mock<IMonetaryProfileService>();
        singleMock.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Single,
            PrimaryCurrencyCode = "VES",
            PrimaryCurrencySymbol = "Bs.S",
            IsConfigured = true
        });
        var singleAnchor = new ExchangeRateAnchorService(null, settingsMock.Object, monetaryProfileService: singleMock.Object);
        var single = await singleAnchor.ResolveAsync(50m, "Test", 1);
        Assert.Equal(ExchangeRateAnchorOutcome.Identity, single.Outcome);
        Assert.Equal(1m, single.EffectiveRate);
    }
}
