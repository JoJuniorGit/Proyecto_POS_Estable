using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using DesktopSvc = Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Core.Events;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 5: cobertura unitaria para prevención de 403 UI en Cajero, blindaje de anulaciones CxC
/// y estados post-devolución, preservación de pagos pequeños en Bs.S a tasas altas, HoldSale
/// transaccional con paridad de vuelto, liquidez Single-USD + filtro Closing en gaveta, y
/// diferimiento de InvoiceNumberGenerator ante rollbacks esperados.
/// </summary>
public sealed class Lote5ConcurrencyAndLiquidityUnitTests
{
    private const decimal DefaultRate = 50m;

    private sealed class Lote5Harness : IDisposable
    {
        private readonly SqliteConnection _salesConnection;
        public SalesDbContext SalesDb { get; }
        public InventoryDbContext InventoryDb { get; }
        public InventoryService InventoryService { get; }
        public Sales.Module.Services.CashDrawerService Drawer { get; }
        public CustomerCreditService CreditService { get; }
        public Sales.Module.Services.SalesService SalesService { get; }
        public SalesReturnService ReturnService { get; }
        public PettyCashService PettyCashService { get; }
        public Mock<ISystemSettingsService> Settings { get; } = new();
        public Mock<IMonetaryProfileService> MonetaryProfile { get; } = new();
        private readonly Dictionary<string, string?> _settingsStore = new();
        private readonly decimal _rate;

        public Lote5Harness(decimal rate = DefaultRate, bool singleUsd = false, bool exactCashMath = true)
        {
            _rate = rate;
            (SalesDb, _salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            InventoryDb = TestDatabaseFactory.CreateInventoryDbContext("inv_lote5_" + Guid.NewGuid().ToString("N"));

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

            MonetaryProfile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
                singleUsd
                    ? new MonetaryProfileDto
                    {
                        Mode = MonetaryMode.Single,
                        PrimaryCurrencyCode = "USD",
                        PrimaryCurrencySymbol = "$",
                        SecondaryCurrencyCode = null,
                        SecondaryCurrencySymbol = null,
                        IsConfigured = true
                    }
                    : new MonetaryProfileDto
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
                Rate = _rate,
                UpdatedAt = DateTime.UtcNow
            });
            InventoryDb.SaveChanges();

            TestDatabaseFactory.SeedStandardSalesDataAsync(SalesDb).GetAwaiter().GetResult();
            var canonicalMethods = new (int Id, string Name, bool IsCash, string Currency, int Order)[]
            {
                (1, "Efectivo USD", true, "USD", 1),
                (2, "Efectivo Bs.S", true, "Bs.S", 2),
                (3, "Punto de Venta", false, "Bs.S", 3),
                (4, "Pago Móvil", false, "Bs.S", 4)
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
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_rate);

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

            PettyCashService = new PettyCashService(
                SalesDb,
                Drawer,
                InventoryService,
                Settings.Object,
                monetaryProfileService: MonetaryProfile.Object);
        }

        public async Task<(Product Prod, Customer Customer, User Admin)> SeedAsync(decimal priceUsd = 10m, decimal stock = 20m, int graceDays = 0, decimal creditLimit = 500m)
        {
            var prod = new Product
            {
                SKU = "L5-" + Guid.NewGuid().ToString("N")[..6],
                Name = "Producto L5",
                CostPriceUSD = priceUsd * 0.6m,
                PriceUSD = priceUsd,
                PriceRetailUSD = priceUsd,
                PriceBsS = Math.Round(priceUsd * _rate, 2),
                StockQuantity = stock,
                IsActive = true
            };
            InventoryDb.Products.Add(prod);
            await InventoryDb.SaveChangesAsync();

            var customer = new Customer
            {
                CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
                Name = "Cliente L5",
                Phone = "04141112233",
                IsDefault = false,
                IsActive = true,
                IsCreditEnabled = true,
                CreditLimitUSD = creditLimit,
                PaymentTermDays = 10,
                CreditGraceDays = graceDays
            };
            var admin = new User
            {
                Name = "adm_" + Guid.NewGuid().ToString("N")[..4],
                FullName = "Admin L5",
                Cedula = "A-" + Random.Shared.Next(1000, 9999),
                PasswordHash = "x",
                Role = UserRole.Admin,
                IsActive = true
            };
            SalesDb.Customers.Add(customer);
            SalesDb.Users.Add(admin);
            await SalesDb.SaveChangesAsync();
            return (prod, customer, admin);
        }

        public void Dispose()
        {
            SalesDb.Dispose();
            _salesConnection.Dispose();
            InventoryDb.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 0. UI regression guard: Cashier never invokes GetPhysicalMethodBalancesAsync
    // ------------------------------------------------------------------

    [Fact]
    public async Task CashDrawerViewModel_AsCashier_SkipsGetPhysicalMethodBalancesFallback_AndCallsAsAdmin()
    {
        var sessionDto = new DesktopSvc.CashDrawerSessionDto
        {
            Id = 42,
            Status = DesktopSvc.CashDrawerStatus.Open,
            PhysicalMethodBalances = null
        };

        CashDrawerViewModel BuildVm(UserRole role, out Mock<DesktopSvc.ICashDrawerService> drawerMock)
        {
            drawerMock = new Mock<DesktopSvc.ICashDrawerService>();
            drawerMock.Setup(s => s.GetActiveSessionAsync()).ReturnsAsync(sessionDto);
            drawerMock.Setup(s => s.GetHistoryAsync(It.IsAny<int>())).ReturnsAsync(new List<DesktopSvc.CashTransactionDto>());
            drawerMock.Setup(s => s.GetPhysicalMethodBalancesAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<DesktopSvc.PhysicalMethodBalanceClientDto>());

            var rateMock = new Mock<DesktopSvc.IExchangeRateService>();
            rateMock.SetupGet(r => r.CurrentRate).Returns(50m);
            var userSession = new DesktopSvc.UserSession();
            var vm = new CashDrawerViewModel(
                drawerMock.Object,
                rateMock.Object,
                new Mock<DesktopSvc.IDialogService>().Object,
                new Mock<DesktopSvc.IPaymentService>().Object,
                userSession);
            userSession.SetUser(new UserDto { Id = 1, Name = "User", Cedula = "V-1", Role = role });
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(vm);
            return vm;
        }

        var cashierVm = BuildVm(UserRole.Cashier, out var cashierDrawerMock);
        await cashierVm.LoadSessionAsync();
        cashierDrawerMock.Verify(d => d.GetPhysicalMethodBalancesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

        var adminVm = BuildVm(UserRole.Admin, out var adminDrawerMock);
        await adminVm.LoadSessionAsync();
        adminDrawerMock.Verify(d => d.GetPhysicalMethodBalancesAsync(42, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ------------------------------------------------------------------
    // 1. CxC Voids blocked on Anulada / post-return / low liquidity & Return statuses
    // ------------------------------------------------------------------

    [Fact]
    public async Task VoidCreditPayment_BlocksWithoutCashLiquidity_AndBlocksAfterAnuladaOrReturn()
    {
        using var harness = new Lote5Harness();
        var (prod, customer, admin) = await harness.SeedAsync(priceUsd: 20m);
        var session = await harness.Drawer.OpenSessionAsync(0m, DefaultRate, openingBalanceUsd: 0m);

        var creditSale = new Sale
        {
            InvoiceNumber = 8001,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CustomerCedula = customer.CedulaOrRif,
            CashierId = admin.Id,
            Date = DateTime.UtcNow,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            DeliveryStatus = SaleDeliveryStatus.Delivered,
            AppliedRate = DefaultRate,
            Subtotal = 20m,
            TotalUSD = 20m,
            SubtotalBsS = 1000m,
            TotalBsS = 1000m,
            FinalPaidAmountBsS = 0m,
            Items =
            {
                new SaleItem
                {
                    ProductId = prod.Id,
                    ProductName = prod.Name,
                    Quantity = 1m,
                    DeliveredQuantity = 1m,
                    UnitPrice = 20m,
                    UnitPriceBsS = 1000m,
                    Subtotal = 20m,
                    SubtotalBsS = 1000m,
                    UnitCostUSD = 12m,
                    UnitCostLocal = 600m
                }
            }
        };
        harness.SalesDb.Sales.Add(creditSale);
        await harness.SalesDb.SaveChangesAsync();

        var rec = new Receivable
        {
            SaleId = creditSale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 10m,
            OriginalBsS = 1000m,
            HistoricalRate = DefaultRate,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-2),
            DueDateUtc = DateTime.UtcNow.AddDays(5),
            Status = ReceivableStatus.Parcial
        };
        harness.SalesDb.Receivables.Add(rec);
        await harness.SalesDb.SaveChangesAsync();

        var cashTx = new CashTransaction
        {
            SessionId = session.Id,
            Type = CashTransactionType.Income,
            Source = CashTransactionSource.CreditPayment,
            AmountUsd = 10m,
            AmountLocal = 500m,
            ExchangeRate = DefaultRate,
            IsPhysicalCash = true,
            CurrencyCode = "USD",
            PaymentMethodId = 1,
            TransactionTime = DateTime.UtcNow.AddHours(-1),
            Description = "Abono efectivo USD"
        };
        harness.SalesDb.CashTransactions.Add(cashTx);
        await harness.SalesDb.SaveChangesAsync();

        var payment = new ReceivablePayment
        {
            CustomerId = customer.Id,
            PaymentMethodId = 1,
            CashTransactionId = cashTx.Id,
            AmountUSD = 10m,
            AmountBsS = 500m,
            PaymentRate = DefaultRate,
            ReceivedAtUtc = DateTime.UtcNow.AddHours(-1),
            IsVoided = false
        };
        harness.SalesDb.ReceivablePayments.Add(payment);
        await harness.SalesDb.SaveChangesAsync();

        harness.SalesDb.CreditPaymentAllocations.Add(new CreditPaymentAllocation
        {
            ReceivablePaymentId = payment.Id,
            ReceivableId = rec.Id,
            AmountUSD = 10m,
            AmountBsS = 500m
        });

        // Drenar los $10 USD físicos de la gaveta para probar fallo por liquidez insuficiente
        harness.SalesDb.CashTransactions.Add(new CashTransaction
        {
            SessionId = session.Id,
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.CashOut,
            AmountUsd = 10m,
            AmountLocal = 500m,
            ExchangeRate = DefaultRate,
            IsPhysicalCash = true,
            CurrencyCode = "USD",
            PaymentMethodId = 1,
            TransactionTime = DateTime.UtcNow,
            Description = "Egreso previo"
        });
        await harness.SalesDb.SaveChangesAsync();

        var liquidityEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.SalesService.VoidCreditPaymentAsync(payment.Id, "Sin liquidez", admin.Id));
        Assert.Contains("insuficiente", liquidityEx.Message, StringComparison.OrdinalIgnoreCase);

        // Si existe una devolución posterior -> bloquea incluso con liquidez suficiente
        harness.SalesDb.CashTransactions.Add(new CashTransaction
        {
            SessionId = session.Id,
            Type = CashTransactionType.Income,
            Source = CashTransactionSource.CashIn,
            AmountUsd = 20m,
            AmountLocal = 1000m,
            ExchangeRate = DefaultRate,
            IsPhysicalCash = true,
            CurrencyCode = "USD",
            PaymentMethodId = 1,
            TransactionTime = DateTime.UtcNow,
            Description = "Fondeo USD"
        });
        harness.SalesDb.CreditReturns.Add(new CreditReturn
        {
            SaleId = creditSale.Id,
            ReceivableId = rec.Id,
            CustomerId = customer.Id,
            ReturnedUSD = 10m,
            RefundedUSD = 0m,
            RefundedBsS = 0m,
            CreatedAtUtc = DateTime.UtcNow,
            Reason = "Devolución previa"
        });
        await harness.SalesDb.SaveChangesAsync();

        var returnEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.SalesService.VoidCreditPaymentAsync(payment.Id, "Tras devolucion", admin.Id));
        Assert.Contains("devolución", returnEx.Message, StringComparison.OrdinalIgnoreCase);

        // Receivable en estado Anulada -> bloqueado también (re-leer tras ChangeTracker.Clear interno)
        harness.SalesDb.CreditReturns.RemoveRange(harness.SalesDb.CreditReturns);
        var trackedRec = await harness.SalesDb.Receivables.SingleAsync(r => r.Id == rec.Id);
        trackedRec.Status = ReceivableStatus.Anulada;
        await harness.SalesDb.SaveChangesAsync();

        var annulledEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.SalesService.VoidCreditPaymentAsync(payment.Id, "Sobre anulada", admin.Id));
        Assert.Contains("anulada", annulledEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CancelCreditSale_AllowsVoidedAllocations_AndSalesReturnSetsVencidaOrAnulada()
    {
        using var harness = new Lote5Harness();
        var (prod, customer, admin) = await harness.SeedAsync(priceUsd: 10m, graceDays: 0);
        await harness.Drawer.OpenSessionAsync(1000m, DefaultRate, openingBalanceUsd: 100m);

        // Caso A: venta a crédito con único abono ANULADO se puede cancelar via CancelCreditSaleAsync
        var saleA = new Sale
        {
            InvoiceNumber = 8002,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CustomerCedula = customer.CedulaOrRif,
            CashierId = admin.Id,
            Date = DateTime.UtcNow,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            DeliveryStatus = SaleDeliveryStatus.Delivered,
            AppliedRate = DefaultRate,
            Subtotal = 10m,
            TotalUSD = 10m,
            SubtotalBsS = 500m,
            TotalBsS = 500m,
            FinalPaidAmountBsS = 0m,
            Items = { new SaleItem { ProductId = prod.Id, ProductName = prod.Name, Quantity = 1m, DeliveredQuantity = 1m, UnitPrice = 10m, UnitPriceBsS = 500m, Subtotal = 10m, SubtotalBsS = 500m } }
        };
        harness.SalesDb.Sales.Add(saleA);
        await harness.SalesDb.SaveChangesAsync();

        var recA = new Receivable
        {
            SaleId = saleA.Id,
            CustomerId = customer.Id,
            OriginalUSD = 10m,
            BalanceUSD = 10m,
            OriginalBsS = 500m,
            HistoricalRate = DefaultRate,
            IssuedAtUtc = DateTime.UtcNow,
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Vigente
        };
        harness.SalesDb.Receivables.Add(recA);
        var voidedPay = new ReceivablePayment { CustomerId = customer.Id, PaymentMethodId = 2, AmountUSD = 5m, AmountBsS = 250m, PaymentRate = DefaultRate, IsVoided = true, VoidedAtUtc = DateTime.UtcNow };
        harness.SalesDb.ReceivablePayments.Add(voidedPay);
        await harness.SalesDb.SaveChangesAsync();
        harness.SalesDb.CreditPaymentAllocations.Add(new CreditPaymentAllocation { ReceivablePaymentId = voidedPay.Id, ReceivableId = recA.Id, AmountUSD = 5m, AmountBsS = 250m });
        await harness.SalesDb.SaveChangesAsync();

        var cancelResult = await harness.SalesService.CancelCreditSaleAsync(saleA.Id, "Unico abono estaba anulado", admin.Id);
        Assert.Equal(ReceivableStatus.Anulada, cancelResult.Status);

        // Caso B: devolución parcial sobre obligación vencida preserva Vencida; devolución total sin pagos no anulados marca Anulada
        var saleB = new Sale
        {
            InvoiceNumber = 8003,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CustomerCedula = customer.CedulaOrRif,
            CashierId = admin.Id,
            Date = DateTime.UtcNow,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            DeliveryStatus = SaleDeliveryStatus.Delivered,
            AppliedRate = DefaultRate,
            Subtotal = 20m,
            TotalUSD = 20m,
            SubtotalBsS = 1000m,
            TotalBsS = 1000m,
            FinalPaidAmountBsS = 0m,
            Items = { new SaleItem { ProductId = prod.Id, ProductName = prod.Name, Quantity = 2m, DeliveredQuantity = 2m, UnitPrice = 10m, UnitPriceBsS = 500m, Subtotal = 20m, SubtotalBsS = 1000m } }
        };
        harness.SalesDb.Sales.Add(saleB);
        await harness.SalesDb.SaveChangesAsync();
        var itemB = saleB.Items.First();

        var recB = new Receivable
        {
            SaleId = saleB.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 20m,
            OriginalBsS = 1000m,
            HistoricalRate = DefaultRate,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-20),
            DueDateUtc = DateTime.UtcNow.AddDays(-10),
            Status = ReceivableStatus.Vencida
        };
        harness.SalesDb.Receivables.Add(recB);
        await harness.SalesDb.SaveChangesAsync();

        // 1ra unidad: saldo queda en 10 (> 0) y vencida -> debe quedar Vencida (no Parcial)
        await harness.ReturnService.ExecuteReturnAsync(saleB.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Parcial vencida",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemB.Id, GoodConditionQty = 1m } }
        }, admin.Id);
        Assert.Equal(ReceivableStatus.Vencida, (await harness.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == recB.Id)).Status);

        // 2da unidad: saldo llega a 0 sin abonos no anulados -> Anulada (no Pagada)
        await harness.ReturnService.ExecuteReturnAsync(saleB.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Total sin pagos",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemB.Id, GoodConditionQty = 1m } }
        }, admin.Id);
        Assert.Equal(ReceivableStatus.Anulada, (await harness.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == recB.Id)).Status);
    }

    // ------------------------------------------------------------------
    // 2. Small Bs.S cash payments (4 Bs.S at BCV 850) preserved
    // ------------------------------------------------------------------

    [Fact]
    public async Task SmallBsCashPayment_4BsAtRate850_IsNotDroppedFromSalePaymentsOrCashDrawer()
    {
        const decimal highRate = 850m;
        using var harness = new Lote5Harness(rate: highRate);
        // Producto barato: 4 Bs.S / 850 = 0.0047 USD -> ToUSD redondea a 0.00m USD, subtotalBsS = 4.00m
        var (prod, customer, admin) = await harness.SeedAsync(priceUsd: 0.0047m, stock: 20m);
        await harness.Drawer.OpenSessionAsync(100m, highRate, openingBalanceUsd: 10m);

        // Checkout con 4.00 Bs.S efectivo (AmountUsd redondeado = 0.00m)
        var sCheckout = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.AddItemAsync(sCheckout.Id, prod.Id, 1m, highRate);
        int invoice = await harness.SalesService.CompleteSaleAsync(sCheckout.Id, highRate, new[]
        {
            new PaymentInfo(2, 0m, 4.00m, null)
        });
        Assert.True(invoice > 0);
        var savedCheckoutPayment = await harness.SalesDb.SalePayments.AsNoTracking().SingleAsync(p => p.SaleId == sCheckout.Id);
        Assert.Equal(4.00m, savedCheckoutPayment.AmountBsS);
        var savedCheckoutCash = await harness.SalesDb.CashTransactions.AsNoTracking().SingleAsync(t => t.SaleId == sCheckout.Id && t.Type == CashTransactionType.Income);
        Assert.Equal(4.00m, savedCheckoutCash.AmountLocal);

        // AddPaymentToHoldSaleAsync y AddPaymentsBatchToHoldSaleAsync (producto $1.00 = 850 Bs.S para que 4 Bs.S quede OnHold)
        var expensiveProd = new Product { SKU = "EXP-L5", Name = "Caro L5", CostPriceUSD = 0.50m, PriceUSD = 1.00m, PriceRetailUSD = 1.00m, PriceBsS = 850m, StockQuantity = 20m, IsActive = true };
        harness.InventoryDb.Products.Add(expensiveProd);
        await harness.InventoryDb.SaveChangesAsync();

        var sHold = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.AddItemAsync(sHold.Id, expensiveProd.Id, 1m, highRate); // 17 Bs.S
        await harness.SalesService.HoldSaleAsync(sHold.Id, new HoldSaleRequestDto
        {
            CustomerId = customer.Id,
            ExchangeRate = highRate,
            InitialPayment = new AddPaymentRequestDto { PaymentMethodId = 2, AmountUSD = 0m, AmountBsS = 4.00m, ExchangeRate = highRate }
        });

        await harness.SalesService.ClaimSaleAsync(sHold.Id, SaleClaimAction.Editing, admin.Id);
        await harness.SalesService.AddPaymentToHoldSaleAsync(sHold.Id, new AddPaymentRequestDto
        {
            PaymentMethodId = 2,
            AmountUSD = 0m,
            AmountBsS = 4.00m,
            ExchangeRate = highRate
        }, actingUserId: admin.Id);

        await harness.SalesService.AddPaymentsBatchToHoldSaleAsync(sHold.Id, new List<AddPaymentRequestDto>
        {
            new() { PaymentMethodId = 2, AmountUSD = 0m, AmountBsS = 4.00m, ExchangeRate = highRate }
        }, actingUserId: admin.Id);

        var holdCashTxs = await harness.SalesDb.CashTransactions.AsNoTracking().Where(t => t.SaleId == sHold.Id && t.Type == CashTransactionType.Income).ToListAsync();
        Assert.Equal(3, holdCashTxs.Count);
        Assert.All(holdCashTxs, tx => Assert.Equal(4.00m, tx.AmountLocal));
    }

    // ------------------------------------------------------------------
    // 3. HoldSaleAsync rejects non-cash overpayment and completes atomically
    // ------------------------------------------------------------------

    [Fact]
    public async Task HoldSale_RejectsElectronicOverpayment_AndAcceptsLargeCashChangeWithoutCap()
    {
        using var harness = new Lote5Harness();
        var (prod, customer, admin) = await harness.SeedAsync(priceUsd: 10m); // 500 Bs.S
        await harness.Drawer.OpenSessionAsync(20000m, DefaultRate, openingBalanceUsd: 100m);

        var sCard = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.AddItemAsync(sCard.Id, prod.Id, 1m, DefaultRate);

        var cardEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.SalesService.HoldSaleAsync(sCard.Id, new HoldSaleRequestDto
            {
                CustomerId = customer.Id,
                ExchangeRate = DefaultRate,
                InitialPayment = new AddPaymentRequestDto { PaymentMethodId = 3, AmountUSD = 15m, AmountBsS = 750m, ExchangeRate = DefaultRate }
            }));
        Assert.Contains("no pueden exceder", cardEx.Message);

        // Vuelto en HoldSale > $100 y > TotalUSD ($10) ya no tiene tope operacional.
        var completed = await harness.SalesService.HoldSaleAsync(sCard.Id, new HoldSaleRequestDto
        {
            CustomerId = customer.Id,
            ExchangeRate = DefaultRate,
            InitialPayment = new AddPaymentRequestDto { PaymentMethodId = 2, AmountUSD = 150m, AmountBsS = 7500m, ExchangeRate = DefaultRate }
        });
        Assert.Equal("Completed", completed.Status);
        var changeTx = await harness.SalesDb.CashTransactions
            .AsNoTracking()
            .SingleAsync(t => t.SaleId == sCard.Id && t.Type == CashTransactionType.Expense && t.Source == CashTransactionSource.SalePayment);
        Assert.Equal(7000m, changeTx.AmountLocal);
    }

    // ------------------------------------------------------------------
    // 4 & 5. Single-USD PhysicalBalance + Closing movement exclusion
    // ------------------------------------------------------------------

    [Fact]
    public async Task SingleUsdMode_UsesOpeningBalanceLocalAndAmountLocal_AndExcludesClosingTransactions()
    {
        using var harness = new Lote5Harness(rate: 1m, singleUsd: true);
        var (_, customer, admin) = await harness.SeedAsync(priceUsd: 10m);

        // En Single-USD el fondo inicial se guarda en OpeningBalanceLocal = 100m (OpeningBalanceUsd = 0m)
        var session = await harness.Drawer.OpenSessionAsync(100m, 1m, openingBalanceUsd: 0m);

        // Incluir un movimiento Closing simulado que NO debe descontarse del saldo físico vivo
        harness.SalesDb.CashTransactions.Add(new CashTransaction
        {
            SessionId = session.Id,
            Type = CashTransactionType.Expense,
            Source = CashTransactionSource.Closing,
            AmountUsd = 90m,
            AmountLocal = 90m,
            ExchangeRate = 1m,
            IsPhysicalCash = true,
            CurrencyCode = "USD",
            PaymentMethodId = 1,
            TransactionTime = DateTime.UtcNow,
            Description = "Cierre anterior"
        });
        await harness.SalesDb.SaveChangesAsync();

        decimal usdBalance = await harness.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.Usd);
        Assert.Equal(100m, usdBalance);

        // Caja chica en USD bajo Single-USD funciona contra OpeningBalanceLocal
        var expense = await harness.PettyCashService.RegisterAsync(new PettyCashExpenseRequest
        {
            Amount = 30m,
            Currency = PettyCashCurrency.Usd,
            Category = PettyCashCategory.FletesAcarreo,
            Concept = "Single USD test",
            Beneficiary = "Proveedor",
            ReferenceNumber = "SUSD-1"
        }, actingUserId: admin.Id, actingRole: UserRole.Admin);
        Assert.Equal(30m, expense.AmountUsd);

        // Anticipo + devolución en efectivo USD bajo Single-USD ($100 - $30 + $50 - $50 = $70)
        var adv = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = 1,
            Amount = 50m
        }, admin.Id);
        var refund = await harness.CreditService.RefundAdvanceCashAsync(customer.Id, new RefundCustomerAdvanceRequest
        {
            Currency = "USD",
            Amount = 50m,
            DispensedCashPaymentMethodId = 1,
            Reason = "Retiro Single-USD"
        }, admin.Id, admin.Id);
        Assert.Equal(50m, refund.RefundedAmount);
        Assert.Equal(70m, await harness.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.Usd));
    }

    // ------------------------------------------------------------------
    // 7. Deferred InvoiceNumberGenerator never leaves gaps on expected rollbacks
    // ------------------------------------------------------------------

    [Fact]
    public async Task Checkout_OnInsufficientStockOrCreditOverLimit_DoesNotAssignInvoiceNumber()
    {
        using var harness = new Lote5Harness();
        // Cliente con cupo $5 y producto $20 con stock 1
        var (prod, customer, admin) = await harness.SeedAsync(priceUsd: 20m, stock: 1m, creditLimit: 5m);
        await harness.Drawer.OpenSessionAsync(1000m, DefaultRate, openingBalanceUsd: 50m);

        // 1. Falta de stock -> rollback sin asignar InvoiceNumber
        var sStock = await harness.SalesService.StartSaleAsync(admin.Id);
        await harness.SalesService.AddItemAsync(sStock.Id, prod.Id, 5m, DefaultRate);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.SalesService.CompleteSaleAsync(sStock.Id, DefaultRate, new[] { new PaymentInfo(2, 100m, 5000m, null) }));
        var stockSale = await harness.SalesDb.Sales.AsNoTracking().SingleAsync(s => s.Id == sStock.Id);
        Assert.Null(stockSale.InvoiceNumber);

        // 2. Sobregiro de crédito -> CreditOverLimitRequiresAuthorizationException sin asignar InvoiceNumber.
        // S3 (#13): elevated roles complete directly, so the over-limit rejection applies to Cashier.
        var cashier = new User
        {
            Id = 77,
            Name = "cajero_l5",
            FullName = "Cajero L5",
            Cedula = "V-00000077",
            Username = "cajero_l5",
            Role = UserRole.Cashier,
            IsActive = true
        };
        harness.SalesDb.Users.Add(cashier);
        await harness.SalesDb.SaveChangesAsync();

        var sCredit = await harness.SalesService.StartSaleAsync(cashier.Id);
        await harness.SalesService.UpdateSaleCustomerAsync(sCredit.Id, customer.Id);
        await harness.SalesService.AddItemAsync(sCredit.Id, prod.Id, 1m, DefaultRate); // $20 > cupo $5
        await Assert.ThrowsAsync<CreditOverLimitRequiresAuthorizationException>(() =>
            harness.SalesService.CompleteCreditSaleAsync(sCredit.Id, new CreditSaleRequest
            {
                ExchangeRate = DefaultRate
            }, actingUserId: cashier.Id));
        var creditSale = await harness.SalesDb.Sales.AsNoTracking().SingleAsync(s => s.Id == sCredit.Id);
        Assert.Null(creditSale.InvoiceNumber);
    }

    // ------------------------------------------------------------------
    // 8. Per-method cash-out validation on chosen physical method
    // ------------------------------------------------------------------

    [Fact]
    public async Task RefundAdvanceCash_ChosenMethodWithoutBalance_IsRejectedWithoutNegativeMethodBalance()
    {
        using var harness = new Lote5Harness();
        var (_, customer, admin) = await harness.SeedAsync(priceUsd: 10m);
        harness.SalesDb.PaymentMethods.Add(new PaymentMethod
        {
            Id = 9,
            Name = "Efectivo Bs.S Caja 2",
            IsCash = true,
            IsActive = true,
            IsDeleted = false,
            Currency = "Bs.S",
            DisplayOrder = 9
        });
        await harness.SalesDb.SaveChangesAsync();

        var session = await harness.Drawer.OpenSessionAsync(
            1000m,
            DefaultRate,
            openingBalanceUsd: 100m,
            requestedMethodBalances: new List<OpenSessionMethodBalanceRequest>
            {
                new() { PaymentMethodId = 2, OpeningAmount = 1000m },
                new() { PaymentMethodId = 9, OpeningAmount = 0m }
            });

        await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = 4,
            Amount = 100m
        }, admin.Id);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.CreditService.RefundAdvanceCashAsync(customer.Id, new RefundCustomerAdvanceRequest
            {
                Currency = "VES",
                Amount = 100m,
                DispensedCashPaymentMethodId = 9,
                Reason = "Retiro desde método sin saldo"
            }, admin.Id, admin.Id));

        Assert.Contains("Efectivo físico insuficiente", ex.Message);

        var balances = await harness.Drawer.GetPhysicalMethodBalancesAsync(session.Id);
        Assert.Equal(1000m, balances.Single(balance => balance.PaymentMethodId == 2).CurrentBalance);
        Assert.Equal(0m, balances.Single(balance => balance.PaymentMethodId == 9).CurrentBalance);
        Assert.Equal(0, await harness.SalesDb.CashTransactions.CountAsync(t => t.Source == CashTransactionSource.CustomerAdvanceRefund));
        var lot = await harness.SalesDb.CustomerCreditLots.AsNoTracking().SingleAsync(candidate => candidate.CustomerId == customer.Id);
        Assert.Equal(100m, lot.RemainingAmount);
    }
}
