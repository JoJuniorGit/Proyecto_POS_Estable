using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

public class SaleOwnershipControllerIntegrationTests
{
    private static SalesController CreateController(
        SalesService salesService,
        Sales.Module.Data.SalesDbContext context,
        string userId,
        UserRole role,
        string? idempotencyKey = null)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.UserId).Returns(userId);
        currentUser.SetupGet(u => u.UserRole).Returns(role);

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Role, role.ToString())
            }, "TestAuth"))
        };
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            httpContext.Request.Headers["Idempotency-Key"] = idempotencyKey;
        }
        httpContext.Request.Path = "/api/sales/test";
        httpContext.Request.Method = "POST";

        return new SalesController(
            salesService,
            currentUser.Object,
            new IdempotencyService(context),
            checkoutCalculationService: new CheckoutCalculationService(salesService))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private static SalesService CreateSalesService(Sales.Module.Data.SalesDbContext context)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);

        var cashDrawer = new CashDrawerService(context);
        return new SalesService(
            context,
            inventory.Object,
            new Mock<IDomainEventDispatcher>().Object,
            cashDrawer,
            new Mock<ISystemSettingsService>().Object);
    }

    [Fact]
    public async Task Cashier_QueryingNonExistentOrForeignSale_ReceivesSame403Status()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var foreignSale = new Sale
        {
            Id = 501,
            CashierId = 99,
            Status = SaleStatus.Pending,
            TotalUSD = 20m,
            Subtotal = 20m,
            AppliedRate = 50m,
            TotalBsS = 1000m,
            SubtotalBsS = 1000m
        };
        context.Sales.Add(foreignSale);
        await context.SaveChangesAsync();

        var salesService = CreateSalesService(context);
        var cashierController = CreateController(salesService, context, userId: "7", UserRole.Cashier, idempotencyKey: "OWN-INT-403");

        var missingGet = await cashierController.GetSaleAsync(99999, CancellationToken.None);
        var foreignGet = await cashierController.GetSaleAsync(foreignSale.Id, CancellationToken.None);
        var missingPreview = await cashierController.GetCheckoutPreviewAsync(99999, new CheckoutPreviewRequest { ExchangeRate = 50m }, CancellationToken.None);
        var foreignPreview = await cashierController.GetCheckoutPreviewAsync(foreignSale.Id, new CheckoutPreviewRequest { ExchangeRate = 50m }, CancellationToken.None);
        var missingComplete = await cashierController.CompleteSaleAsync(99999, new CompleteSaleRequest { ExchangeRate = 50m }, CancellationToken.None);
        var foreignComplete = await cashierController.CompleteSaleAsync(foreignSale.Id, new CompleteSaleRequest { ExchangeRate = 50m }, CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(missingGet.Result).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(foreignGet.Result).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(missingPreview.Result).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(foreignPreview.Result).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(missingComplete).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(foreignComplete).StatusCode);
    }

    [Fact]
    public async Task OwnerCashier_CanGetPreviewAndCompleteOwnSale()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        await new CashDrawerService(context).OpenSessionAsync(500m, 50m);

        var ownSale = new Sale
        {
            Id = 502,
            CashierId = 7,
            Status = SaleStatus.Pending,
            TotalUSD = 10m,
            Subtotal = 10m,
            AppliedRate = 50m,
            TotalBsS = 500m,
            SubtotalBsS = 500m
        };
        context.Sales.Add(ownSale);
        await context.SaveChangesAsync();

        var salesService = CreateSalesService(context);
        var ownerController = CreateController(salesService, context, userId: "7", UserRole.Cashier, idempotencyKey: "OWN-INT-200");

        var getResponse = await ownerController.GetSaleAsync(ownSale.Id, CancellationToken.None);
        var okSale = Assert.IsType<OkObjectResult>(getResponse.Result);
        Assert.Equal(ownSale.Id, Assert.IsType<SaleDto>(okSale.Value).Id);

        var previewResponse = await ownerController.GetCheckoutPreviewAsync(
            ownSale.Id,
            new CheckoutPreviewRequest
            {
                ExchangeRate = 50m,
                Payments = new List<SalePaymentDto> { new() { PaymentMethodId = 1, Amount = 10m, AmountBsS = 500m } }
            },
            CancellationToken.None);
        var okPreview = Assert.IsType<OkObjectResult>(previewResponse.Result);
        Assert.True(Assert.IsType<CheckoutPreviewResponse>(okPreview.Value).IsFullyPaid);

        var completeResponse = await ownerController.CompleteSaleAsync(
            ownSale.Id,
            new CompleteSaleRequest
            {
                ExchangeRate = 50m,
                Payments = new List<SalePaymentDto> { new() { PaymentMethodId = 1, Amount = 10m, AmountBsS = 500m } }
            },
            CancellationToken.None);
        var okComplete = Assert.IsType<OkObjectResult>(completeResponse);
        Assert.True(Assert.IsType<int>(okComplete.Value) > 0);
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Manager)]
    public async Task ElevatedRoles_AccessAnyExistingSaleAndGet404ForMissingSale(UserRole role)
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var foreignSale = new Sale
        {
            Id = 503,
            CashierId = 99,
            Status = SaleStatus.Pending,
            TotalUSD = 25m,
            Subtotal = 25m,
            AppliedRate = 50m,
            TotalBsS = 1250m,
            SubtotalBsS = 1250m
        };
        context.Sales.Add(foreignSale);
        await context.SaveChangesAsync();

        var salesService = CreateSalesService(context);
        var controller = CreateController(salesService, context, userId: "1", role);

        var existingGet = await controller.GetSaleAsync(foreignSale.Id, CancellationToken.None);
        var existingPreview = await controller.GetCheckoutPreviewAsync(
            foreignSale.Id,
            new CheckoutPreviewRequest { ExchangeRate = 50m },
            CancellationToken.None);
        var missingGet = await controller.GetSaleAsync(99999, CancellationToken.None);

        Assert.Equal(foreignSale.Id, Assert.IsType<SaleDto>(Assert.IsType<OkObjectResult>(existingGet.Result).Value).Id);
        Assert.IsType<OkObjectResult>(existingPreview.Result);
        Assert.IsType<NotFoundObjectResult>(missingGet.Result);
    }
}
