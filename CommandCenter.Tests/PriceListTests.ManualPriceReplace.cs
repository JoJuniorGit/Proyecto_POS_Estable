using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Core.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests;

/// <summary>
/// Precio manual sobre una línea existente: reemplazo atómico en una sola fila, con el gate de
/// autorización consumido dentro de la transacción y sin tocar la línea original si falla.
/// </summary>
public partial class PriceListTests
{
    private const int ReplaceProductId = 42;
    private const int ReplaceItemId = 7;
    private const decimal ReplaceRate = 40m;

    private static Product ReplaceProduct(decimal stock = 5m) => new()
    {
        Id = ReplaceProductId,
        Name = "Harina PAN",
        PriceUSD = 10m,
        PriceRetailUSD = 10m,
        PriceBsS = 400m,
        StockQuantity = stock,
        IsFractional = false,
        IsActive = true
    };

    private SalesService CreateReplaceService(SalesDbContext context, params Product[] products)
        => new(
            context,
            CreateMockInventory(products).Object,
            Mock.Of<IDomainEventDispatcher>(),
            Mock.Of<ICashDrawerService>(),
            Mock.Of<ISystemSettingsService>());

    private static Sale SeedReplaceSale(SalesDbContext context, int saleId = 1, int itemId = ReplaceItemId, int productId = ReplaceProductId, decimal quantity = 1m)
        => new()
        {
            Id = saleId,
            Status = SaleStatus.Pending,
            CashierId = 1,
            AppliedRate = ReplaceRate,
            Items = new List<SaleItem>
            {
                new()
                {
                    Id = itemId,
                    SaleId = saleId,
                    ProductId = productId,
                    ProductName = "Harina PAN",
                    Quantity = quantity,
                    UnitPrice = 10m,
                    UnitPriceBsS = 400m,
                    Subtotal = 10m * quantity,
                    SubtotalBsS = 400m * quantity
                }
            }
        };

    [Fact]
    public async Task AddItemAsync_WithReplaceSaleItemId_ReplacesPriceAndKeepsExactlyOneLine()
    {
        using var context = GetInMemoryDbContext();
        var sale = SeedReplaceSale(context);
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var service = CreateReplaceService(context, ReplaceProduct());

        var result = await service.AddItemAsync(
            1,
            ReplaceProductId,
            1m,
            ReplaceRate,
            8m,
            320m,
            isPriceOverrideAuthorized: true,
            replaceSaleItemId: ReplaceItemId);

        Assert.Single(result.Items);
        var line = result.Items[0];
        Assert.Equal(ReplaceItemId, line.Id);
        Assert.True(line.IsCustomPrice);
        Assert.Equal(8m, line.UnitPrice);
        Assert.Equal(320m, line.UnitPriceBsS);
        Assert.Equal(8m, result.TotalUSD);
        Assert.Equal(320m, result.TotalBsS);
        Assert.Equal(1, await context.SaleItems.CountAsync());
    }

    [Fact]
    public async Task AddItemAsync_ReplaceLastStockUnit_DoesNotCreateASecondLineOrFail()
    {
        using var context = GetInMemoryDbContext();
        context.Sales.Add(SeedReplaceSale(context));
        await context.SaveChangesAsync();

        var service = CreateReplaceService(context, ReplaceProduct(stock: 1m));

        var result = await service.AddItemAsync(
            1,
            ReplaceProductId,
            1m,
            ReplaceRate,
            9m,
            360m,
            isPriceOverrideAuthorized: true,
            replaceSaleItemId: ReplaceItemId);

        Assert.Single(result.Items);
        Assert.Equal(1, await context.SaleItems.CountAsync());
        Assert.True(result.Items[0].IsCustomPrice);
    }

    [Fact]
    public async Task AddItemAsync_Replace_WhenConsumeFails_KeepsOriginalLine_ThenApprovedRetryReplaces()
    {
        using var context = GetInMemoryDbContext();
        context.Sales.Add(SeedReplaceSale(context));
        await context.SaveChangesAsync();

        var service = CreateReplaceService(context, ReplaceProduct());

        await Assert.ThrowsAsync<AuthorizationConsumeFailedException>(() => service.AddItemAsync(
            1,
            ReplaceProductId,
            1m,
            ReplaceRate,
            8m,
            320m,
            isPriceOverrideAuthorized: false,
            consumeAuthorization: _ => Task.FromResult(new ConsumeAuthorizationResult(
                ConsumeAuthorizationOutcome.NotApproved,
                "Rechazada por el supervisor.")),
            replaceSaleItemId: ReplaceItemId));

        var untouched = await context.SaleItems.AsNoTracking().SingleAsync();
        Assert.Equal(10m, untouched.UnitPrice);
        Assert.False(untouched.IsCustomPrice);

        var approved = await service.AddItemAsync(
            1,
            ReplaceProductId,
            1m,
            ReplaceRate,
            8m,
            320m,
            isPriceOverrideAuthorized: false,
            consumeAuthorization: _ => Task.FromResult(new ConsumeAuthorizationResult(
                ConsumeAuthorizationOutcome.Consumed)),
            replaceSaleItemId: ReplaceItemId);

        Assert.Single(approved.Items);
        Assert.True(approved.Items[0].IsCustomPrice);
        Assert.Equal(8m, approved.Items[0].UnitPrice);
        Assert.Equal(1, await context.SaleItems.CountAsync());
    }

    [Fact]
    public async Task AddItemAsync_ReplaceFromAnotherSale_IsRejectedWithoutMutatingEitherSale()
    {
        using var context = GetInMemoryDbContext();
        context.Sales.Add(SeedReplaceSale(context, saleId: 1, itemId: 7));
        context.Sales.Add(SeedReplaceSale(context, saleId: 2, itemId: 8));
        await context.SaveChangesAsync();

        var service = CreateReplaceService(context, ReplaceProduct());

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.AddItemAsync(
            1,
            ReplaceProductId,
            1m,
            ReplaceRate,
            8m,
            320m,
            isPriceOverrideAuthorized: true,
            replaceSaleItemId: 8));

        var saleOneLine = await context.SaleItems.AsNoTracking().SingleAsync(i => i.SaleId == 1);
        var saleTwoLine = await context.SaleItems.AsNoTracking().SingleAsync(i => i.SaleId == 2);
        Assert.Equal(10m, saleOneLine.UnitPrice);
        Assert.False(saleOneLine.IsCustomPrice);
        Assert.Equal(10m, saleTwoLine.UnitPrice);
        Assert.False(saleTwoLine.IsCustomPrice);
        Assert.Equal(2, await context.SaleItems.CountAsync());
    }

    [Fact]
    public async Task AddItemAsync_ReplaceWithDifferentProduct_IsRejectedWithoutMutation()
    {
        using var context = GetInMemoryDbContext();
        context.Sales.Add(SeedReplaceSale(context));
        await context.SaveChangesAsync();

        var otherProduct = new Product
        {
            Id = 99,
            Name = "Otro producto",
            PriceUSD = 5m,
            PriceRetailUSD = 5m,
            IsActive = true
        };
        var service = CreateReplaceService(context, ReplaceProduct(), otherProduct);

        await Assert.ThrowsAsync<ArgumentException>(() => service.AddItemAsync(
            1,
            99,
            1m,
            ReplaceRate,
            8m,
            320m,
            isPriceOverrideAuthorized: true,
            replaceSaleItemId: ReplaceItemId));

        var untouched = await context.SaleItems.AsNoTracking().SingleAsync();
        Assert.Equal(ReplaceProductId, untouched.ProductId);
        Assert.Equal(10m, untouched.UnitPrice);
        Assert.False(untouched.IsCustomPrice);
        Assert.Equal(1, await context.SaleItems.CountAsync());
    }

    [Fact]
    public async Task AddItemAsync_ReplaceReplayWithSameIdempotencyKey_ReturnsSingleLine()
    {
        using var context = GetInMemoryDbContext();
        context.Sales.Add(SeedReplaceSale(context));
        await context.SaveChangesAsync();

        var service = CreateReplaceService(context, ReplaceProduct());
        var key = "replace-replay-key";
        var hash = new byte[] { 1, 2, 3, 4 };

        await service.AddItemAsync(
            1,
            ReplaceProductId,
            1m,
            ReplaceRate,
            8m,
            320m,
            isPriceOverrideAuthorized: true,
            idempotencyKey: key,
            idempotencyPayloadHash: hash,
            requestPath: "/api/sales/1/items",
            replaceSaleItemId: ReplaceItemId);

        var replay = await service.AddItemAsync(
            1,
            ReplaceProductId,
            1m,
            ReplaceRate,
            8m,
            320m,
            isPriceOverrideAuthorized: true,
            idempotencyKey: key,
            idempotencyPayloadHash: hash,
            requestPath: "/api/sales/1/items",
            replaceSaleItemId: ReplaceItemId);

        Assert.Single(replay.Items);
        Assert.True(replay.Items[0].IsCustomPrice);
        Assert.Equal(1, await context.SaleItems.CountAsync());
    }

    [Fact]
    public async Task AddItemEndpoint_ReplaceReplayWithSameIdempotencyKey_ReturnsHitWithSingleLine()
    {
        using var context = GetInMemoryDbContext();
        context.Sales.Add(SeedReplaceSale(context));
        await context.SaveChangesAsync();

        var service = CreateReplaceService(context, ReplaceProduct());
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.UserId).Returns("1");
        currentUser.SetupGet(u => u.UserRole).Returns(UserRole.Admin);

        var controller = new SalesController(service, currentUser.Object, new IdempotencyService(context));
        AttachReplaceHttpContext(controller, "replace-http-replay");

        var request = new AddItemRequest
        {
            ProductId = ReplaceProductId,
            Quantity = 1m,
            ExchangeRate = ReplaceRate,
            CustomUnitPriceUsd = 8m,
            CustomUnitPriceLocal = 320m,
            ReplaceSaleItemId = ReplaceItemId
        };

        var first = await controller.AddItemAsync(1, request);
        Assert.IsType<OkObjectResult>(first.Result);
        Assert.Equal("MISS", controller.Response.Headers["X-Cache-Lookup"].ToString());

        AttachReplaceHttpContext(controller, "replace-http-replay");
        var replay = await controller.AddItemAsync(1, request);
        var replayContent = Assert.IsType<ContentResult>(replay.Result);
        Assert.Equal("HIT", controller.Response.Headers["X-Cache-Lookup"].ToString());

        var replaySale = System.Text.Json.JsonSerializer.Deserialize<SaleDto>(replayContent.Content!);
        Assert.NotNull(replaySale);
        Assert.Single(replaySale!.Items);
        Assert.Equal(1, await context.SaleItems.CountAsync());
    }

    private static void AttachReplaceHttpContext(ControllerBase controller, string idempotencyKey)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "1"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"))
        };
        httpContext.Request.Headers["Idempotency-Key"] = idempotencyKey;
        httpContext.Request.Path = "/api/sales/1/items";
        httpContext.Request.Method = "POST";
        httpContext.Response.Body = new System.IO.MemoryStream();
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }
}
