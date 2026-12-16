using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using Core.DTOs;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ProductsControllerBulkImportIdempotencyTests
{
    private static BulkImportRequestDto CreateRequest() => new()
    {
        OverwriteMerge = true,
        Products = new List<ProductImportDto>
        {
            new()
            {
                SKU = "SKU-IDEMP-1",
                Name = "Producto Test",
                CostPriceUSD = 5m,
                ProfitMarginRetail = 40m,
                StockQuantity = 3m,
                UnitOfMeasure = "Und"
            }
        }
    };

    private static Mock<ICurrentUserService> CreateCatalogUser(string userId = "7")
    {
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(u => u.CanMutateCatalog).Returns(true);
        user.SetupGet(u => u.UserId).Returns(userId);
        return user;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BulkImportAsync_WithoutIdempotencyKey_ReturnsBadRequestAndSkipsImportService(string? headerValue)
    {
        var inventoryMock = new Mock<IInventoryService>();
        var idempotencyMock = new Mock<IIdempotencyService>();
        var controller = new ProductsController(
            inventoryMock.Object,
            Mock.Of<IProductManagementService>(),
            CreateCatalogUser().Object,
            idempotencyMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Method = "POST";

        if (headerValue is not null)
        {
            controller.Request.Headers["Idempotency-Key"] = headerValue;
        }

        var result = await controller.BulkImportAsync(CreateRequest(), CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var problem = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Equal(StatusCodes.Status400BadRequest, problem.Status);
        Assert.Equal(IdempotencyRequestResolver.DefaultMissingKeyMessage, problem.Detail);

        inventoryMock.Verify(
            s => s.BulkImportProductsAsync(
                It.IsAny<IEnumerable<ProductImportDto>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<BulkImportIdempotency?>()),
            Times.Never);
        idempotencyMock.Verify(
            s => s.CheckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task BulkImportAsync_WithValidIdempotencyKey_ReturnsOkAndForwardsBulkImportIdempotency()
    {
        var expectedHash = SHA256.HashData("bulk-import-payload"u8);
        BulkImportIdempotency? capturedIdempotency = null;

        var inventoryMock = new Mock<IInventoryService>();
        inventoryMock
            .Setup(s => s.BulkImportProductsAsync(
                It.IsAny<IEnumerable<ProductImportDto>>(),
                true,
                It.IsAny<CancellationToken>(),
                It.IsAny<BulkImportIdempotency?>()))
            .Callback<IEnumerable<ProductImportDto>, bool, CancellationToken, BulkImportIdempotency?>(
                (_, _, _, idem) => capturedIdempotency = idem)
            .ReturnsAsync((2, 1));

        var idempotencyMock = new Mock<IIdempotencyService>();
        idempotencyMock
            .Setup(s => s.ValidateKeyFormat(It.IsAny<string?>(), out It.Ref<string?>.IsAny))
            .Returns((string? key, out string? error) =>
            {
                error = null;
                return !string.IsNullOrWhiteSpace(key);
            });
        idempotencyMock
            .Setup(s => s.ComputePayloadHash("POST", "/api/products/bulk-import", It.IsAny<byte[]>()))
            .Returns(expectedHash);
        idempotencyMock
            .Setup(s => s.CheckAsync(
                "BULK-KEY-001",
                "/api/products/bulk-import",
                expectedHash,
                7,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(IdempotencyCheckResult.New());
        idempotencyMock
            .Setup(s => s.RegisterSuccessAsync(
                "BULK-KEY-001",
                "/api/products/bulk-import",
                expectedHash,
                StatusCodes.Status200OK,
                It.IsAny<string>(),
                7,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var controller = new ProductsController(
            inventoryMock.Object,
            Mock.Of<IProductManagementService>(),
            CreateCatalogUser("7").Object,
            idempotencyMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Method = "POST";
        controller.Request.Headers["Idempotency-Key"] = "  BULK-KEY-001  ";

        var result = await controller.BulkImportAsync(CreateRequest(), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<BulkImportResponseDto>(ok.Value);
        Assert.Equal(2, response.Added);
        Assert.Equal(1, response.Updated);

        Assert.NotNull(capturedIdempotency);
        Assert.Equal("BULK-KEY-001", capturedIdempotency!.Key);
        Assert.Equal("/api/products/bulk-import", capturedIdempotency.RequestPath);
        Assert.Equal(expectedHash, capturedIdempotency.PayloadHash);
        Assert.Equal(7, capturedIdempotency.UserId);
        Assert.Equal(TimeSpan.FromHours(24), capturedIdempotency.Ttl);

        idempotencyMock.Verify(
            s => s.RegisterSuccessAsync(
                "BULK-KEY-001",
                "/api/products/bulk-import",
                expectedHash,
                StatusCodes.Status200OK,
                It.IsAny<string>(),
                7,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task BulkImportAsync_WithConfiguredIdempotencyTtl_ForwardsConfiguredTtlToBulkImportIdempotency()
    {
        var expectedHash = SHA256.HashData("bulk-import-payload"u8);
        BulkImportIdempotency? capturedIdempotency = null;

        var inventoryMock = new Mock<IInventoryService>();
        inventoryMock
            .Setup(s => s.BulkImportProductsAsync(
                It.IsAny<IEnumerable<ProductImportDto>>(),
                true,
                It.IsAny<CancellationToken>(),
                It.IsAny<BulkImportIdempotency?>()))
            .Callback<IEnumerable<ProductImportDto>, bool, CancellationToken, BulkImportIdempotency?>(
                (_, _, _, idem) => capturedIdempotency = idem)
            .ReturnsAsync((2, 1));

        var idempotencyMock = new Mock<IIdempotencyService>();
        idempotencyMock
            .Setup(s => s.ValidateKeyFormat(It.IsAny<string?>(), out It.Ref<string?>.IsAny))
            .Returns((string? key, out string? error) =>
            {
                error = null;
                return !string.IsNullOrWhiteSpace(key);
            });
        idempotencyMock
            .Setup(s => s.ComputePayloadHash("POST", "/api/products/bulk-import", It.IsAny<byte[]>()))
            .Returns(expectedHash);
        idempotencyMock
            .Setup(s => s.CheckAsync(
                "BULK-TTL-KEY",
                "/api/products/bulk-import",
                expectedHash,
                7,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(IdempotencyCheckResult.New());
        idempotencyMock
            .Setup(s => s.RegisterSuccessAsync(
                "BULK-TTL-KEY",
                "/api/products/bulk-import",
                expectedHash,
                StatusCodes.Status200OK,
                It.IsAny<string>(),
                7,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var controller = new ProductsController(
            inventoryMock.Object,
            Mock.Of<IProductManagementService>(),
            CreateCatalogUser("7").Object,
            idempotencyMock.Object,
            new IdempotencyTtl(TimeSpan.FromHours(4)))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Method = "POST";
        controller.Request.Headers["Idempotency-Key"] = "BULK-TTL-KEY";

        var result = await controller.BulkImportAsync(CreateRequest(), CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(capturedIdempotency);
        Assert.Equal(TimeSpan.FromHours(4), capturedIdempotency!.Ttl);
    }
}
