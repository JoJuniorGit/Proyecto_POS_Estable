using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class SalesFinalizeInventoryGuardTests
{
    private const int ClaimingUserId = 7;

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    private static Mock<IMonetaryProfileService> CreateSingleUsdProfileMock()
    {
        var mock = new Mock<IMonetaryProfileService>();
        mock.Setup(m => m.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MonetaryProfileDto
            {
                Mode = MonetaryMode.Single,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$"
            });
        return mock;
    }

    private static Mock<ICashDrawerService> CreateOpenDrawerMock()
    {
        var mock = new Mock<ICashDrawerService>();
        mock.Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        return mock;
    }

    private static Mock<IInventoryService> CreateInventoryMock(SaleProductInfoDto product)
    {
        var mock = new Mock<IInventoryService>();
        mock.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        mock.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto> { product });
        mock.Setup(i => i.EnrollInTransactionAsync(It.IsAny<DbTransaction>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mock.Setup(i => i.DetachFromTransactionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mock.Setup(i => i.UpdateStockBatchAsync(
                It.IsAny<IEnumerable<StockDeductionRequest>>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return mock;
    }

    private static async Task<(Sale Sale, int PaymentMethodId)> SeedClaimedOnHoldSaleAsync(
        SalesDbContext context,
        decimal rate,
        decimal unitPriceUsd,
        string paymentCurrency)
    {
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var paymentMethod = new PaymentMethod
        {
            Id = 99,
            Name = $"Tarjeta {paymentCurrency}",
            IsCash = false,
            IsActive = true,
            DisplayOrder = 99,
            Currency = paymentCurrency
        };
        context.PaymentMethods.Add(paymentMethod);

        if (!await context.Customers.AnyAsync(c => c.Id == 5))
        {
            context.Customers.Add(new Customer
            {
                Id = 5,
                Name = "Cliente Prueba",
                CedulaOrRif = "V-12345678",
                IsDefault = false,
                IsActive = true
            });
        }

        var sale = new Sale
        {
            Id = 501,
            CustomerId = 5,
            CustomerName = "Cliente Prueba",
            CustomerCedula = "V-12345678",
            Status = SaleStatus.OnHold,
            AppliedRate = rate,
            TotalUSD = unitPriceUsd,
            TotalBsS = unitPriceUsd * rate,
            ClaimedByUserId = ClaimingUserId,
            ClaimedByUserName = "cajero",
            ClaimAction = SaleClaimAction.Checkout,
            ClaimedAtUtc = DateTime.UtcNow,
            Items = new List<SaleItem>
            {
                new SaleItem
                {
                    Id = 1,
                    ProductId = 10,
                    ProductName = "Producto Guard",
                    Quantity = 1m,
                    UnitPrice = unitPriceUsd,
                    UnitPriceBsS = unitPriceUsd * rate,
                    Subtotal = unitPriceUsd,
                    SubtotalBsS = unitPriceUsd * rate
                }
            }
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        return (sale, paymentMethod.Id);
    }

    [Fact]
    public async Task CompleteSaleAsync_WhenInventoryServiceNullOnSqlite_ThrowsBeforeCommittingOrQueuingOutbox()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        await using var ctxScope = context;
        await using var connScope = connection;

        var (sale, paymentMethodId) = await SeedClaimedOnHoldSaleAsync(context, rate: 1m, unitPriceUsd: 10m, paymentCurrency: "USD");

        var service = new SalesService(
            context,
            inventoryService: null!,
            domainEventDispatcher: Mock.Of<IDomainEventDispatcher>(),
            cashDrawerService: CreateOpenDrawerMock().Object,
            settingsService: Mock.Of<ISystemSettingsService>(),
            monetaryProfileService: CreateSingleUsdProfileMock().Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CompleteSaleAsync(
                sale.Id,
                exchangeRate: 1m,
                payments: new[] { new PaymentInfo(paymentMethodId, 10m, 10m, null) },
                actingUserId: ClaimingUserId));

        Assert.Equal("El servicio de inventario no está configurado para finalizar ventas.", ex.Message);

        context.ChangeTracker.Clear();
        var persisted = await context.Sales
            .AsNoTracking()
            .Include(s => s.Payments)
            .SingleAsync(s => s.Id == sale.Id);

        Assert.Equal(SaleStatus.OnHold, persisted.Status);
        Assert.Equal(ClaimingUserId, persisted.ClaimedByUserId);
        Assert.Equal(SaleClaimAction.Checkout, persisted.ClaimAction);
        Assert.Null(persisted.InvoiceNumber);
        Assert.Empty(persisted.Payments);
        Assert.Empty(await context.OutboxMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task CompleteSaleAsync_WhenInventoryServiceNullOnInMemory_ThrowsBeforeMutatingSaleOrQueuingOutbox()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var (sale, paymentMethodId) = await SeedClaimedOnHoldSaleAsync(context, rate: 1m, unitPriceUsd: 10m, paymentCurrency: "USD");

        var service = new SalesService(
            context,
            inventoryService: null!,
            domainEventDispatcher: Mock.Of<IDomainEventDispatcher>(),
            cashDrawerService: CreateOpenDrawerMock().Object,
            settingsService: Mock.Of<ISystemSettingsService>(),
            monetaryProfileService: CreateSingleUsdProfileMock().Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CompleteSaleAsync(
                sale.Id,
                exchangeRate: 1m,
                payments: new[] { new PaymentInfo(paymentMethodId, 10m, 10m, null) },
                actingUserId: ClaimingUserId));

        Assert.Equal("El servicio de inventario no está configurado para finalizar ventas.", ex.Message);
        Assert.Equal(SaleStatus.OnHold, sale.Status);
        Assert.Equal(ClaimingUserId, sale.ClaimedByUserId);
        Assert.Equal(SaleClaimAction.Checkout, sale.ClaimAction);
        Assert.Null(sale.InvoiceNumber);
        Assert.Empty(context.OutboxMessages.Local);
        Assert.Empty(await context.OutboxMessages.ToListAsync());
    }

    [Fact]
    public async Task CompleteSaleAsync_WhenPostCommitSaleMadeEventFails_LogsErrorWithHonestOutboxScope()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var (sale, paymentMethodId) = await SeedClaimedOnHoldSaleAsync(context, rate: 50m, unitPriceUsd: 10m, paymentCurrency: "Bs.S");

        var product = new SaleProductInfoDto
        {
            Id = 10,
            Name = "Producto Guard",
            PriceUSD = 10m,
            PriceRetailUSD = 10m,
            IsActive = true
        };
        var dispatcher = new Mock<IDomainEventDispatcher>();
        dispatcher.Setup(d => d.DispatchAsync(It.IsAny<SaleMadeEvent>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("dispatcher unavailable"));

        var logger = new CapturingLogger<SalesService>();
        var service = new SalesService(
            context,
            CreateInventoryMock(product).Object,
            dispatcher.Object,
            CreateOpenDrawerMock().Object,
            Mock.Of<ISystemSettingsService>(),
            logger: logger);

        int invoiceNumber = await service.CompleteSaleAsync(
            sale.Id,
            exchangeRate: 50m,
            payments: new[] { new PaymentInfo(paymentMethodId, 10m, 500m, null) },
            actingUserId: ClaimingUserId);

        Assert.True(invoiceNumber > 0);
        var errorEntry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("SaleMadeEvent", StringComparison.Ordinal));
        Assert.Contains("SignalR", errorEntry.Message, StringComparison.Ordinal);
        Assert.Contains("SaleCompleted", errorEntry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("SaleMadeEvent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HoldSaleAsync_WhenPostCommitSaleMadeEventFails_LogsErrorWithHonestOutboxScope()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        context.Customers.Add(new Customer
        {
            Id = 5,
            Name = "Cliente Hold",
            CedulaOrRif = "V-87654321",
            IsDefault = false,
            IsActive = true
        });
        var paymentMethod = new PaymentMethod
        {
            Id = 98,
            Name = "Pago Movil Hold",
            IsCash = false,
            IsActive = true,
            DisplayOrder = 98,
            Currency = "Bs.S"
        };
        context.PaymentMethods.Add(paymentMethod);

        var sale = new Sale
        {
            Id = 502,
            Status = SaleStatus.Pending,
            AppliedRate = 50m,
            TotalUSD = 10m,
            TotalBsS = 500m,
            Items = new List<SaleItem>
            {
                new SaleItem
                {
                    Id = 1,
                    ProductId = 10,
                    ProductName = "Producto Hold",
                    Quantity = 1m,
                    UnitPrice = 10m,
                    UnitPriceBsS = 500m,
                    Subtotal = 10m,
                    SubtotalBsS = 500m
                }
            }
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var product = new SaleProductInfoDto
        {
            Id = 10,
            Name = "Producto Hold",
            PriceUSD = 10m,
            PriceRetailUSD = 10m,
            IsActive = true
        };
        var dispatcher = new Mock<IDomainEventDispatcher>();
        dispatcher.Setup(d => d.DispatchAsync(It.IsAny<SaleMadeEvent>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("dispatcher unavailable"));

        var logger = new CapturingLogger<SalesService>();
        var service = new SalesService(
            context,
            CreateInventoryMock(product).Object,
            dispatcher.Object,
            CreateOpenDrawerMock().Object,
            Mock.Of<ISystemSettingsService>(),
            logger: logger);

        var result = await service.HoldSaleAsync(
            sale.Id,
            new HoldSaleRequestDto
            {
                CustomerId = 5,
                ExchangeRate = 50m,
                InitialPayment = new AddPaymentRequestDto
                {
                    PaymentMethodId = paymentMethod.Id,
                    AmountUSD = 10m,
                    AmountBsS = 500m,
                    ExchangeRate = 50m
                }
            },
            actingUserId: ClaimingUserId);

        Assert.Equal("Completed", result.Status);
        var errorEntry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("SaleMadeEvent", StringComparison.Ordinal));
        Assert.Contains("SignalR", errorEntry.Message, StringComparison.Ordinal);
        Assert.Contains("SaleCompleted", errorEntry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("SaleMadeEvent", StringComparison.Ordinal));
    }
}
