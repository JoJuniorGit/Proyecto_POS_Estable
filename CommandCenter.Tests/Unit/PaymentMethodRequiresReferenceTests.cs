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
using Core.Interfaces;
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
using SalesPaymentInfo = Sales.Module.Interfaces.PaymentInfo;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Backend single-source-of-truth regression for PaymentMethod.RequiresReference across payment
/// writes (S1-S3, S7): missing/whitespace rejection with the method name, trimmed persistence,
/// non-cash electronic methods with the flag off, and cash/custom methods with the flag on.
/// </summary>
public class PaymentMethodRequiresReferenceTests
{
    private static SalesDbContext CreateSalesContext()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .ConfigureWarnings(x => x.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new SalesDbContext(options);
    }

    private static (SalesService Service, Mock<ICashDrawerService> Drawer, Mock<IInventoryService> Inventory) CreateSalesService(
        SalesDbContext context,
        decimal rate = 50m)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rate);

        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(d => d.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        drawer.Setup(d => d.LockOpenSessionForWriteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        drawer.Setup(d => d.GetActiveSessionHeaderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionHeaderDto { Id = 1, Status = CashDrawerStatus.Open });

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string?>());

        var service = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer.Object,
            settings.Object);
        return (service, drawer, inventory);
    }

    private static async Task<Sale> SeedPendingSaleAsync(SalesDbContext context, decimal totalUsd = 100m)
    {
        var sale = new Sale
        {
            TotalUSD = totalUsd,
            Subtotal = totalUsd,
            AppliedRate = 50m,
            TotalBsS = totalUsd * 50m,
            SubtotalBsS = totalUsd * 50m,
            Status = SaleStatus.Pending
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        return sale;
    }

    // ---------------------------------------------------------------- helper-level contract

    [Fact]
    public void NormalizeAndValidateReference_RequiresReferenceTrue_RejectsBlankWithMethodName()
    {
        var method = new PaymentMethod { Name = "Pago Móvil", RequiresReference = true };

        var missing = Assert.Throws<ArgumentException>(() =>
            PaymentValidationHelper.NormalizeAndValidateReference(method, null));
        Assert.Contains("Pago Móvil", missing.Message);
        Assert.Contains("requiere un número de referencia", missing.Message);

        var whitespace = Assert.Throws<ArgumentException>(() =>
            PaymentValidationHelper.NormalizeAndValidateReference(method, "   "));
        Assert.Contains("Pago Móvil", whitespace.Message);
        Assert.Contains("requiere un número de referencia", whitespace.Message);
    }

    [Fact]
    public void NormalizeAndValidateReference_RequiresReferenceTrue_TrimsPaddedAndRejectsShort()
    {
        var method = new PaymentMethod { Name = "Transferencia", RequiresReference = true };

        Assert.Equal("REF-123", PaymentValidationHelper.NormalizeAndValidateReference(method, "  REF-123  "));

        var shortEx = Assert.Throws<ArgumentException>(() =>
            PaymentValidationHelper.NormalizeAndValidateReference(method, " 1234 "));
        Assert.Contains("Transferencia", shortEx.Message);
        Assert.Contains("5", shortEx.Message);
    }

    [Fact]
    public void NormalizeAndValidateReference_RequiresReferenceFalse_AllowsBlankAndPreservesTrimmedOptional()
    {
        var electronicWithoutFlag = new PaymentMethod { Name = "Pago Móvil", IsCash = false, RequiresReference = false };
        Assert.Null(PaymentValidationHelper.NormalizeAndValidateReference(electronicWithoutFlag, null));
        Assert.Null(PaymentValidationHelper.NormalizeAndValidateReference(electronicWithoutFlag, "   "));
        Assert.Equal("REF-9", PaymentValidationHelper.NormalizeAndValidateReference(electronicWithoutFlag, "  REF-9  "));

        var cashWithFlag = new PaymentMethod { Name = "Efectivo Especial", IsCash = true, RequiresReference = true };
        var ex = Assert.Throws<ArgumentException>(() =>
            PaymentValidationHelper.NormalizeAndValidateReference(cashWithFlag, "  "));
        Assert.Contains("Efectivo Especial", ex.Message);
        Assert.Contains("requiere un número de referencia", ex.Message);
    }

    // ---------------------------------------------------------------- POS checkout / credit down payments

    [Fact]
    public async Task Checkout_RequiredMethod_MissingReferenceRejected_AndPaddedReferencePersistedTrimmed()
    {
        using var context = CreateSalesContext();
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 1,
            Name = "Transferencia",
            IsCash = false,
            IsActive = true,
            RequiresReference = true,
            Currency = "VES",
            DisplayOrder = 1
        });
        var sale = await SeedPendingSaleAsync(context);
        var (service, _, _) = CreateSalesService(context);

        var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CompleteSaleAsync(
                sale.Id,
                50m,
                new[] { new SalesPaymentInfo(1, 100m, 5000m, "   ") }));
        Assert.Contains("Transferencia", missing.Message);
        Assert.Contains("requiere un número de referencia", missing.Message);
        Assert.False(await context.SalePayments.AsNoTracking().AnyAsync());

        await service.CompleteSaleAsync(
            sale.Id,
            50m,
            new[] { new SalesPaymentInfo(1, 100m, 5000m, "  REF-123  ") });

        var payment = await context.SalePayments.AsNoTracking().SingleAsync();
        Assert.Equal("REF-123", payment.ReferenceNumber);
    }

    [Fact]
    public async Task Checkout_NonCashMethodNamedPagoMovil_WithFlagFalse_AllowsBlankReference()
    {
        using var context = CreateSalesContext();
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 2,
            Name = "Pago Móvil",
            IsCash = false,
            IsActive = true,
            RequiresReference = false,
            Currency = "VES",
            DisplayOrder = 2
        });
        var sale = await SeedPendingSaleAsync(context);
        var (service, _, _) = CreateSalesService(context);

        await service.CompleteSaleAsync(
            sale.Id,
            50m,
            new[] { new SalesPaymentInfo(2, 100m, 5000m, null) });

        var payment = await context.SalePayments.AsNoTracking().SingleAsync();
        Assert.Null(payment.ReferenceNumber);
    }

    [Fact]
    public async Task Checkout_CashMethodWithFlagTrue_RequiresReference()
    {
        using var context = CreateSalesContext();
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 3,
            Name = "Efectivo Especial",
            IsCash = true,
            IsActive = true,
            RequiresReference = true,
            Currency = "VES",
            DisplayOrder = 3
        });
        var sale = await SeedPendingSaleAsync(context);
        var (service, _, _) = CreateSalesService(context);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CompleteSaleAsync(
                sale.Id,
                50m,
                new[] { new SalesPaymentInfo(3, 100m, 5000m, null) }));

        Assert.Contains("Efectivo Especial", ex.Message);
        Assert.Contains("requiere un número de referencia", ex.Message);
        Assert.False(await context.SalePayments.AsNoTracking().AnyAsync());
    }

    // ---------------------------------------------------------------- pending orders / partial payments

    [Fact]
    public async Task PendingOrderPayment_RequiresReference_RejectsBlankAndPersistsTrimmed()
    {
        using var context = CreateSalesContext();
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 1,
            Name = "Pago Móvil",
            IsCash = false,
            IsActive = true,
            RequiresReference = true,
            Currency = "VES",
            DisplayOrder = 1
        });
        var sale = new Sale
        {
            TotalUSD = 100m,
            Subtotal = 100m,
            AppliedRate = 50m,
            TotalBsS = 5000m,
            SubtotalBsS = 5000m,
            Status = SaleStatus.OnHold,
            ClaimedByUserId = 7,
            ClaimAction = SaleClaimAction.Editing,
            ClaimedByUserName = "Cajero",
            ClaimedAtUtc = DateTime.UtcNow
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        var (service, _, _) = CreateSalesService(context);

        var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.AddPaymentToHoldSaleAsync(
                sale.Id,
                new AddPaymentRequestDto
                {
                    PaymentMethodId = 1,
                    AmountUSD = 10m,
                    AmountBsS = 500m,
                    ExchangeRate = 50m,
                    ReferenceNumber = "   "
                },
                actingUserId: 7));
        Assert.Contains("Pago Móvil", missing.Message);
        Assert.Contains("requiere un número de referencia", missing.Message);
        Assert.False(await context.SalePayments.AsNoTracking().AnyAsync());

        await service.AddPaymentToHoldSaleAsync(
            sale.Id,
            new AddPaymentRequestDto
            {
                PaymentMethodId = 1,
                AmountUSD = 10m,
                AmountBsS = 500m,
                ExchangeRate = 50m,
                ReferenceNumber = "  REF-123  "
            },
            actingUserId: 7);

        var payment = await context.SalePayments.AsNoTracking().SingleAsync(p => p.SaleId == sale.Id);
        Assert.Equal("REF-123", payment.ReferenceNumber);
    }

    // ---------------------------------------------------------------- credit receivable payments

    [Fact]
    public async Task CreditReceivablePayment_RequiresReference_RejectsBlankAndPersistsTrimmed()
    {
        using var context = CreateSalesContext();
        context.Customers.Add(new Customer
        {
            Id = 2,
            Name = "Cliente CxC",
            CedulaOrRif = "V-12345678",
            Phone = "04140000000",
            IsActive = true
        });
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 10,
            Name = "Pago Móvil",
            IsCash = false,
            IsActive = true,
            RequiresReference = true,
            Currency = "VES",
            DisplayOrder = 10
        });
        var sale = new Sale
        {
            CustomerId = 2,
            CustomerName = "Cliente CxC",
            CustomerCedula = "V-12345678",
            Status = SaleStatus.Completed,
            AppliedRate = 50m,
            TotalUSD = 50m,
            Subtotal = 50m,
            TotalBsS = 2500m,
            SubtotalBsS = 2500m
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        context.Receivables.Add(new Receivable
        {
            SaleId = sale.Id,
            CustomerId = 2,
            OriginalUSD = 50m,
            BalanceUSD = 50m,
            OriginalBsS = 2500m,
            HistoricalRate = 50m,
            IssuedAtUtc = DateTime.UtcNow,
            DueDateUtc = DateTime.UtcNow.AddDays(30),
            Status = ReceivableStatus.Vigente
        });
        await context.SaveChangesAsync();
        var (service, _, _) = CreateSalesService(context);

        var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RegisterCreditPaymentAsync(new CreditPaymentRequest
            {
                CustomerId = 2,
                AmountUSD = 10m,
                PaymentMethodId = 10,
                ReferenceNumber = "  "
            }));
        Assert.Contains("Pago Móvil", missing.Message);
        Assert.Contains("requiere un número de referencia", missing.Message);
        Assert.False(await context.ReceivablePayments.AsNoTracking().AnyAsync());

        var result = await service.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = 2,
            AmountUSD = 10m,
            PaymentMethodId = 10,
            ReferenceNumber = "  REF-123  "
        });

        Assert.Equal("REF-123", result.ReferenceNumber);
        var persisted = await context.ReceivablePayments.AsNoTracking().SingleAsync();
        Assert.Equal("REF-123", persisted.ReferenceNumber);
    }

    // ---------------------------------------------------------------- returns / refunds

    [Fact]
    public async Task SalesReturnRefund_RequiredMethod_RejectsBlankAndPersistsTrimmedReference()
    {
        var (salesDb, salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var inventoryDb = TestDatabaseFactory.CreateInventoryDbContext("pm_ref_return_" + Guid.NewGuid().ToString("N"));
        try
        {
            inventoryDb.Database.EnsureCreated();
            const decimal rate = 50m;
            var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
            inventoryDb.ExchangeRateHistory.Add(new ExchangeRateHistory { Date = today, Rate = rate, UpdatedAt = DateTime.UtcNow });
            var product = new Core.Entities.Product
            {
                SKU = "REF-RET-1",
                Name = "Producto devolución",
                CostPriceUSD = 4m,
                PriceUSD = 10m,
                PriceRetailUSD = 10m,
                PriceBsS = 500m,
                StockQuantity = 10m,
                IsActive = true
            };
            inventoryDb.Products.Add(product);
            await inventoryDb.SaveChangesAsync();

            var settings = new Mock<ISystemSettingsService>();
            var values = new Dictionary<string, string?>
            {
                [SettingKeys.Returns.ReturnWindowDays] = "0",
                [SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0",
                [SettingKeys.AllowNegativeStock] = "False",
                [SettingKeys.Pricing.DefaultCashBsRoundingRule] = "ExactMath"
            };
            settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
                .ReturnsAsync((string key) => values.GetValueOrDefault(key));
            settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(key => key, key => values.GetValueOrDefault(key)));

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

            var inventoryService = new InventoryService(
                inventoryDb,
                cache: new MemoryCache(new MemoryCacheOptions()));
            var drawer = new CashDrawerService(salesDb, profile.Object);
            await drawer.OpenSessionAsync(1000m, rate);

            var admin = new User
            {
                Id = 9,
                Name = "Admin Ref",
                FullName = "Admin Ref",
                Cedula = "V-99999999",
                Username = "adminref",
                PasswordHash = "x",
                Role = UserRole.Admin,
                IsActive = true
            };
            var customer = new Customer
            {
                Id = 7,
                Name = "Cliente Devolución",
                CedulaOrRif = "V-12345678",
                Phone = "04140000000",
                IsActive = true
            };
            salesDb.Users.Add(admin);
            salesDb.Customers.Add(customer);
            salesDb.PaymentMethods.Add(new PaymentMethod
            {
                Id = 90,
                Name = "Transferencia / Pago Móvil",
                IsCash = false,
                IsActive = true,
                RequiresReference = true,
                AllowsRefundPayout = true,
                Currency = "Bs.S",
                DisplayOrder = 90
            });
            var sale = new Sale
            {
                InvoiceNumber = 900,
                CustomerId = customer.Id,
                CustomerName = customer.Name,
                CustomerCedula = customer.CedulaOrRif,
                CashierId = admin.Id,
                Date = DateTime.UtcNow,
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                DeliveryStatus = SaleDeliveryStatus.Delivered,
                AppliedRate = rate,
                Subtotal = 30m,
                TotalUSD = 30m,
                SubtotalBsS = 1500m,
                TotalBsS = 1500m,
                FinalPaidAmountBsS = 1500m,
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
                        UnitCostUSD = 4m,
                        UnitCostLocal = 200m
                    }
                }
            };
            salesDb.Sales.Add(sale);
            await salesDb.SaveChangesAsync();
            salesDb.SalePayments.Add(new SalePayment
            {
                SaleId = sale.Id,
                PaymentMethodId = 1,
                Amount = 30m,
                AmountBsS = 1500m,
                ExchangeRate = rate,
                CreatedAt = DateTime.UtcNow.AddMinutes(-5)
            });
            await salesDb.SaveChangesAsync();

            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rate);
            var returnService = new SalesReturnService(
                salesDb,
                inventoryService,
                drawer,
                Mock.Of<ICustomerCreditService>(),
                settings.Object,
                profile.Object,
                todayRateProvider: rateProvider.Object);

            int itemId = sale.Items.Single().Id;
            CreateSalesReturnRequest BuildRequest(string? reference) => new()
            {
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                RefundPayoutMethodId = 90,
                RefundReferenceNumber = reference,
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemId, GoodConditionQty = 2m } }
            };

            var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
                returnService.ExecuteReturnAsync(sale.Id, BuildRequest("   "), admin.Id, admin.Id));
            Assert.Contains("Transferencia / Pago Móvil", missing.Message);
            Assert.Contains("requiere un número de referencia", missing.Message);
            Assert.False(await salesDb.SalesReturns.AsNoTracking().AnyAsync());

            salesDb.ChangeTracker.Clear();
            var result = await returnService.ExecuteReturnAsync(sale.Id, BuildRequest("  REF-123  "), admin.Id, admin.Id);

            Assert.Equal("REF-123", result.RefundReferenceNumber);
            var refundTx = await salesDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.Id == result.CashTransactionId!.Value);
            Assert.Equal("REF-123", refundTx.ReferenceNumber);
        }
        finally
        {
            salesDb.Dispose();
            salesConnection.Dispose();
        }
    }

    // ---------------------------------------------------------------- cash advances

    [Fact]
    public async Task CashAdvance_RequiredReceiverMethod_RejectsBlankAndPersistsTrimmedReference()
    {
        using var context = CreateSalesContext();
        context.PaymentMethods.AddRange(
            new PaymentMethod
            {
                Id = 1,
                Name = "Efectivo",
                IsCash = true,
                IsActive = true,
                RequiresReference = false,
                Currency = "Bs.S",
                DisplayOrder = 1
            },
            new PaymentMethod
            {
                Id = 4,
                Name = "Pago Móvil",
                IsCash = false,
                IsActive = true,
                RequiresReference = true,
                Currency = "Bs.S",
                DisplayOrder = 4
            });
        await context.SaveChangesAsync();

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        inventory.Setup(i => i.GetCashAdvanceProductAsync())
            .ReturnsAsync(new SaleProductInfoDto { Id = 1, Name = "Adelanto de Efectivo", IsCashAdvance = true });
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync("5");

        var drawer = new CashDrawerService(context);
        var salesService = new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            settings.Object);
        var session = await drawer.OpenSessionAsync(2000m, 50m);
        var coordinator = new CashAdvanceCoordinator(context, salesService, drawer, settings.Object);

        var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
            coordinator.ProcessAsync(
                sessionId: session.Id,
                requestedAmountLocal: 1000m,
                paymentMethodId: 4,
                paymentMethodName: "Pago Móvil",
                isTransfer: true,
                exchangeRate: 50m));
        Assert.Contains("Pago Móvil", missing.Message);
        Assert.Contains("requiere un número de referencia", missing.Message);
        Assert.False(await context.SalePayments.AsNoTracking().AnyAsync());

        var result = await coordinator.ProcessAsync(
            sessionId: session.Id,
            requestedAmountLocal: 1000m,
            paymentMethodId: 4,
            paymentMethodName: "Pago Móvil",
            isTransfer: true,
            exchangeRate: 50m,
            referenceNumber: "  REF-123  ");

        Assert.NotNull(result.RelatedSaleId);
        var payment = await context.SalePayments.AsNoTracking()
            .SingleAsync(candidate => candidate.SaleId == result.RelatedSaleId);
        Assert.Equal("REF-123", payment.ReferenceNumber);
    }

    // ---------------------------------------------------------------- cash drawer manual income/expense

    [Fact]
    public async Task CashDrawerManualMovement_RequiredMethod_RejectsBlankAndPersistsTrimmedReference()
    {
        using var context = CreateSalesContext();
        context.PaymentMethods.Add(new PaymentMethod
        {
            Id = 1,
            Name = "Efectivo Especial",
            IsCash = true,
            IsActive = true,
            RequiresReference = true,
            Currency = "Bs.S",
            DisplayOrder = 1
        });
        await context.SaveChangesAsync();

        var drawer = new CashDrawerService(context);
        var session = await drawer.OpenSessionAsync(1000m, 50m);

        var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
            drawer.AddTransactionWithReferenceAsync(
                session.Id,
                CashTransactionType.Income,
                CashTransactionSource.CashIn,
                100m,
                2m,
                50m,
                "Ingreso manual",
                referenceNumber: null,
                paymentMethodId: 1));
        Assert.Contains("Efectivo Especial", missing.Message);
        Assert.Contains("requiere un número de referencia", missing.Message);

        var created = await drawer.AddTransactionWithReferenceAsync(
            session.Id,
            CashTransactionType.Income,
            CashTransactionSource.CashIn,
            100m,
            2m,
            50m,
            "Ingreso manual",
            referenceNumber: "  REF-123  ",
            paymentMethodId: 1);

        Assert.Equal("REF-123", created.ReferenceNumber);
        var persisted = await context.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.Id == created.Id);
        Assert.Equal("REF-123", persisted.ReferenceNumber);
    }

    // ---------------------------------------------------------------- petty cash

    [Fact]
    public async Task PettyCashExpense_RequiredCashMethod_RejectsBlankAndPersistsTrimmedReference()
    {
        var (salesDb, salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        try
        {
            var cash = await salesDb.PaymentMethods.FirstAsync(method => method.Id == 1);
            cash.Name = "Efectivo Bs.S";
            cash.IsCash = true;
            cash.IsActive = true;
            cash.IsDeleted = false;
            cash.Currency = "Bs.S";
            cash.RequiresReference = true;
            await salesDb.SaveChangesAsync();

            var inventory = new Mock<IInventoryService>();
            inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
            var settings = new Mock<ISystemSettingsService>();
            settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
            var drawer = new CashDrawerService(salesDb);
            await drawer.OpenSessionAsync(1000m, 50m);
            var service = new PettyCashService(salesDb, drawer, inventory.Object, settings.Object);

            var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
                service.RegisterAsync(new PettyCashExpenseRequest
                {
                    Currency = PettyCashCurrency.BsS,
                    Amount = 100m,
                    Category = PettyCashCategory.InsumosLimpieza,
                    Concept = "Compra de prueba",
                    Beneficiary = "Proveedor Prueba",
                    ReferenceNumber = "   "
                }, actingUserId: 1, actingRole: UserRole.Admin));
            Assert.Contains("Efectivo Bs.S", missing.Message);
            Assert.Contains("requiere un número de referencia", missing.Message);
            Assert.False(await salesDb.PettyCashExpenses.AsNoTracking().AnyAsync());

            var created = await service.RegisterAsync(new PettyCashExpenseRequest
            {
                Currency = PettyCashCurrency.BsS,
                Amount = 100m,
                Category = PettyCashCategory.InsumosLimpieza,
                Concept = "Compra de prueba",
                Beneficiary = "Proveedor Prueba",
                ReferenceNumber = "  REF-123  "
            }, actingUserId: 1, actingRole: UserRole.Admin);

            Assert.Equal("REF-123", created.ReferenceNumber);
            var movement = await salesDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.Source == CashTransactionSource.PettyCashExpense);
            Assert.Equal("REF-123", movement.ReferenceNumber);
        }
        finally
        {
            salesDb.Dispose();
            salesConnection.Dispose();
        }
    }

    [Fact]
    public async Task PettyCashExpense_OptionalReferenceMethod_AllowsBlankStoresEmpty_AndTrimsPaddedOptionalReference()
    {
        var (salesDb, salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        try
        {
            var cash = await salesDb.PaymentMethods.FirstAsync(method => method.Id == 1);
            cash.Name = "Efectivo Bs.S";
            cash.IsCash = true;
            cash.IsActive = true;
            cash.IsDeleted = false;
            cash.Currency = "Bs.S";
            cash.RequiresReference = false;
            await salesDb.SaveChangesAsync();

            var inventory = new Mock<IInventoryService>();
            inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
            var settings = new Mock<ISystemSettingsService>();
            settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
            var drawer = new CashDrawerService(salesDb);
            await drawer.OpenSessionAsync(1000m, 50m);
            var service = new PettyCashService(salesDb, drawer, inventory.Object, settings.Object);

            var blank = await service.RegisterAsync(new PettyCashExpenseRequest
            {
                Currency = PettyCashCurrency.BsS,
                Amount = 100m,
                Category = PettyCashCategory.InsumosLimpieza,
                Concept = "Compra sin referencia",
                Beneficiary = "Proveedor Prueba",
                ReferenceNumber = "   "
            }, actingUserId: 1, actingRole: UserRole.Admin);

            Assert.Equal(string.Empty, blank.ReferenceNumber);
            var blankExpense = await salesDb.PettyCashExpenses.AsNoTracking()
                .SingleAsync(expense => expense.Id == blank.Id);
            Assert.Equal(string.Empty, blankExpense.ReferenceNumber);
            var blankMovement = await salesDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.Id == blank.CashTransactionId!.Value);
            Assert.Equal(string.Empty, blankMovement.ReferenceNumber);

            var padded = await service.RegisterAsync(new PettyCashExpenseRequest
            {
                Currency = PettyCashCurrency.BsS,
                Amount = 100m,
                Category = PettyCashCategory.InsumosLimpieza,
                Concept = "Compra con referencia",
                Beneficiary = "Proveedor Prueba",
                ReferenceNumber = "  REF-123  "
            }, actingUserId: 1, actingRole: UserRole.Admin);

            Assert.Equal("REF-123", padded.ReferenceNumber);
            var paddedExpense = await salesDb.PettyCashExpenses.AsNoTracking()
                .SingleAsync(expense => expense.Id == padded.Id);
            Assert.Equal("REF-123", paddedExpense.ReferenceNumber);
            var paddedMovement = await salesDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.Id == padded.CashTransactionId!.Value);
            Assert.Equal("REF-123", paddedMovement.ReferenceNumber);
        }
        finally
        {
            salesDb.Dispose();
            salesConnection.Dispose();
        }
    }

    // ---------------------------------------------------------------- customer advances / advance refunds

    [Fact]
    public async Task CustomerAdvance_RequiresFlaggedMethod_TrimsReference_AndAdvanceRefundHonorsMethodFlag()
    {
        var (salesDb, salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        try
        {
            var cash = await salesDb.PaymentMethods.FirstAsync(method => method.Id == 1);
            cash.Name = "Efectivo Bs.S";
            cash.IsCash = true;
            cash.IsActive = true;
            cash.IsDeleted = false;
            cash.Currency = "Bs.S";
            cash.RequiresReference = false;
            salesDb.PaymentMethods.Add(new PaymentMethod
            {
                Id = 4,
                Name = "Pago Móvil",
                IsCash = false,
                IsActive = true,
                RequiresReference = true,
                Currency = "Bs.S",
                DisplayOrder = 4
            });
            salesDb.Customers.Add(new Customer
            {
                Id = 2,
                Name = "María Pérez",
                CedulaOrRif = "V-12345678",
                Phone = "04140001122",
                IsActive = true
            });
            salesDb.Users.Add(new User
            {
                Id = 10,
                Name = "Admin Anticipos",
                FullName = "Admin Anticipos",
                Cedula = "V-10000010",
                Username = "adminanticipos",
                PasswordHash = "x",
                Role = UserRole.Admin,
                IsActive = true
            });
            await salesDb.SaveChangesAsync();

            var inventory = new Mock<IInventoryService>();
            inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
            var settings = new Mock<ISystemSettingsService>();
            settings.Setup(s => s.GetSettingAsync(SettingKeys.CustomerCredit.AdvanceExpirationDays)).ReturnsAsync("0");
            settings.Setup(s => s.GetSettingAsync(It.Is<string>(key => key != SettingKeys.CustomerCredit.AdvanceExpirationDays)))
                .ReturnsAsync((string?)null);

            var drawer = new CashDrawerService(salesDb);
            await drawer.OpenSessionAsync(1000m, 50m, openingBalanceUsd: 100m);
            var creditService = new CustomerCreditService(salesDb, drawer, inventory.Object, settings.Object);

            var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
                creditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
                {
                    CustomerId = 2,
                    PaymentMethodId = 4,
                    Amount = 100m,
                    PaymentReference = "   "
                }, actorUserId: 10));
            Assert.Contains("Pago Móvil", missing.Message);
            Assert.Contains("requiere un número de referencia", missing.Message);
            Assert.False(await salesDb.CustomerCreditLots.AsNoTracking().AnyAsync());

            var deposit = await creditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
            {
                CustomerId = 2,
                PaymentMethodId = 4,
                Amount = 100m,
                PaymentReference = "  REF-123  "
            }, actorUserId: 10);
            Assert.Equal("REF-123", deposit.Lot.PaymentReference);
            var depositTx = await salesDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.Source == CashTransactionSource.CustomerAdvance);
            Assert.Equal("REF-123", depositTx.ReferenceNumber);

            // Advance refund with a physical method enforcing RequiresReference rejects blank or
            // whitespace references, accepts a padded reference persisted trimmed, and keeps
            // idempotent replay; with the flag off a blank reference is accepted.
            var cashMethodForRefund = await salesDb.PaymentMethods.FirstAsync(method => method.Id == 1);
            cashMethodForRefund.RequiresReference = true;
            await salesDb.SaveChangesAsync();

            var refundMissing = await Assert.ThrowsAsync<ArgumentException>(() =>
                creditService.RefundAdvanceCashAsync(
                    2,
                    new RefundCustomerAdvanceRequest
                    {
                        Currency = "VES",
                        Amount = 30m,
                        DispensedCashPaymentMethodId = 1,
                        Reason = "Retiro sin referencia"
                    },
                    actorUserId: 10,
                    authorizedByAdminId: 10));
            Assert.Contains("Efectivo Bs.S", refundMissing.Message);
            Assert.Contains("requiere un número de referencia", refundMissing.Message);

            var refundWhitespace = await Assert.ThrowsAsync<ArgumentException>(() =>
                creditService.RefundAdvanceCashAsync(
                    2,
                    new RefundCustomerAdvanceRequest
                    {
                        Currency = "VES",
                        Amount = 30m,
                        DispensedCashPaymentMethodId = 1,
                        Reason = "Retiro referencia vacía",
                        ReferenceNumber = "   "
                    },
                    actorUserId: 10,
                    authorizedByAdminId: 10));
            Assert.Contains("Efectivo Bs.S", refundWhitespace.Message);
            Assert.Contains("requiere un número de referencia", refundWhitespace.Message);

            var refundShort = await Assert.ThrowsAsync<ArgumentException>(() =>
                creditService.RefundAdvanceCashAsync(
                    2,
                    new RefundCustomerAdvanceRequest
                    {
                        Currency = "VES",
                        Amount = 30m,
                        DispensedCashPaymentMethodId = 1,
                        Reason = "Retiro referencia corta",
                        ReferenceNumber = " 1234 "
                    },
                    actorUserId: 10,
                    authorizedByAdminId: 10));
            Assert.Contains("Efectivo Bs.S", refundShort.Message);
            Assert.Contains("5", refundShort.Message);
            Assert.False(await salesDb.CashTransactions.AsNoTracking()
                .AnyAsync(t => t.Source == CashTransactionSource.CustomerAdvanceRefund));

            var refundRequest = new RefundCustomerAdvanceRequest
            {
                Currency = "VES",
                Amount = 30m,
                DispensedCashPaymentMethodId = 1,
                Reason = "Retiro con referencia",
                ReferenceNumber = "  REF-123  ",
                IdempotencyKey = "advance-refund-ref-1"
            };
            var refund = await creditService.RefundAdvanceCashAsync(
                2,
                refundRequest,
                actorUserId: 10,
                authorizedByAdminId: 10);
            Assert.Equal(30m, refund.RefundedAmount);
            Assert.False(refund.IsReplay);
            var refundTx = await salesDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.Id == refund.CashTransactionId);
            Assert.Equal("REF-123", refundTx.ReferenceNumber);

            var replay = await creditService.RefundAdvanceCashAsync(
                2,
                refundRequest,
                actorUserId: 10,
                authorizedByAdminId: 10);
            Assert.True(replay.IsReplay);
            Assert.Equal(refund.CashTransactionId, replay.CashTransactionId);
            Assert.Equal(1, await salesDb.CashTransactions.AsNoTracking()
                .CountAsync(t => t.Source == CashTransactionSource.CustomerAdvanceRefund));

            salesDb.ChangeTracker.Clear();
            var cashMethodForSuccess = await salesDb.PaymentMethods.FirstAsync(method => method.Id == 1);
            cashMethodForSuccess.RequiresReference = false;
            await salesDb.SaveChangesAsync();
            var refundWithoutReference = await creditService.RefundAdvanceCashAsync(
                2,
                new RefundCustomerAdvanceRequest
                {
                    Currency = "VES",
                    Amount = 20m,
                    DispensedCashPaymentMethodId = 1,
                    Reason = "Retiro sin referencia opcional"
                },
                actorUserId: 10,
                authorizedByAdminId: 10);
            Assert.Equal(20m, refundWithoutReference.RefundedAmount);
            Assert.False(refundWithoutReference.IsReplay);
            var refundWithoutReferenceTx = await salesDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.Id == refundWithoutReference.CashTransactionId);
            Assert.Null(refundWithoutReferenceTx.ReferenceNumber);
        }
        finally
        {
            salesDb.Dispose();
            salesConnection.Dispose();
        }
    }

    [Fact]
    public async Task VoidAdvance_HistoricalLotWithoutStoredReference_WhenMethodRequiresReference_StillVoidsAndNormalizesStoredReference()
    {
        var (salesDb, salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        try
        {
            salesDb.PaymentMethods.Add(new PaymentMethod
            {
                Id = 4,
                Name = "Pago Móvil",
                IsCash = false,
                IsActive = true,
                RequiresReference = true,
                Currency = "Bs.S",
                DisplayOrder = 4
            });
            salesDb.Customers.Add(new Customer
            {
                Id = 2,
                Name = "Cliente Histórico",
                CedulaOrRif = "V-12345678",
                Phone = "04140001122",
                IsActive = true
            });
            salesDb.Users.Add(new User
            {
                Id = 10,
                Name = "Admin Anulación",
                FullName = "Admin Anulación",
                Cedula = "V-10000010",
                Username = "adminanulacion",
                PasswordHash = "x",
                Role = UserRole.Admin,
                IsActive = true
            });
            await salesDb.SaveChangesAsync();

            var inventory = new Mock<IInventoryService>();
            var drawer = new CashDrawerService(salesDb);
            var session = await drawer.OpenSessionAsync(1000m, 50m);
            var creditService = new CustomerCreditService(salesDb, drawer, inventory.Object);

            var lotWithoutReference = new CustomerCreditLot
            {
                ReceiptNumber = "ANT-HIST-1",
                CustomerId = 2,
                Currency = "VES",
                OriginType = CustomerCreditOriginType.CashAdvance,
                PaymentMethodId = 4,
                PaymentReference = null,
                ExchangeRateAtCreation = 50m,
                OriginalAmount = 100m,
                RemainingAmount = 100m,
                Status = CustomerCreditLotStatus.Active,
                CreatedByUserId = 10,
                CreatedAtUtc = DateTime.UtcNow,
                CashShiftId = session.Id
            };
            var lotWithPaddedReference = new CustomerCreditLot
            {
                ReceiptNumber = "ANT-HIST-2",
                CustomerId = 2,
                Currency = "VES",
                OriginType = CustomerCreditOriginType.CashAdvance,
                PaymentMethodId = 4,
                PaymentReference = "  HIST-1  ",
                ExchangeRateAtCreation = 50m,
                OriginalAmount = 50m,
                RemainingAmount = 50m,
                Status = CustomerCreditLotStatus.Active,
                CreatedByUserId = 10,
                CreatedAtUtc = DateTime.UtcNow,
                CashShiftId = session.Id
            };
            salesDb.CustomerCreditLots.AddRange(lotWithoutReference, lotWithPaddedReference);
            await salesDb.SaveChangesAsync();

            var voidWithoutReference = await creditService.VoidAdvanceAsync(
                lotWithoutReference.Id,
                new VoidCustomerAdvanceRequest { Reason = "Anulación histórica sin referencia" },
                actorUserId: 10);
            Assert.Equal(CustomerCreditLotStatus.Voided, voidWithoutReference.Lot.Status);
            var voidTx = await salesDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.Id == voidWithoutReference.CashTransactionId!.Value);
            Assert.Null(voidTx.ReferenceNumber);

            var voidWithReference = await creditService.VoidAdvanceAsync(
                lotWithPaddedReference.Id,
                new VoidCustomerAdvanceRequest { Reason = "Anulación histórica con referencia" },
                actorUserId: 10);
            Assert.Equal(CustomerCreditLotStatus.Voided, voidWithReference.Lot.Status);
            var trimmedVoidTx = await salesDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.Id == voidWithReference.CashTransactionId!.Value);
            Assert.Equal("HIST-1", trimmedVoidTx.ReferenceNumber);
        }
        finally
        {
            salesDb.Dispose();
            salesConnection.Dispose();
        }
    }
}
