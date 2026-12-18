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
            new PaymentMethod { Id = 1, Name = "Efectivo Bs.S", Currency = "VES", IsCash = true, IsActive = true },
            new PaymentMethod { Id = 2, Name = "Punto de Venta", Currency = "VES", IsCash = false, IsActive = true },
            new PaymentMethod { Id = 3, Name = "Efectivo USD", Currency = "USD", IsCash = true, IsActive = true });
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
        cashDrawer.Setup(c => c.LockOpenSessionForWriteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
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
    // Physical Bs.S cash underpayment within the fixed 1.00 Bs.S tolerance.
    [InlineData(4999.50, -0.50)]
    // Exact 1.00 Bs.S forgiveness boundary.
    [InlineData(4999.00, -1.00)]
    // Minor physical Bs.S overpayment <= 1.00 retained as positive rounding residual.
    [InlineData(5000.50, 0.50)]
    // Exact payment.
    [InlineData(5000.00, 0)]
    public async Task PreviewAndFinalize_ComputeIdenticalRoundingAdjustment_ForPhysicalCashTolerance(
        decimal paidBsS,
        decimal expectedRoundingAdjustment)
    {
        var (context, salesService, previewService) = CreateServices();
        using var _ = context;

        var preview = await previewService.CalculatePreviewAsync(700, new CheckoutPreviewRequest
        {
            ExchangeRate = Rate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 1, Amount = 0m, AmountBsS = paidBsS }
            }
        });

        await salesService.CompleteSaleAsync(700, Rate, new List<PaymentInfo>
        {
            new(1, 0m, paidBsS, null)
        });

        var savedSale = await context.Sales.AsNoTracking().FirstAsync(s => s.Id == 700);
        Assert.True(preview.IsFullyPaid);
        Assert.Equal(expectedRoundingAdjustment, preview.RoundingAdjustment);
        Assert.Equal(preview.RoundingAdjustment, savedSale.RoundingAdjustment);
        Assert.Equal(5000m, savedSale.TotalBsS);
        Assert.Equal(paidBsS, savedSale.FinalPaidAmountBsS);
    }

    [Fact]
    public async Task PreviewAndFinalize_BeyondPhysicalCashTolerance_RejectsSettlementAndKeepsZeroRoundingAdjustment()
    {
        var (context, salesService, previewService) = CreateServices();
        using var _ = context;

        // 4998.00 paid on 5000.00 -> 2.00 Bs.S short (> 1.00 physical Bs.S tolerance).
        var preview = await previewService.CalculatePreviewAsync(700, new CheckoutPreviewRequest
        {
            ExchangeRate = Rate,
            Payments = new List<SalePaymentDto>
            {
                new() { PaymentMethodId = 1, Amount = 0m, AmountBsS = 4998m }
            }
        });

        Assert.False(preview.IsFullyPaid);
        Assert.Equal(0m, preview.RoundingAdjustment);
        Assert.Equal(-2.00m, CheckoutCalculationService.ComputeRoundingAdjustment(4998m, 5000m, 0m));

        await Assert.ThrowsAsync<ArgumentException>(() => salesService.CompleteSaleAsync(700, Rate, new List<PaymentInfo>
        {
            new(1, 0m, 4998m, null)
        }));

        var unchanged = await context.Sales.AsNoTracking().FirstAsync(s => s.Id == 700);
        Assert.Equal(SaleStatus.Pending, unchanged.Status);
        Assert.Equal(0m, unchanged.RoundingAdjustment);
    }
}
