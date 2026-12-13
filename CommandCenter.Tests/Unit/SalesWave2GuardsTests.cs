using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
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
/// Audit Round 3 Wave 2 (S1/S2): post-commit detach isolation and the unified
/// 100%-paid Hold completion (rounding adjustment, cash-advance snapshot filter,
/// stock userId) shared with the checkout completion.
/// </summary>
public class SalesWave2GuardsTests
{
    private const int TestActorId = 42;

    private static SalesDbContext NewInMemoryDb(string name) =>
        new(new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(x => x.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private static Mock<IInventoryService> CreateInventoryMock(params SaleProductInfoDto[] products)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(products.ToList());
        inventory.Setup(i => i.EnrollInTransactionAsync(It.IsAny<System.Data.Common.DbTransaction>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        inventory.Setup(i => i.DetachFromTransactionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        inventory.Setup(i => i.UpdateStockBatchAsync(
                It.IsAny<IEnumerable<StockDeductionRequest>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return inventory;
    }

    private static Mock<ICashDrawerService> CreateCashDrawerMock()
    {
        var mock = new Mock<ICashDrawerService>();
        mock.Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        return mock;
    }

    private static SalesService CreateService(
        SalesDbContext context,
        IInventoryService inventory,
        IDomainEventDispatcher? dispatcher = null) =>
        new(
            context,
            inventory,
            dispatcher ?? new Mock<IDomainEventDispatcher>().Object,
            CreateCashDrawerMock().Object,
            new Mock<ISystemSettingsService>().Object);

    private static SaleProductInfoDto NormalProduct() => new()
    {
        Id = 10,
        Name = "Producto Normal",
        PriceUSD = 10m,
        PriceRetailUSD = 10m,
        IsActive = true
    };

    private static SaleProductInfoDto CashAdvanceProduct() => new()
    {
        Id = 11,
        Name = "Adelanto Efectivo",
        PriceUSD = 0m,
        PriceRetailUSD = 0m,
        IsActive = true,
        IsCashAdvance = true
    };

    [Fact]
    public async Task HoldSaleAsync_FullyPaidAppliesRoundingAdjustmentExcludesCashAdvanceFromSnapshotAndPassesUserIdToStock()
    {
        using var context = NewInMemoryDb(Guid.NewGuid().ToString());
        context.Customers.Add(new Customer { Id = 5, Name = "Maria Perez", CedulaOrRif = "V-11223344", IsDefault = false });
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true, IsActive = true, Currency = "USD" });

        var sale = new Sale { Id = 1, Status = SaleStatus.Pending, TotalUSD = 10m, TotalBsS = 500m, AppliedRate = 50m };
        sale.Items.Add(new SaleItem { Id = 1, ProductId = 10, ProductName = "Producto Normal", Quantity = 1m, UnitPrice = 10m, UnitPriceBsS = 500m, Subtotal = 10m, SubtotalBsS = 500m });
        sale.Items.Add(new SaleItem { Id = 2, ProductId = 11, ProductName = "Adelanto Efectivo", Quantity = 1m, UnitPrice = 0m, UnitPriceBsS = 0m, Subtotal = 0m, SubtotalBsS = 0m });
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var inventory = CreateInventoryMock(NormalProduct(), CashAdvanceProduct());
        List<StockDeductionRequest>? capturedDeductions = null;
        string? capturedUserId = null;
        inventory.Setup(i => i.UpdateStockBatchAsync(
                It.IsAny<IEnumerable<StockDeductionRequest>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<StockDeductionRequest>, string?, bool, CancellationToken>(
                (items, userId, _, _) => { capturedDeductions = items.ToList(); capturedUserId = userId; })
            .Returns(Task.CompletedTask);

        SaleMadeEvent? capturedEvent = null;
        var dispatcher = new Mock<IDomainEventDispatcher>();
        dispatcher.Setup(d => d.DispatchAsync(It.IsAny<SaleMadeEvent>(), It.IsAny<CancellationToken>()))
            .Callback<SaleMadeEvent, CancellationToken>((e, _) => capturedEvent = e)
            .Returns(Task.CompletedTask);

        var service = CreateService(context, inventory.Object, dispatcher.Object);
        var result = await service.HoldSaleAsync(1, new HoldSaleRequestDto
        {
            CustomerId = 5,
            ExchangeRate = 50m,
            InitialPayment = new AddPaymentRequestDto
            {
                PaymentMethodId = 1,
                AmountUSD = 10m,
                AmountBsS = 500.40m,
                ExchangeRate = 50m
            }
        }, actingUserId: TestActorId);

        Assert.Equal("Completed", result.Status);

        context.ChangeTracker.Clear();
        var persisted = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == 1);
        Assert.Equal(0.40m, persisted.RoundingAdjustment);

        var deduction = Assert.Single(capturedDeductions!);
        Assert.Equal(10, deduction.ProductId);
        Assert.Equal(-1m, deduction.QuantityChange);
        Assert.Equal(TestActorId.ToString(), capturedUserId);

        Assert.NotNull(capturedEvent);
        var snapshotItem = Assert.Single(capturedEvent!.Items);
        Assert.Equal(10, snapshotItem.ProductId);
        Assert.Equal(1m, snapshotItem.Quantity);
    }

    [Fact]
    public async Task HoldSaleAsync_PostCommitDetachFailure_DoesNotThrowOrRollBackAndUsesCancellationTokenNone()
    {
        var db = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var context = db.context;
        using var connection = db.connection;

        // The shared SQLite template is pre-seeded (payment methods 1..5); only add rows that are missing.
        if (!await context.Customers.AnyAsync(c => c.Id == 5))
        {
            context.Customers.Add(new Customer { Id = 5, Name = "Maria Perez", CedulaOrRif = "V-11223344", IsDefault = false });
        }
        if (!await context.PaymentMethods.AnyAsync(p => p.Id == 1))
        {
            context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true, IsActive = true, Currency = "USD" });
        }

        var sale = new Sale { Id = 1, Status = SaleStatus.Pending, TotalUSD = 10m, TotalBsS = 500m, AppliedRate = 50m };
        sale.Items.Add(new SaleItem { Id = 1, ProductId = 10, ProductName = "Producto Normal", Quantity = 1m, UnitPrice = 10m, UnitPriceBsS = 500m, Subtotal = 10m, SubtotalBsS = 500m });
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var inventory = CreateInventoryMock(NormalProduct());
        CancellationToken capturedDetachToken = default;
        bool detachObserved = false;
        inventory.Setup(i => i.DetachFromTransactionAsync(It.IsAny<CancellationToken>()))
            .Callback<CancellationToken>(t => { capturedDetachToken = t; detachObserved = true; })
            .ThrowsAsync(new InvalidOperationException("detach boom"));

        var service = CreateService(context, inventory.Object);
        using var cts = new CancellationTokenSource();
        var result = await service.HoldSaleAsync(1, new HoldSaleRequestDto
        {
            CustomerId = 5,
            ExchangeRate = 50m,
            // Non-cash tender (template method 2): no CashTransaction row, so no cash-session FK needed.
            InitialPayment = new AddPaymentRequestDto
            {
                PaymentMethodId = 2,
                AmountUSD = 10m,
                AmountBsS = 500m,
                ExchangeRate = 50m
            }
        }, actingUserId: TestActorId, cancellationToken: cts.Token);

        Assert.Equal("Completed", result.Status);
        Assert.True(detachObserved);
        Assert.False(capturedDetachToken.CanBeCanceled);

        context.ChangeTracker.Clear();
        var persisted = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == 1);
        Assert.Equal(SaleStatus.Completed, persisted.Status);
    }
}
