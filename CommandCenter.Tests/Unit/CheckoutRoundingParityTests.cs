using System;
using System.Collections.Generic;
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

public class CheckoutRoundingParityTests
{
    private const decimal Rate = 50m;

    private static (SalesDbContext Context, SalesService SalesService, CheckoutCalculationService PreviewService) CreateServices(
        decimal totalUsd = 100m,
        int saleId = 700)
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        context.PaymentMethods.AddRange(
            new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true, IsActive = true },
            new PaymentMethod { Id = 2, Name = "Punto de Venta", IsCash = false, IsActive = true });
        context.Sales.Add(new Sale
        {
            Id = saleId,
            Status = SaleStatus.Pending,
            TotalUSD = totalUsd,
            Subtotal = totalUsd,
            AppliedRate = Rate,
            TotalBsS = totalUsd * Rate,
            SubtotalBsS = totalUsd * Rate
        });
        context.SaveChanges();

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer.Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        var salesService = new SalesService(
            context,
            inventory.Object,
            new Mock<IDomainEventDispatcher>().Object,
            cashDrawer.Object,
            settings.Object);

        var previewService = new CheckoutCalculationService(salesService, settings.Object);
        return (context, salesService, previewService);
    }

    [Theory]
    // Exact USD paid with positive Bs.S rounding residual (+0.50 Bs.S)
    [InlineData(50, 2500, 50, 2500.50, 0.50)]
    // Exact USD paid with negative Bs.S rounding residual (-0.40 Bs.S)
    [InlineData(50, 2500, 50, 2499.60, -0.40)]
    // Remaining USD at 0.01 threshold (within <= 0.01 USD): non-zero adjustment
    [InlineData(50, 2500, 49.99, 2499.50, -0.50)]
    // Within 0.05 USD settlement tolerance but > 0.01 USD threshold (0.03 USD remaining): settles with 0m adjustment
    [InlineData(50, 2500, 49.97, 2498.50, 0)]
    // At exact 0.05 USD tolerance boundary: settles with 0m adjustment
    [InlineData(50, 2500, 49.95, 2497.50, 0)]
    public async Task PreviewAndFinalize_ComputeIdenticalRoundingAdjustment_WithinTolerance(
        decimal usd1,
        decimal bss1,
        decimal usd2,
        decimal bss2,
        decimal expectedRoundingAdjustment)
    {
        var (context, salesService, previewService) = CreateServices();
        using var _ = context;

        var preview = await previewService.CalculatePreviewAsync(700, new CheckoutPreviewRequest
        {
            ExchangeRate = Rate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 1, Amount = usd1, AmountBsS = bss1 },
                new() { PaymentMethodId = 2, Amount = usd2, AmountBsS = bss2 }
            }
        });

        await salesService.CompleteSaleAsync(700, Rate, new List<PaymentInfo>
        {
            new(1, usd1, bss1, null),
            new(2, usd2, bss2, null)
        });

        var savedSale = await context.Sales.AsNoTracking().FirstAsync(s => s.Id == 700);
        Assert.True(preview.IsFullyPaid);
        Assert.Equal(expectedRoundingAdjustment, preview.RoundingAdjustment);
        Assert.Equal(preview.RoundingAdjustment, savedSale.RoundingAdjustment);
    }

    [Fact]
    public async Task PreviewAndFinalize_OutOfToleranceAboveFiveCents_RejectSettlementAndKeepZeroRoundingAdjustment()
    {
        var (context, salesService, previewService) = CreateServices();
        using var _ = context;

        // 99.90 USD / 4995.00 Bs.S paid on a 100.00 USD / 5000.00 Bs.S sale -> 0.10 USD (> 0.05 USD tolerance) short
        var preview = await previewService.CalculatePreviewAsync(700, new CheckoutPreviewRequest
        {
            ExchangeRate = Rate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 1, Amount = 50m, AmountBsS = 2500m },
                new() { PaymentMethodId = 2, Amount = 49.90m, AmountBsS = 2495m }
            }
        });

        Assert.False(preview.IsFullyPaid);
        Assert.Equal(0m, preview.RoundingAdjustment);
        Assert.True(CheckoutCalculationService.IsUnderpaidInBothDomains(0.10m, 5.00m, Rate));
        Assert.Equal(0m, CheckoutCalculationService.ComputeRoundingAdjustment(0.10m, -5.00m));

        await Assert.ThrowsAsync<ArgumentException>(() => salesService.CompleteSaleAsync(700, Rate, new List<PaymentInfo>
        {
            new(1, 50m, 2500m, null),
            new(2, 49.90m, 2495m, null)
        }));

        var unchanged = await context.Sales.AsNoTracking().FirstAsync(s => s.Id == 700);
        Assert.Equal(SaleStatus.Pending, unchanged.Status);
        Assert.Equal(0m, unchanged.RoundingAdjustment);
    }
}
