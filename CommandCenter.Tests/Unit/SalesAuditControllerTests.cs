using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Attributes;
using Backend.API.Controllers;
using Core.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class SalesAuditControllerTests
{
    [Fact]
    public void Controller_IsRestrictedToAdminAndManager_WithSecurityStampValidation()
    {
        var controllerType = typeof(SalesAuditController);

        var authorize = (AuthorizeAttribute?)Attribute.GetCustomAttribute(controllerType, typeof(AuthorizeAttribute));
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Manager", authorize!.Roles);
        Assert.NotNull(Attribute.GetCustomAttribute(controllerType, typeof(RequireSecurityStampValidationAttribute)));

        var route = (RouteAttribute?)Attribute.GetCustomAttribute(controllerType, typeof(RouteAttribute));
        Assert.NotNull(route);
        Assert.Equal("api/audit", route!.Template);

        var salesGet = typeof(SalesAuditController)
            .GetMethod(nameof(SalesAuditController.GetSalesAuditAsync))!
            .GetCustomAttributes(typeof(HttpGetAttribute), inherit: false)
            .Cast<HttpGetAttribute>()
            .Single();
        Assert.Equal("sales", salesGet.Template);
    }

    [Fact]
    public async Task GetSalesAuditAsync_ForwardsClosureIdAndReturnsOk()
    {
        var expected = new SalesAuditResponseDto
        {
            SelectedClosure = new SalesAuditClosureDto { Id = 4, BusinessDay = new DateOnly(2026, 12, 21) },
            Groups = Array.Empty<SalesAuditGroupDto>()
        };
        int? capturedClosureId = null;
        var service = new Mock<ISalesAuditService>();
        service.Setup(s => s.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<int?, CancellationToken>((closureId, _) => capturedClosureId = closureId)
            .ReturnsAsync(expected);
        var controller = new SalesAuditController(service.Object);

        var result = await controller.GetSalesAuditAsync(closureId: 4);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(expected, ok.Value);
        Assert.Equal(4, capturedClosureId);
    }

    [Fact]
    public async Task GetSalesAuditAsync_WithoutClosureId_ForwardsNull()
    {
        int? capturedClosureId = -1;
        var service = new Mock<ISalesAuditService>();
        service.Setup(s => s.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<int?, CancellationToken>((closureId, _) => capturedClosureId = closureId)
            .ReturnsAsync(new SalesAuditResponseDto());
        var controller = new SalesAuditController(service.Object);

        var result = await controller.GetSalesAuditAsync();

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.Null(capturedClosureId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task GetSalesAuditAsync_NonPositiveClosureId_Returns400WithoutCallingService(int closureId)
    {
        var service = new Mock<ISalesAuditService>();
        var controller = new SalesAuditController(service.Object);

        var result = await controller.GetSalesAuditAsync(closureId);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal(400, badRequest.StatusCode);
        service.Verify(
            s => s.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
