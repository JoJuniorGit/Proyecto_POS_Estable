using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S4 (#14 Option B): Driver has read-only access to the pickups and history views, while all
/// mutating sales endpoints remain forbidden.
/// </summary>
public class Wave2DriverReadOnlyAccessTests
{
    private const int DriverUserId = 9;

    private static SalesController CreateController(Mock<ISalesService> salesService)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.UserId).Returns(DriverUserId.ToString());
        currentUser.SetupGet(user => user.UserRole).Returns(UserRole.Driver);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, DriverUserId.ToString()),
            new(ClaimTypes.Role, "Driver")
        };
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
        };
        httpContext.Response.Body = new MemoryStream();

        return new SalesController(salesService.Object, currentUser.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private static Mock<ISalesService> CreateSalesService()
    {
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(service => service.GetPendingPickupsAsync(
                It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PendingPickupDto>());
        salesService
            .Setup(service => service.CountPendingPickupsAsync(
                It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);
        salesService
            .Setup(service => service.GetPendingPickupStatusCountsAsync(
                It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Total: 0, NotPickedUp: 0, Partial: 0));
        salesService
            .Setup(service => service.GetSalesHistoryAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Enumerable.Empty<SaleHistoryDto>(), 0));
        salesService
            .Setup(service => service.GetSaleHistoryDetailAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleHistoryDto { Id = 10, InvoiceNumber = 1001 });
        return salesService;
    }

    private static string[] RolesOf(string methodName)
    {
        var method = typeof(SalesController).GetMethod(methodName)
            ?? throw new InvalidOperationException($"Method {methodName} not found.");
        var authorize = method.GetCustomAttribute<AuthorizeAttribute>();
        return authorize?.Roles?.Split(',', StringSplitOptions.TrimEntries) ?? Array.Empty<string>();
    }

    [Fact]
    public void Driver_IsIncludedOnlyInPickupsAndHistoryReadEndpoints()
    {
        Assert.Contains("Driver", RolesOf(nameof(SalesController.GetPendingPickupsAsync)));
        Assert.Contains("Driver", RolesOf(nameof(SalesController.GetHistoryAsync)));
        Assert.DoesNotContain("Driver", RolesOf(nameof(SalesController.GetPendingSalesAsync)));
        Assert.DoesNotContain("Driver", RolesOf(nameof(SalesController.GetIdempotencyStats)));
    }

    [Fact]
    public async Task Driver_ReadOnlyPickupsAndHistory_ReturnsOk()
    {
        var salesService = CreateSalesService();
        var controller = CreateController(salesService);

        var pickups = await controller.GetPendingPickupsAsync();
        var pickupsOk = Assert.IsType<OkObjectResult>(pickups.Result);
        Assert.Equal(StatusCodes.Status200OK, pickupsOk.StatusCode);

        var history = await controller.GetHistoryAsync();
        var historyOk = Assert.IsType<OkObjectResult>(history.Result);
        Assert.Equal(StatusCodes.Status200OK, historyOk.StatusCode);

        var detail = await controller.GetHistoryDetailAsync(10);
        var detailOk = Assert.IsType<OkObjectResult>(detail.Result);
        Assert.Equal(StatusCodes.Status200OK, detailOk.StatusCode);
    }

    [Fact]
    public async Task Driver_WriteSalesEndpoints_ReturnForbidden()
    {
        var salesService = CreateSalesService();
        var controller = CreateController(salesService);

        var confirm = await controller.ConfirmPickupAsync(10);
        var confirmForbidden = Assert.IsType<ObjectResult>(confirm.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, confirmForbidden.StatusCode);

        var complete = await controller.CompleteSaleAsync(
            10,
            new CompleteSaleRequest { ExchangeRate = 50m, Payments = new List<SalePaymentDto>() },
            CancellationToken.None);
        var completeForbidden = Assert.IsType<ObjectResult>(complete);
        Assert.Equal(StatusCodes.Status403Forbidden, completeForbidden.StatusCode);

        var deliver = await controller.DeliverPartialAsync(10, new PartialDeliveryRequest
        {
            Items = new List<PartialDeliveryItemRequest> { new() { SaleItemId = 1, Quantity = 1m } }
        });
        var deliverForbidden = Assert.IsType<ObjectResult>(deliver.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, deliverForbidden.StatusCode);

        salesService.Verify(
            service => service.ConfirmPickupAsync(
                It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<ClaimExecutionContext?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        salesService.Verify(
            service => service.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<PaymentInfo>>(),
                It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<byte[]?>(),
                It.IsAny<CancellationToken>(), It.IsAny<int?>(), It.IsAny<IReadOnlyList<CheckoutChangeLegRequest>?>()),
            Times.Never);
    }
}
