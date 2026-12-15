using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// LOTE 22B (S3): el costo de venta de una devolución solo es visible para Admin/Manager. El
/// enmascarado ocurre en el borde HTTP y cubre returnable, preview, listado, detalle, ejecución
/// y las devoluciones anidadas del historial de ventas.
/// </summary>
public class Lote22BReturnCostMaskingTests
{
    private const decimal Cost = 6.5m;

    private static ClaimsPrincipal Principal(UserRole role) => new(new ClaimsIdentity(new[]
    {
        new Claim(ClaimTypes.NameIdentifier, "7"),
        new Claim(ClaimTypes.Role, role.ToString())
    }, "Test"));

    private static SalesReturnsController CreateReturnsController(
        Mock<ISalesReturnService> service,
        UserRole role,
        IAuthorizationCoordinator? coordinator = null,
        string? authorizationToken = null)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.UserId).Returns("7");
        currentUser.SetupGet(u => u.UserRole).Returns(role);
        var settings = new Mock<ISystemSettingsService>();

        var httpContext = new DefaultHttpContext();
        httpContext.User = Principal(role);
        if (!string.IsNullOrWhiteSpace(authorizationToken))
        {
            httpContext.Request.Headers["X-Authorization-Token"] = authorizationToken;
        }

        return new SalesReturnsController(
            service.Object,
            currentUser.Object,
            settings.Object,
            idempotencyService: null,
            authorizationCoordinator: coordinator,
            manualPricePolicy: null)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private static ReturnableSaleItemDto ReturnableItem(decimal? cost = Cost) => new()
    {
        OriginalOrderItemId = 11,
        ProductId = 3,
        ProductName = "Producto",
        UnitCostAtSaleUsd = cost
    };

    private static SalesReturnItemDto ReturnItem(decimal? cost = Cost) => new()
    {
        Id = 21,
        OriginalOrderItemId = 11,
        ProductId = 3,
        ProductName = "Producto",
        UnitCostAtSale = cost
    };

    private static SalesReturnSummaryDto Summary(decimal? cost = Cost) => new()
    {
        Id = 31,
        ReturnNumber = "DEV-00031",
        Items = new List<SalesReturnItemDto> { ReturnItem(cost) }
    };

    private static SalesReturnResultDto Result(decimal? cost = Cost) => new()
    {
        Id = 41,
        ReturnNumber = "DEV-00041",
        Items = new List<SalesReturnItemDto> { ReturnItem(cost) }
    };

    [Fact]
    public async Task Cashier_Returnable_MasksItemAndPreviousReturnCosts()
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.GetSaleOwnershipAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, 7));
        service.Setup(s => s.GetReturnableSaleAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReturnableSaleDto
            {
                SaleId = 1,
                Items = new List<ReturnableSaleItemDto> { ReturnableItem() },
                PreviousReturns = new List<SalesReturnSummaryDto> { Summary() }
            });
        var controller = CreateReturnsController(service, UserRole.Cashier);

        var response = await controller.GetReturnableSaleAsync(1);
        var payload = Assert.IsType<ReturnableSaleDto>(Assert.IsType<OkObjectResult>(response.Result).Value);

        Assert.Null(payload.Items[0].UnitCostAtSaleUsd);
        Assert.Null(payload.PreviousReturns[0].Items[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Admin_Returnable_KeepsRealCosts()
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.GetReturnableSaleAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReturnableSaleDto
            {
                SaleId = 1,
                Items = new List<ReturnableSaleItemDto> { ReturnableItem() },
                PreviousReturns = new List<SalesReturnSummaryDto> { Summary() }
            });
        var controller = CreateReturnsController(service, UserRole.Admin);

        var response = await controller.GetReturnableSaleAsync(1);
        var payload = Assert.IsType<ReturnableSaleDto>(Assert.IsType<OkObjectResult>(response.Result).Value);

        Assert.Equal(Cost, payload.Items[0].UnitCostAtSaleUsd);
        Assert.Equal(Cost, payload.PreviousReturns[0].Items[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Cashier_Preview_MasksLineCosts()
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.GetSaleOwnershipAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, 7));
        service.Setup(s => s.PreviewReturnAsync(1, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnPreviewDto { OriginalSaleId = 1, Lines = new List<SalesReturnItemDto> { ReturnItem() } });
        var controller = CreateReturnsController(service, UserRole.Cashier);

        var response = await controller.PreviewReturnAsync(1, new PreviewSalesReturnRequest());
        var payload = Assert.IsType<SalesReturnPreviewDto>(Assert.IsType<OkObjectResult>(response.Result).Value);

        Assert.Null(payload.Lines[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Manager_Preview_KeepsRealCosts()
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.PreviewReturnAsync(1, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnPreviewDto { OriginalSaleId = 1, Lines = new List<SalesReturnItemDto> { ReturnItem() } });
        var controller = CreateReturnsController(service, UserRole.Manager);

        var response = await controller.PreviewReturnAsync(1, new PreviewSalesReturnRequest());
        var payload = Assert.IsType<SalesReturnPreviewDto>(Assert.IsType<OkObjectResult>(response.Result).Value);

        Assert.Equal(Cost, payload.Lines[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Cashier_SummaryList_MasksCosts()
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.GetSaleOwnershipAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, 7));
        service.Setup(s => s.GetReturnsForSaleAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SalesReturnSummaryDto> { Summary() });
        var controller = CreateReturnsController(service, UserRole.Cashier);

        var response = await controller.GetReturnsForSaleAsync(1);
        var payload = Assert.IsAssignableFrom<IReadOnlyList<SalesReturnSummaryDto>>(
            Assert.IsType<OkObjectResult>(response.Result).Value);

        Assert.Null(payload[0].Items[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Cashier_Detail_MasksCosts()
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.GetReturnOwnershipAsync(41, It.IsAny<CancellationToken>()))
            .ReturnsAsync((7, 7));
        service.Setup(s => s.GetReturnByIdAsync(41, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result());
        var controller = CreateReturnsController(service, UserRole.Cashier);

        var response = await controller.GetReturnByIdAsync(41);
        var payload = Assert.IsType<SalesReturnResultDto>(Assert.IsType<OkObjectResult>(response.Result).Value);

        Assert.Null(payload.Items[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Admin_Detail_KeepsRealCosts()
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.GetReturnByIdAsync(41, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result());
        var controller = CreateReturnsController(service, UserRole.Admin);

        var response = await controller.GetReturnByIdAsync(41);
        var payload = Assert.IsType<SalesReturnResultDto>(Assert.IsType<OkObjectResult>(response.Result).Value);

        Assert.Equal(Cost, payload.Items[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Cashier_ExecuteResponse_MasksCostsThroughAuthorizationFlow()
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.PreviewReturnAsync(1, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnPreviewDto
            {
                OriginalSaleId = 1,
                EffectiveCustomerId = 1,
                TotalReturnedBsS = 100m,
                AvailableCreditBsS = 100m
            });
        service.Setup(s => s.ExecuteReturnAsync(
                It.IsAny<int>(),
                It.IsAny<CreateSalesReturnRequest>(),
                It.IsAny<int>(),
                It.IsAny<int?>(),
                It.IsAny<ClaimExecutionContext?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>(),
                It.IsAny<byte[]?>(),
                It.IsAny<string?>(),
                It.IsAny<Func<CancellationToken, Task<ConsumeAuthorizationResult>>?>()))
            .ReturnsAsync(Result());

        var coordinator = new Mock<IAuthorizationCoordinator>();
        coordinator.Setup(c => c.ConsumeSalesReturnAsync(
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<SalesReturnAuthorizationContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AuthorizationConsumeResult(AuthorizationConsumeStatus.Consumed));

        var controller = CreateReturnsController(service, UserRole.Cashier, coordinator.Object, "TOKEN-1");

        var response = await controller.ExecuteReturnAsync(1, new CreateSalesReturnRequest
        {
            Items = new List<SalesReturnLineRequest> { new() { OriginalOrderItemId = 11, GoodConditionQty = 1m } }
        });

        var payload = Assert.IsType<SalesReturnResultDto>(
            Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Null(payload.Items[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Admin_ExecuteResponse_KeepsRealCosts()
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.ExecuteReturnAsync(
                It.IsAny<int>(),
                It.IsAny<CreateSalesReturnRequest>(),
                It.IsAny<int>(),
                It.IsAny<int?>(),
                It.IsAny<ClaimExecutionContext?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>(),
                It.IsAny<byte[]?>(),
                It.IsAny<string?>(),
                It.IsAny<Func<CancellationToken, Task<ConsumeAuthorizationResult>>?>()))
            .ReturnsAsync(Result());
        var controller = CreateReturnsController(service, UserRole.Admin);

        var response = await controller.ExecuteReturnAsync(1, new CreateSalesReturnRequest
        {
            Items = new List<SalesReturnLineRequest> { new() { OriginalOrderItemId = 11, GoodConditionQty = 1m } }
        });

        var payload = Assert.IsType<SalesReturnResultDto>(
            Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(Cost, payload.Items[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Cashier_SaleHistory_MasksNestedReturnCosts()
    {
        var service = new Mock<ISalesService>();
        var history = new SaleHistoryDto
        {
            Id = 1,
            CashierId = 7,
            SalesReturns = new List<SalesReturnSummaryDto> { Summary() }
        };
        service.Setup(s => s.GetSaleAuthMetadataAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(("Completed", 7));
        service.Setup(s => s.GetSaleHistoryDetailAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(history);

        var controller = CreateSalesController(service, UserRole.Cashier);
        var response = await controller.GetHistoryDetailAsync(1);

        var payload = Assert.IsType<SaleHistoryDto>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Null(payload.SalesReturns[0].Items[0].UnitCostAtSale);
    }

    [Fact]
    public async Task Admin_SaleHistory_KeepsNestedReturnCosts()
    {
        var service = new Mock<ISalesService>();
        var history = new SaleHistoryDto
        {
            Id = 1,
            SalesReturns = new List<SalesReturnSummaryDto> { Summary() }
        };
        service.Setup(s => s.GetSaleHistoryDetailAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(history);

        var controller = CreateSalesController(service, UserRole.Admin);
        var response = await controller.GetHistoryDetailAsync(1);

        var payload = Assert.IsType<SaleHistoryDto>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal(Cost, payload.SalesReturns[0].Items[0].UnitCostAtSale);
    }

    [Fact]
    public void ReplayJsonMasking_NeutralizesCostPropertiesInBothNamingStyles()
    {
        const string json = "{\"Items\":[{\"UnitCostAtSale\":6.5,\"ProductName\":\"P\"}]," +
                            "\"Lines\":[{\"unitCostAtSale\":6.5,\"unitCostAtSaleUsd\":7.5}]}";

        var masked = ReturnCostMasker.MaskReturnCostsJson(json);

        using var document = System.Text.Json.JsonDocument.Parse(masked);
        Assert.Equal(
            System.Text.Json.JsonValueKind.Null,
            document.RootElement.GetProperty("Items")[0].GetProperty("UnitCostAtSale").ValueKind);
        Assert.Equal(
            System.Text.Json.JsonValueKind.Null,
            document.RootElement.GetProperty("Lines")[0].GetProperty("unitCostAtSale").ValueKind);
        Assert.Equal(
            System.Text.Json.JsonValueKind.Null,
            document.RootElement.GetProperty("Lines")[0].GetProperty("unitCostAtSaleUsd").ValueKind);
        Assert.Equal("P", document.RootElement.GetProperty("Items")[0].GetProperty("ProductName").GetString());
    }

    private static SalesController CreateSalesController(Mock<ISalesService> service, UserRole role)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.UserId).Returns("7");
        currentUser.SetupGet(u => u.UserRole).Returns(role);

        var httpContext = new DefaultHttpContext();
        httpContext.User = Principal(role);

        return new SalesController(service.Object, currentUser.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }
}
