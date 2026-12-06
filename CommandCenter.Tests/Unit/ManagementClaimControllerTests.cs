using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.DTOs;
using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Exceptions;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ManagementClaimControllerTests
{
    private static ClaimsPrincipal CreatePrincipal(int userId, string role) =>
        new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, role)
        }, "TestAuth"));

    private static SalesController CreateController(
        Mock<ISalesService> salesService,
        Mock<IManagementClaimService> claimService,
        int userId,
        string role,
        Action<HttpRequest>? configureHeaders = null)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(c => c.UserId).Returns(userId.ToString());

        var controller = new SalesController(
            salesService.Object,
            currentUser.Object,
            claimService: claimService.Object);

        var httpContext = new DefaultHttpContext
        {
            User = CreatePrincipal(userId, role)
        };
        configureHeaders?.Invoke(httpContext.Request);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    [Theory]
    [InlineData(nameof(SalesController.ClaimPendingPickupAsync))]
    [InlineData(nameof(SalesController.HeartbeatPendingPickupAsync))]
    [InlineData(nameof(SalesController.ReleasePendingPickupAsync))]
    [InlineData(nameof(SalesController.ClaimCustomerCreditAsync))]
    [InlineData(nameof(SalesController.HeartbeatCustomerCreditAsync))]
    [InlineData(nameof(SalesController.ReleaseCustomerCreditAsync))]
    public void ClaimEndpoints_RequireAdminManagerCashierAndBlockDriver(string methodName)
    {
        var method = typeof(SalesController).GetMethod(methodName);
        Assert.NotNull(method);

        var authorizeAttr = method!.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .OfType<AuthorizeAttribute>()
            .FirstOrDefault();

        Assert.NotNull(authorizeAttr);
        var roles = (authorizeAttr!.Roles ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("Admin", roles);
        Assert.Contains("Manager", roles);
        Assert.Contains("Cashier", roles);
        Assert.DoesNotContain("Driver", roles);
    }

    [Fact]
    public async Task ReleasePendingPickup_WhenCashierForces_Returns403Forbidden()
    {
        var sales = new Mock<ISalesService>();
        var claims = new Mock<IManagementClaimService>();
        var controller = CreateController(sales, claims, userId: 3, role: "Cashier");

        var result = await controller.ReleasePendingPickupAsync(42, force: true);

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, objectResult.StatusCode);
        claims.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ReleaseCustomerCredit_WhenManagerForces_CallsServiceWithForceAndCanForceTrue()
    {
        var sales = new Mock<ISalesService>();
        var claims = new Mock<IManagementClaimService>();
        claims.Setup(c => c.ReleaseAsync(
                ClaimResourceTypes.CreditCustomer,
                15,
                2,
                true,
                true,
                It.IsAny<ReleaseClaimRequestDto?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((ResourceClaimDto?)null);

        var controller = CreateController(sales, claims, userId: 2, role: "Manager");
        var result = await controller.ReleaseCustomerCreditAsync(15, force: true);

        Assert.IsType<OkObjectResult>(result);
        claims.Verify(c => c.ReleaseAsync(
            ClaimResourceTypes.CreditCustomer,
            15,
            2,
            true,
            true,
            It.IsAny<ReleaseClaimRequestDto?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ClaimPendingPickup_WhenLockedByOther_Returns409ResourceLockedProblemDetails()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetSaleAsync(99, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto { Id = 99, CashierId = 5 });

        var expires = DateTime.UtcNow.AddSeconds(75);
        var claims = new Mock<IManagementClaimService>();
        claims.Setup(c => c.ClaimAsync(
                ClaimResourceTypes.PendingPickup,
                99,
                5,
                It.IsAny<ClaimResourceRequestDto?>(),
                false,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ResourceLockedException(
                ClaimResourceTypes.PendingPickup,
                99,
                8,
                "Ana",
                "CAJA-02",
                "Management",
                DateTime.UtcNow.AddSeconds(-15),
                expires));

        var controller = CreateController(sales, claims, userId: 5, role: "Cashier");
        var actionResult = await controller.ClaimPendingPickupAsync(99);

        var conflict = Assert.IsType<ConflictObjectResult>(actionResult.Result);
        var pd = Assert.IsType<ResourceLockedProblemDetails>(conflict.Value);
        Assert.Equal("Ana", pd.ClaimedByUser);
        Assert.Equal("CAJA-02", pd.ClaimedByTerminal);
        Assert.Equal(expires, pd.ExpiresAt);
        Assert.False(pd.IsLostClaim);
    }

    [Fact]
    public async Task DeliverPartial_WhenClaimTokenHeaderPresent_ForwardsClaimContextAndMapsLostClaimTo409()
    {
        var token = Guid.NewGuid();
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetSaleAsync(50, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto { Id = 50, CashierId = 3 });
        sales.Setup(s => s.DeliverPartialAsync(
                50,
                It.IsAny<IReadOnlyList<(int SaleItemId, decimal Quantity)>>(),
                It.IsAny<string?>(),
                3,
                It.Is<ClaimExecutionContext?>(ctx =>
                    ctx != null
                    && ctx.ClaimToken == token
                    && ctx.SessionId == "sess-1"
                    && ctx.Terminal == "CAJA-1"
                    && ctx.RequireActiveClaim),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>(),
                It.IsAny<byte[]?>(),
                It.IsAny<string?>()))
            .ThrowsAsync(new ResourceLockedException(
                ClaimResourceTypes.PendingPickup,
                50,
                null,
                null,
                null,
                "Management",
                null,
                null,
                isLostClaim: true));

        var claims = new Mock<IManagementClaimService>();
        var controller = CreateController(sales, claims, 3, "Cashier", req =>
        {
            req.Headers["Idempotency-Key"] = "idem-claim-test";
            req.Headers["X-Claim-Token"] = token.ToString("D");
            req.Headers["X-Claim-Session"] = "sess-1";
            req.Headers["X-Claim-Terminal"] = "CAJA-1";
        });

        var actionResult = await controller.DeliverPartialAsync(50, new PartialDeliveryRequest
        {
            Items = new List<PartialDeliveryItemRequest> { new() { SaleItemId = 1, Quantity = 1m } }
        });

        var conflict = Assert.IsType<ConflictObjectResult>(actionResult.Result);
        var pd = Assert.IsType<ResourceLockedProblemDetails>(conflict.Value);
        Assert.True(pd.IsLostClaim);
        Assert.Equal(ResourceLockedException.LostClaimMessage, pd.Detail);
    }

    [Fact]
    public async Task GetPendingPickups_EnrichesActiveClaimsForCurrentSession()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetPendingPickupsAsync(It.IsAny<int?>(), 200, 0, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new PendingPickupDto { SaleId = 71, CustomerName = "Pedro" } });
        sales.Setup(s => s.CountPendingPickupsAsync(It.IsAny<int?>(), null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        sales.Setup(s => s.GetPendingPickupStatusCountsAsync(It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((1, 1, 0));

        var claims = new Mock<IManagementClaimService>();
        claims.Setup(c => c.GetActiveClaimsMapAsync(
                ClaimResourceTypes.PendingPickup,
                It.Is<IReadOnlyCollection<int>>(ids => ids.Contains(71)),
                3,
                "sess-abc",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, ResourceClaimDto>
            {
                [71] = new ResourceClaimDto
                {
                    ResourceType = ClaimResourceTypes.PendingPickup,
                    ResourceId = 71,
                    ClaimedByUser = "Laura",
                    ClaimedByTerminal = "CAJA-03",
                    IsActive = true,
                    IsOwnedByCurrentSession = false
                }
            });

        var controller = CreateController(sales, claims, 3, "Cashier", req =>
        {
            req.Headers["X-Claim-Session"] = "sess-abc";
        });

        var response = await controller.GetPendingPickupsAsync();
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var items = Assert.IsAssignableFrom<IEnumerable<PendingPickupDto>>(ok.Value).ToList();
        Assert.Single(items);
        Assert.NotNull(items[0].ActiveClaim);
        Assert.Equal("Laura", items[0].ActiveClaim!.ClaimedByUser);
        Assert.False(items[0].ActiveClaim!.IsOwnedByCurrentSession);
    }
}
