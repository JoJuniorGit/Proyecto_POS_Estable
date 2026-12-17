using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S2: blind metadata endpoint lists only methods with opening float or shift activity and
/// publishes identity, currency, cash/activity flags, active rate and per-currency tolerances,
/// never expected amounts.
/// </summary>
public class ShiftsControllerPaymentMethodsTests
{
    private static ShiftPaymentMethodDto Method(
        int id,
        string name,
        string currency,
        bool isCash = false,
        bool hasActivity = true) => new()
    {
        Id = id,
        Name = name,
        Currency = currency,
        IsCash = isCash,
        HasActivity = hasActivity,
        ExchangeRate = 50m,
        UsdTolerance = 0.05m,
        BsSTolerance = 5.00m
    };

    private static ShiftsController CreateController(IDailyClosureService service, string role)
    {
        return new ShiftsController(service, Mock.Of<ICurrentUserService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "2"),
                        new Claim(ClaimTypes.Role, role)
                    }, "TestAuth"))
                }
            }
        };
    }

    [Fact]
    public async Task GetCurrentPaymentMethodsAsync_OnlyMethodsWithMovement_ReturnsBlindMetadataWithoutExpectedAmounts()
    {
        var service = new Mock<IDailyClosureService>();
        service.Setup(s => s.GetBlindPaymentMethodsAsync(
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ShiftPaymentMethodDto>
            {
                Method(1, "Efectivo Bs.S", "Bs.S", isCash: true),
                Method(3, "Efectivo USD", "USD", isCash: true)
            });

        var controller = CreateController(service.Object, "Admin");

        var result = await controller.GetCurrentPaymentMethodsAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var methods = Assert.IsAssignableFrom<IReadOnlyList<ShiftPaymentMethodDto>>(ok.Value);
        Assert.Equal(new[] { 1, 3 }, methods.Select(m => m.Id));
        Assert.Equal("Efectivo Bs.S", methods[0].Name);
        Assert.Equal("Bs.S", methods[0].Currency);
        Assert.True(methods[0].IsCash);
        Assert.True(methods[0].HasActivity);
        Assert.Equal(50m, methods[0].ExchangeRate);
        Assert.Equal(0.05m, methods[0].UsdTolerance);
        Assert.Equal(5.00m, methods[0].BsSTolerance);
        Assert.Equal("USD", methods[1].Currency);

        // Security contract: the blind form never receives expected amounts on the wire.
        var properties = typeof(ShiftPaymentMethodDto)
            .GetProperties()
            .Select(p => p.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            new[]
            {
                "BsSTolerance",
                "Currency",
                "ExchangeRate",
                "HasActivity",
                "Id",
                "IsCash",
                "Name",
                "UsdTolerance"
            },
            properties);
    }

    [Fact]
    public async Task GetCurrentPaymentMethodsAsync_ForwardsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        var service = new Mock<IDailyClosureService>();
        service.Setup(s => s.GetBlindPaymentMethodsAsync(It.IsAny<DateTime>(), cts.Token))
            .ReturnsAsync(new List<ShiftPaymentMethodDto>());

        var controller = CreateController(service.Object, "Admin");

        var result = await controller.GetCurrentPaymentMethodsAsync(cts.Token);

        Assert.IsType<OkObjectResult>(result);
        service.Verify(s => s.GetBlindPaymentMethodsAsync(It.IsAny<DateTime>(), cts.Token), Times.Once);
    }
}
