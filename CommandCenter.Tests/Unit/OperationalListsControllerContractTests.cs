using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.DTOs;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S1/S2 controller contract: the operational list headers must be driven by the filtered
/// server-side queries. X-Total-Count honors search + status (it paginates the page query),
/// while the pickup chip headers stay search-only so filtering by a chip does not zero the
/// other chips.
/// </summary>
public class OperationalListsControllerContractTests
{
    private const string ActingUserId = "7";

    private static SalesController CreateController(Mock<ISalesService> salesService, string role = "Admin")
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(u => u.UserId).Returns(ActingUserId);

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, ActingUserId) };
        claims.Add(new Claim(ClaimTypes.Role, role));
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"))
        };
        httpContext.Request.Path = "/api/sales/pending";
        httpContext.Response.Body = new MemoryStream();

        return new SalesController(salesService.Object, currentUser.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    [Fact]
    public async Task GetPendingSalesAsync_WritesFilteredTotalCountHeader()
    {
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(s => s.GetPendingSalesAsync(null, 25, 0, "ana", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new SaleDto { Id = 1 }, new SaleDto { Id = 2 } });
        salesService
            .Setup(s => s.CountPendingSalesAsync(null, "ana", It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);

        var controller = CreateController(salesService);
        var result = await controller.GetPendingSalesAsync(limit: 25, offset: 0, search: "ana");

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(2, Assert.IsAssignableFrom<IEnumerable<SaleDto>>(ok.Value).Count());
        Assert.Equal("2", controller.Response.Headers["X-Total-Count"].ToString());
    }

    [Fact]
    public async Task GetPendingPickupsAsync_WritesFilteredTotalAndSearchOnlyChipCounts()
    {
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(s => s.GetPendingPickupsAsync(null, 25, 0, "ana", "NotPickedUp", "OldestFirst", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new PendingPickupDto { SaleId = 1 } });
        salesService
            .Setup(s => s.CountPendingPickupsAsync(null, "ana", "NotPickedUp", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        salesService
            .Setup(s => s.GetPendingPickupStatusCountsAsync(null, "ana", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Total: 5, NotPickedUp: 4, Partial: 1));

        var controller = CreateController(salesService);
        var result = await controller.GetPendingPickupsAsync(
            limit: 25,
            offset: 0,
            search: "ana",
            status: "NotPickedUp",
            sort: "OldestFirst");

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal("1", controller.Response.Headers["X-Total-Count"].ToString());
        Assert.Equal("4", controller.Response.Headers["X-Not-Picked-Count"].ToString());
        Assert.Equal("1", controller.Response.Headers["X-Partial-Count"].ToString());
        salesService.Verify(
            s => s.GetPendingPickupStatusCountsAsync(null, "ana", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetPendingPickupsAsync_CashierScopeStillPassesCashierIdToEveryQuery()
    {
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(s => s.GetPendingPickupsAsync(7, 25, 0, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PendingPickupDto>());
        salesService
            .Setup(s => s.CountPendingPickupsAsync(7, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);
        salesService
            .Setup(s => s.GetPendingPickupStatusCountsAsync(7, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Total: 0, NotPickedUp: 0, Partial: 0));

        var controller = CreateController(salesService, role: "Cashier");
        await controller.GetPendingPickupsAsync(limit: 25, offset: 0);

        salesService.Verify(
            s => s.GetPendingPickupsAsync(7, 25, 0, null, null, null, It.IsAny<CancellationToken>()),
            Times.Once);
        salesService.Verify(
            s => s.CountPendingPickupsAsync(7, null, null, It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
