using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Interfaces;
using Core.Services;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// T4 (Paso 13 / 8.188, S2): pass-through del conteo USD opcional en el cierre de caja. El
/// servidor persiste ClosingBalanceUsd solo cuando el request lo informa; sin él se conserva el
/// comportamiento previo. Unified closure control center (S8): el endpoint HTTP manual quedó
/// retirado y responde 409 sin invocar el cierre interno del servicio.
/// </summary>
public class PettyCashWpfCloseUsdTests
{
    private static (CashDrawerController Controller, Mock<ICashDrawerService> Drawer) CreateController()
    {
        var drawer = new Mock<ICashDrawerService>();

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(60m);

        var controller = new CashDrawerController(
            drawer.Object,
            settings.Object,
            inventory.Object,
            new Mock<IUserService>().Object,
            new Mock<ICurrentUserService>().Object,
            new TimeZoneProvider(settings.Object),
            new CashAdvanceCoordinator(
                TestDatabaseFactory.CreateSalesDbContext(),
                new Mock<ISalesService>().Object,
                drawer.Object,
                settings.Object));

        return (controller, drawer);
    }

    private static void AssertRetiredConflict(ActionResult<CashDrawerSessionResponseDto> actionResult)
    {
        var conflict = Assert.IsType<ConflictObjectResult>(actionResult.Result);
        Assert.Equal(409, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal(CashDrawerController.LegacyCloseRetiredMessage, problem.Detail);
        Assert.Equal(CashDrawerController.LegacyCloseRetiredMessage, problem.Extensions["message"]);
    }

    [Fact]
    public async Task CloseSession_WithUsd_ReturnsRetiredConflict_AndNeverCloses()
    {
        var (controller, drawer) = CreateController();

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest
            {
                ActualClosingBalanceLocal = 700m,
                CurrentExchangeRate = 60m,
                ActualClosingBalanceUsd = 25.5m
            },
            CancellationToken.None);

        AssertRetiredConflict(result);
        drawer.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CloseSession_WithoutUsd_ReturnsRetiredConflict_AndNeverCloses()
    {
        var (controller, drawer) = CreateController();

        var result = await controller.CloseSessionAsync(
            new CloseSessionRequest
            {
                ActualClosingBalanceLocal = 700m,
                CurrentExchangeRate = 60m
            },
            CancellationToken.None);

        AssertRetiredConflict(result);
        drawer.VerifyNoOtherCalls();
    }
}
