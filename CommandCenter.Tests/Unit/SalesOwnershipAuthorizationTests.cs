using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class SalesOwnershipAuthorizationTests
{
    private static SalesController CreateController(
        Mock<ISalesService> salesService,
        string userId,
        UserRole role,
        ICheckoutCalculationService? checkoutCalculator = null)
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
        httpContext.Request.Headers["Idempotency-Key"] = "OWNERSHIP-TEST-KEY";
        httpContext.Request.Path = "/api/sales/1/complete";
        httpContext.Request.Method = "POST";

        return new SalesController(
            salesService.Object,
            currentUser.Object,
            checkoutCalculationService: checkoutCalculator)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    [Fact]
    public async Task GetSaleAsync_WhenNonExistentSaleReturnsNullMetadata_Returns403ForCashier_MatchingForeignSale()
    {
        var missingSales = new Mock<ISalesService>();
        missingSales.Setup(s => s.GetSaleAuthMetadataAsync(999, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string Status, int? CashierId)?)null);
        missingSales.Setup(s => s.GetSaleAsync(999, It.IsAny<CancellationToken>()))
            .ReturnsAsync((SaleDto?)null!);

        var foreignSales = new Mock<ISalesService>();
        foreignSales.Setup(s => s.GetSaleAuthMetadataAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(("Pending", 99));

        var missingController = CreateController(missingSales, userId: "7", UserRole.Cashier);
        var foreignController = CreateController(foreignSales, userId: "7", UserRole.Cashier);

        var missingResponse = await missingController.GetSaleAsync(999, CancellationToken.None);
        var foreignResponse = await foreignController.GetSaleAsync(42, CancellationToken.None);

        var missingForbidden = Assert.IsType<ObjectResult>(missingResponse.Result);
        var foreignForbidden = Assert.IsType<ObjectResult>(foreignResponse.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, missingForbidden.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, foreignForbidden.StatusCode);
    }

    [Fact]
    public async Task GetSaleAsync_WhenMetadataLookupThrowsKeyNotFound_Returns403ForCashier()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetSaleAuthMetadataAsync(999, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("Sale 999 not found."));

        var controller = CreateController(sales, userId: "7", UserRole.Cashier);

        var response = await controller.GetSaleAsync(999, CancellationToken.None);

        var forbidden = Assert.IsType<ObjectResult>(response.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        sales.Verify(s => s.GetSaleAsync(999, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CheckoutPreviewAndComplete_WhenSaleDoesNotExist_Return403ForCashier()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetSaleAuthMetadataAsync(999, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((string Status, int? CashierId)?)null);
        sales.Setup(s => s.GetSaleAsync(999, It.IsAny<CancellationToken>()))
            .ReturnsAsync((SaleDto?)null!);

        var controller = CreateController(
            sales,
            userId: "7",
            UserRole.Cashier,
            checkoutCalculator: new CheckoutCalculationService(sales.Object));

        var previewResult = await controller.GetCheckoutPreviewAsync(
            999,
            new CheckoutPreviewRequest { ExchangeRate = 50m },
            CancellationToken.None);
        var completeResult = await controller.CompleteSaleAsync(
            999,
            new CompleteSaleRequest { ExchangeRate = 50m },
            CancellationToken.None);

        var previewForbidden = Assert.IsType<ObjectResult>(previewResult.Result);
        var completeForbidden = Assert.IsType<ObjectResult>(completeResult);
        Assert.Equal(StatusCodes.Status403Forbidden, previewForbidden.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, completeForbidden.StatusCode);
        sales.Verify(s => s.CompleteSaleAsync(
            It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<PaymentInfo>>(),
            It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<byte[]?>(),
            It.IsAny<CancellationToken>(), It.IsAny<int?>(), It.IsAny<IReadOnlyList<CheckoutChangeLegRequest>?>()), Times.Never);
    }

    [Fact]
    public async Task GetSaleAsync_WhenCashierOwnsSale_Returns200Ok()
    {
        var sales = new Mock<ISalesService>();
        var expected = new SaleDto { Id = 15, Status = "Pending", CashierId = 7, TotalUSD = 25m };
        sales.Setup(s => s.GetSaleAuthMetadataAsync(15, It.IsAny<CancellationToken>()))
            .ReturnsAsync(("Pending", 7));
        sales.Setup(s => s.GetSaleAsync(15, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var controller = CreateController(sales, userId: "7", UserRole.Cashier);

        var response = await controller.GetSaleAsync(15, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var dto = Assert.IsType<SaleDto>(ok.Value);
        Assert.Equal(15, dto.Id);
        Assert.Equal(7, dto.CashierId);
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Manager)]
    public async Task GetSaleAsync_WhenElevatedRole_SucceedsOnForeignSaleAndReturns404OnMissingSale(UserRole role)
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetSaleAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto { Id = 42, Status = "Pending", CashierId = 99, TotalUSD = 50m });
        sales.Setup(s => s.GetSaleAsync(999, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("Sale 999 not found."));

        var controller = CreateController(sales, userId: "1", role);

        var existingResponse = await controller.GetSaleAsync(42, CancellationToken.None);
        var missingResponse = await controller.GetSaleAsync(999, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(existingResponse.Result);
        Assert.Equal(42, Assert.IsType<SaleDto>(ok.Value).Id);
        Assert.IsType<NotFoundObjectResult>(missingResponse.Result);
    }
}
