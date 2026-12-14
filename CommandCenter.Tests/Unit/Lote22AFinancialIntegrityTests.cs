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
/// Lote 22A (S1/S3): una sola valoración de pagos previos anclada en USD y cierre manual que
/// exige Reporte Z cuando el turno tuvo actividad financiera.
/// </summary>
public class Lote22AFinancialIntegrityTests
{
    private static Mock<ISalesService> CreatePreviewSalesServiceMock(
        int saleId,
        decimal totalUsd,
        decimal appliedRate,
        params SalePaymentDto[] persistedPayments)
    {
        var mock = new Mock<ISalesService>();
        mock.Setup(service => service.GetSaleAsync(saleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto
            {
                Id = saleId,
                TotalUSD = totalUsd,
                AppliedRate = appliedRate,
                Items = new List<SaleItemDto>(),
                Payments = persistedPayments?.ToList() ?? new List<SalePaymentDto>()
            });
        mock.Setup(service => service.ResolveCheckoutRateAsync(saleId, It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, decimal clientRate, CancellationToken _) => clientRate);
        return mock;
    }

    private static (SalesService Service, Mock<ICashDrawerService> Drawer) CreateSalesService(
        SalesDbContext context,
        decimal officialRate)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(service => service.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(officialRate);

        var drawer = new Mock<ICashDrawerService>();
        drawer.Setup(service => service.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        drawer.Setup(service => service.LockOpenSessionForWriteAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        var service = new SalesService(
            context,
            inventory.Object,
            new Mock<IDomainEventDispatcher>().Object,
            drawer.Object,
            settings.Object);

        return (service, drawer);
    }

    private static void SeedPaymentMethods(SalesDbContext context)
    {
        context.PaymentMethods.AddRange(
            new PaymentMethod { Id = 1, Name = "Efectivo USD", Currency = "USD", IsCash = true, IsActive = true },
            new PaymentMethod { Id = 2, Name = "Efectivo Bs.S", Currency = "VES", IsCash = true, IsActive = true },
            new PaymentMethod { Id = 3, Name = "Punto de Venta", Currency = "VES", IsCash = false, IsActive = true });
    }

    [Theory]
    [InlineData(30, 150, 300)]
    [InlineData(50, 250, 500)]
    public async Task Preview_PreviousPaymentAtFrozenRate_IsProjectedToClosingRate(
        decimal closingRate,
        decimal newLocalPayment,
        decimal expectedPaidLocal)
    {
        var mock = CreatePreviewSalesServiceMock(saleId: 100, totalUsd: 10m, appliedRate: 40m);
        var previewService = new CheckoutCalculationService(mock.Object);

        var preview = await previewService.CalculatePreviewAsync(100, new CheckoutPreviewRequest
        {
            ExchangeRate = closingRate,
            Payments = new List<SalePaymentDto>
            {
                // $5 cobrados antes a tasa 40: la pierna Bs.S histórica (200) no se suma encima.
                new() { PaymentMethodId = 1, Amount = 5m, AmountBsS = 200m, ExchangeRate = 40m },
                // Cobro nuevo en Bs.S a la tasa de cierre.
                new() { PaymentMethodId = 2, Amount = 0m, AmountBsS = newLocalPayment, AmountLocal = newLocalPayment }
            }
        });

        Assert.Equal(10m, preview.TotalPaidUSD);
        Assert.Equal(expectedPaidLocal, preview.TotalPaidBsS);
        Assert.Equal(0m, preview.RemainingBalanceUSD);
        Assert.Equal(0m, preview.RemainingBalanceBsS);
        Assert.Equal(0m, preview.ChangeDueUSD);
        Assert.Equal(0m, preview.ChangeDueBsS);
        Assert.True(preview.IsFullyPaid);
    }

    [Theory]
    [InlineData(30, 150, 300)]
    [InlineData(50, 250, 500)]
    public async Task Preview_PersistedLegacyPreviousWithoutRequestExchangeRate_IsProjectedOnce(
        decimal closingRate,
        decimal newLocalPayment,
        decimal expectedPaidLocal)
    {
        // Production wire shape: the persisted row { Amount=0, local=200, ExchangeRate=40 } is
        // returned by GetSaleAsync; the client prepends the same row to the request without its
        // frozen rate. It must be projected once and not counted twice.
        var mock = CreatePreviewSalesServiceMock(
            saleId: 101,
            totalUsd: 10m,
            appliedRate: 40m,
            new SalePaymentDto
            {
                PaymentMethodId = 1,
                Amount = 0m,
                AmountBsS = 200m,
                ExchangeRate = 40m
            });
        var previewService = new CheckoutCalculationService(mock.Object);

        var preview = await previewService.CalculatePreviewAsync(101, new CheckoutPreviewRequest
        {
            ExchangeRate = closingRate,
            Payments = new List<SalePaymentDto>
            {
                // Previous row as sent by production clients: no ExchangeRate.
                new() { PaymentMethodId = 1, Amount = 0m, AmountBsS = 200m },
                // New payment in local currency.
                new() { PaymentMethodId = 2, Amount = 0m, AmountBsS = newLocalPayment, AmountLocal = newLocalPayment }
            }
        });

        Assert.Equal(10m, preview.TotalPaidUSD);
        Assert.Equal(expectedPaidLocal, preview.TotalPaidBsS);
        Assert.Equal(0m, preview.RemainingBalanceUSD);
        Assert.Equal(0m, preview.RemainingBalanceBsS);
        Assert.Equal(0m, preview.ChangeDueUSD);
        Assert.Equal(0m, preview.ChangeDueBsS);
        Assert.True(preview.IsFullyPaid);
    }

    [Theory]
    [InlineData(30, 150, 300)]
    [InlineData(50, 250, 500)]
    public async Task CompleteSale_PreviousPaymentAtFrozenRate_ProjectsToClosingRateWithoutFalseChange(
        decimal closingRate,
        decimal newLocalPayment,
        decimal expectedPaidLocal)
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedPaymentMethods(context);

        var sale = new Sale
        {
            Id = 200,
            Status = SaleStatus.Pending,
            TotalUSD = 10m,
            Subtotal = 10m,
            AppliedRate = 40m,
            TotalBsS = 400m,
            SubtotalBsS = 400m,
            Payments = new List<SalePayment>
            {
                new()
                {
                    PaymentMethodId = 1,
                    Amount = 5m,
                    AmountBsS = 200m,
                    ExchangeRate = 40m,
                    CreatedAt = DateTime.UtcNow.AddHours(-1)
                }
            }
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var (service, drawer) = CreateSalesService(context, officialRate: closingRate);

        await service.CompleteSaleAsync(
            sale.Id,
            closingRate,
            new[] { new PaymentInfo(2, 0m, newLocalPayment, null) });

        var saved = await context.Sales.AsNoTracking().Include(candidate => candidate.Payments)
            .SingleAsync(candidate => candidate.Id == sale.Id);

        Assert.Equal(SaleStatus.Completed, saved.Status);
        Assert.Equal(10m, saved.Payments.Sum(payment => payment.Amount));
        Assert.Equal(expectedPaidLocal, saved.FinalPaidAmountBsS);
        Assert.Equal(0m, saved.RoundingAdjustment);

        // La fila histórica queda intacta; la nueva se persiste a la tasa vigente.
        var previous = Assert.Single(saved.Payments, payment => payment.ExchangeRate == 40m);
        Assert.Equal(5m, previous.Amount);
        Assert.Equal(200m, previous.AmountBsS);

        var current = Assert.Single(saved.Payments, payment => payment.ExchangeRate == closingRate);
        Assert.Equal(5m, current.Amount);
        Assert.Equal(newLocalPayment, current.AmountBsS);

        Assert.Empty(await context.CashTransactions.AsNoTracking()
            .Where(transaction => transaction.SaleId == sale.Id && transaction.Type == CashTransactionType.Expense)
            .ToListAsync());
        drawer.Verify(
            service => service.RecordSaleChangeAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<decimal>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(30, 150, 300)]
    [InlineData(50, 250, 500)]
    public async Task PreviewAndFinalize_PersistedLegacyPreviousWithoutRequestRate_Agree(
        decimal closingRate,
        decimal newLocalPayment,
        decimal expectedPaidLocal)
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        SeedPaymentMethods(context);

        var sale = new Sale
        {
            Id = 201,
            Status = SaleStatus.Pending,
            TotalUSD = 10m,
            Subtotal = 10m,
            AppliedRate = 40m,
            TotalBsS = 400m,
            SubtotalBsS = 400m,
            Payments = new List<SalePayment>
            {
                new()
                {
                    PaymentMethodId = 1,
                    Amount = 0m,
                    AmountBsS = 200m,
                    ExchangeRate = 40m,
                    CreatedAt = DateTime.UtcNow.AddHours(-1)
                }
            }
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var previewMock = CreatePreviewSalesServiceMock(
            saleId: sale.Id,
            totalUsd: 10m,
            appliedRate: 40m,
            new SalePaymentDto
            {
                PaymentMethodId = 1,
                Amount = 0m,
                AmountBsS = 200m,
                ExchangeRate = 40m
            });
        var preview = await new CheckoutCalculationService(previewMock.Object).CalculatePreviewAsync(
            sale.Id,
            new CheckoutPreviewRequest
            {
                ExchangeRate = closingRate,
                Payments = new List<SalePaymentDto>
                {
                    new() { PaymentMethodId = 1, Amount = 0m, AmountBsS = 200m },
                    new() { PaymentMethodId = 2, Amount = 0m, AmountBsS = newLocalPayment, AmountLocal = newLocalPayment }
                }
            });

        var (service, drawer) = CreateSalesService(context, officialRate: closingRate);
        await service.CompleteSaleAsync(
            sale.Id,
            closingRate,
            new[] { new PaymentInfo(2, 0m, newLocalPayment, null) });

        var saved = await context.Sales.AsNoTracking().Include(candidate => candidate.Payments)
            .SingleAsync(candidate => candidate.Id == sale.Id);

        Assert.Equal(SaleStatus.Completed, saved.Status);
        Assert.Equal(preview.TotalUSD, saved.TotalUSD);
        Assert.Equal(preview.TotalBsS, saved.TotalBsS);
        Assert.Equal(preview.TotalPaidBsS, saved.FinalPaidAmountBsS);
        Assert.Equal(expectedPaidLocal, saved.FinalPaidAmountBsS);
        Assert.Equal(0m, preview.RemainingBalanceBsS);
        Assert.Equal(0m, preview.ChangeDueBsS);
        Assert.Equal(0m, preview.ChangeDueUSD);
        Assert.Equal(0m, saved.RoundingAdjustment);

        var previous = Assert.Single(saved.Payments, payment => payment.ExchangeRate == 40m);
        Assert.Equal(0m, previous.Amount);
        Assert.Equal(200m, previous.AmountBsS);

        var current = Assert.Single(saved.Payments, payment => payment.ExchangeRate == closingRate);
        Assert.Equal(5m, current.Amount);
        Assert.Equal(newLocalPayment, current.AmountBsS);

        Assert.Empty(await context.CashTransactions.AsNoTracking()
            .Where(transaction => transaction.SaleId == sale.Id && transaction.Type == CashTransactionType.Expense)
            .ToListAsync());
        drawer.Verify(
            service => service.RecordSaleChangeAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<decimal>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CloseSessionAsync_WithCompletedSaleAndNoDailyClosure_IsRejected()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var drawer = new CashDrawerService(context);
        var session = await drawer.OpenSessionAsync(500m, 50m);

        context.Sales.Add(new Sale
        {
            Id = 301,
            Status = SaleStatus.Completed,
            Date = DateTime.UtcNow,
            AppliedRate = 50m,
            TotalUSD = 10m,
            TotalBsS = 500m
        });
        await context.SaveChangesAsync();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => drawer.CloseSessionAsync(500m, 50m));
        Assert.Contains("Cierre Diario", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CloseSessionAsync_WithActivityAndNoDailyClosure_IsRejectedUntilReportZExists()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var drawer = new CashDrawerService(context);
        var session = await drawer.OpenSessionAsync(500m, 50m);

        await drawer.AddTransactionAsync(
            session.Id,
            CashTransactionType.Income,
            CashTransactionSource.CashIn,
            100m,
            2m,
            50m,
            "Ingreso del turno");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => drawer.CloseSessionAsync(600m, 50m));
        Assert.Contains("Cierre Diario", exception.Message, StringComparison.OrdinalIgnoreCase);

        context.DailyClosures.Add(new DailyClosure
        {
            SessionId = session.Id,
            ClosureDate = DateTime.UtcNow,
            ExchangeRate = 50m
        });
        await context.SaveChangesAsync();

        var closed = await drawer.CloseSessionAsync(600m, 50m);
        Assert.Equal(CashDrawerStatus.Closed, closed.Status);
    }

    [Fact]
    public async Task CloseSessionAsync_EmptySession_ClosesWithoutReportZ()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var drawer = new CashDrawerService(context);
        var session = await drawer.OpenSessionAsync(500m, 50m);

        var closed = await drawer.CloseSessionAsync(500m, 50m);

        Assert.Equal(CashDrawerStatus.Closed, closed.Status);
        Assert.Equal(session.Id, closed.Id);
    }
}
