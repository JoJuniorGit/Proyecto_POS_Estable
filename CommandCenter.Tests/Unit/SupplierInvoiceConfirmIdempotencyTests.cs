using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Backend.API.Controllers;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Wave 1 S4 (#4 sibling): confirmacion atomica de factura de proveedor con idempotencia
/// transaccional en una unica transaccion de InventoryDbContext (IdempotentRequests +
/// actualizacion de inventario, movimientos de stock y estado Applied).
/// </summary>
public class SupplierInvoiceConfirmIdempotencyTests
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ConfirmAsync_SameKeyAndPayload_ReplaysOriginalInvoiceWithoutDuplicateStockOrNotDraftError()
    {
        var (context, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var contextScope = context;
        var (invoice, product, line) = await SeedDraftInvoiceAsync(context, "CONF-REPLAY-01");
        var service = CreateService(context);
        var request = CreateConfirmRequest(line.Id);

        var firstIdempotency = CreateIdempotency(invoice.Id, "confirm-key-replay", "payload-replay");
        var first = await service.ConfirmAsync(invoice.Id, request, CancellationToken.None, firstIdempotency);

        Assert.Equal(nameof(SupplierInvoiceStatus.Applied), first.Status);
        Assert.True(firstIdempotency.PersistedInTransaction);
        Assert.False(firstIdempotency.WasReplay);
        Assert.False(firstIdempotency.IsMismatch);

        var replayIdempotency = CreateIdempotency(invoice.Id, "confirm-key-replay", "payload-replay");
        var second = await service.ConfirmAsync(invoice.Id, request, CancellationToken.None, replayIdempotency);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Status, second.Status);
        Assert.Equal(first.Currency, second.Currency);
        Assert.Equal(first.AppliedRate, second.AppliedRate);
        var firstLine = Assert.Single(first.Lines);
        var secondLine = Assert.Single(second.Lines);
        Assert.Equal(firstLine.Id, secondLine.Id);
        Assert.Equal(firstLine.SuggestedRetailPriceUSD, secondLine.SuggestedRetailPriceUSD);
        Assert.True(replayIdempotency.WasReplay);
        Assert.True(replayIdempotency.PersistedInTransaction);
        Assert.False(replayIdempotency.IsMismatch);

        var savedProduct = await context.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        var savedInvoice = await context.SupplierInvoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(8m, savedProduct.StockQuantity);
        Assert.Equal(SupplierInvoiceStatus.Applied, savedInvoice.Status);
        Assert.Equal(1, await context.StockMovements.AsNoTracking().CountAsync());

        var stored = await ReadStoredIdempotencyRowAsync(context, "confirm-key-replay");
        Assert.NotNull(stored);
        Assert.Equal(StatusCodes.Status200OK, stored!.StatusCode);
        Assert.Contains($"\"id\":{first.Id}", stored.ResponseBody, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"Applied\"", stored.ResponseBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmAsync_SameKeyDifferentPayload_ThrowsConflictWithoutMutatingInventory()
    {
        var (context, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var contextScope = context;
        var (invoice, product, line) = await SeedDraftInvoiceAsync(context, "CONF-MISMATCH-01");
        var service = CreateService(context);
        var request = CreateConfirmRequest(line.Id);

        await service.ConfirmAsync(
            invoice.Id,
            request,
            CancellationToken.None,
            CreateIdempotency(invoice.Id, "confirm-key-conflict", "payload-one"));

        var mismatchIdempotency = CreateIdempotency(invoice.Id, "confirm-key-conflict", "payload-two");
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfirmAsync(invoice.Id, request, CancellationToken.None, mismatchIdempotency));

        Assert.Equal(SupplierInvoiceStageIdempotency.PayloadMismatchMessage, exception.Message);
        Assert.True(mismatchIdempotency.IsMismatch);
        Assert.False(mismatchIdempotency.WasReplay);

        var savedProduct = await context.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(8m, savedProduct.StockQuantity);
        Assert.Equal(1, await context.StockMovements.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task ConfirmAsync_SameKeyDifferentUser_ThrowsConflictWithoutMutatingInventory()
    {
        var (context, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var contextScope = context;
        var (invoice, product, line) = await SeedDraftInvoiceAsync(context, "CONF-USER-01");
        var service = CreateService(context);
        var request = CreateConfirmRequest(line.Id);

        await service.ConfirmAsync(
            invoice.Id,
            request,
            CancellationToken.None,
            CreateIdempotency(invoice.Id, "confirm-key-user", "payload-shared", userId: 7));

        var otherUser = CreateIdempotency(invoice.Id, "confirm-key-user", "payload-shared", userId: 8);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfirmAsync(invoice.Id, request, CancellationToken.None, otherUser));

        Assert.Equal(SupplierInvoiceStageIdempotency.PayloadMismatchMessage, exception.Message);
        Assert.True(otherUser.IsMismatch);

        var savedProduct = await context.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(8m, savedProduct.StockQuantity);
        Assert.Equal(1, await context.StockMovements.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task ConfirmAsync_WhenFailureOccursMidTransaction_RollsBackIdempotencyReservationAndAllowsRetry()
    {
        var (context, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var contextScope = context;
        var (invoice, product, line) = await SeedDraftInvoiceAsync(context, "CONF-ROLLBACK-01");
        product.IsDeleted = true;
        await context.SaveChangesAsync();

        var service = CreateService(context);
        var request = CreateConfirmRequest(line.Id);

        var failedIdempotency = CreateIdempotency(invoice.Id, "confirm-key-retry", "payload-retry");
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.ConfirmAsync(invoice.Id, request, CancellationToken.None, failedIdempotency));

        Assert.False(failedIdempotency.PersistedInTransaction);
        Assert.Equal(0, await CountIdempotencyRowsAsync(context, "confirm-key-retry"));

        var trackedProduct = await context.Products.SingleAsync(p => p.Id == product.Id);
        trackedProduct.IsDeleted = false;
        await context.SaveChangesAsync();

        var retryIdempotency = CreateIdempotency(invoice.Id, "confirm-key-retry", "payload-retry");
        var confirmed = await service.ConfirmAsync(invoice.Id, request, CancellationToken.None, retryIdempotency);

        Assert.Equal(nameof(SupplierInvoiceStatus.Applied), confirmed.Status);
        Assert.True(retryIdempotency.PersistedInTransaction);
        Assert.False(retryIdempotency.WasReplay);
        Assert.Equal(1, await CountIdempotencyRowsAsync(context, "confirm-key-retry"));
    }

    [Fact]
    public async Task ConfirmAsync_WhenInProgressRowExists_ThrowsInProgressConflict()
    {
        var (context, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var contextScope = context;
        var (invoice, product, line) = await SeedDraftInvoiceAsync(context, "CONF-INPROG-01");
        var idempotency = CreateIdempotency(invoice.Id, "confirm-key-inprog", "payload-inprog");
        await InsertIdempotencyRowAsync(
            context,
            idempotency.Key,
            idempotency.RequestPath,
            idempotency.PayloadHash,
            StatusCodes.Status200OK,
            string.Empty,
            idempotency.UserId,
            DateTime.UtcNow.AddHours(1));

        var service = CreateService(context);
        var request = CreateConfirmRequest(line.Id);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfirmAsync(invoice.Id, request, CancellationToken.None, idempotency));

        Assert.Equal(SupplierInvoiceStageIdempotency.InProgressMessage, exception.Message);
        var savedProduct = await context.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        var savedInvoice = await context.SupplierInvoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        Assert.Equal(5m, savedProduct.StockQuantity);
        Assert.Equal(SupplierInvoiceStatus.Draft, savedInvoice.Status);
        Assert.Equal(0, await context.StockMovements.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task ConfirmAsync_WhenConcurrentUniqueViolationResolvesAsReplay_ReturnsWinningDtoWithoutApplyingTwice()
    {
        var (seedContext, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var seedScope = seedContext;
        var (invoice, product, line) = await SeedDraftInvoiceAsync(seedContext, "CONF-COLLISION-REPLAY");

        var winningDto = new SupplierInvoiceDetailDto(
            invoice.Id,
            invoice.SupplierId,
            nameof(SupplierInvoiceStatus.Applied),
            CurrencyCodes.Usd,
            1m,
            new[]
            {
                new SupplierInvoiceLineDto(
                    line.Id,
                    null,
                    null,
                    product.Name,
                    3m,
                    8m,
                    8m,
                    nameof(SupplierInvoiceLineStatus.Update),
                    product.Id,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    10m,
                    10m,
                    true,
                    nameof(MatchMethod.Barcode),
                    null,
                    null,
                    null)
            });
        var idempotency = CreateIdempotency(invoice.Id, "confirm-collision-replay", "payload-collision");
        var interceptor = new SimulatedIdempotencyCollisionInterceptor(
            idempotency.Key,
            idempotency.RequestPath,
            idempotency.PayloadHash,
            JsonSerializer.Serialize(winningDto, WebJsonOptions),
            idempotency.UserId);

        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;
        await using var context = new InventoryDbContext(options);
        var service = CreateService(context);

        var result = await service.ConfirmAsync(
            invoice.Id,
            CreateConfirmRequest(line.Id),
            CancellationToken.None,
            idempotency);

        Assert.Equal(winningDto.Id, result.Id);
        Assert.Equal(nameof(SupplierInvoiceStatus.Applied), result.Status);
        Assert.True(idempotency.WasReplay);
        Assert.True(idempotency.PersistedInTransaction);
        Assert.False(idempotency.IsMismatch);

        var savedProduct = await seedContext.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(5m, savedProduct.StockQuantity);
        Assert.Equal(0, await seedContext.StockMovements.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task ConfirmAsync_WhenConcurrentUniqueViolationResolvesAsMismatch_ThrowsPayloadMismatch()
    {
        var (seedContext, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var seedScope = seedContext;
        var (invoice, product, line) = await SeedDraftInvoiceAsync(seedContext, "CONF-COLLISION-MISMATCH");

        var idempotency = CreateIdempotency(invoice.Id, "confirm-collision-mismatch", "payload-second");
        var interceptor = new SimulatedIdempotencyCollisionInterceptor(
            idempotency.Key,
            idempotency.RequestPath,
            SHA256.HashData(Encoding.UTF8.GetBytes("payload-first")),
            "{\"id\":999,\"status\":\"Applied\"}",
            idempotency.UserId);

        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;
        await using var context = new InventoryDbContext(options);
        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ConfirmAsync(
                invoice.Id,
                CreateConfirmRequest(line.Id),
                CancellationToken.None,
                idempotency));

        Assert.Equal(SupplierInvoiceStageIdempotency.PayloadMismatchMessage, exception.Message);
        Assert.True(idempotency.IsMismatch);
        Assert.False(idempotency.WasReplay);

        var savedProduct = await seedContext.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(5m, savedProduct.StockQuantity);
        Assert.Equal(0, await seedContext.StockMovements.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task ConfirmAsync_WithNonRelationalContextAndIdempotency_SkipsRawSqlAndAppliesNormally()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var (invoice, product, line) = await SeedDraftInvoiceAsync(context, "CONF-INMEM-01");
        var service = CreateService(context);
        var idempotency = CreateIdempotency(invoice.Id, "confirm-inmem-key", "payload-inmem");

        var result = await service.ConfirmAsync(
            invoice.Id,
            CreateConfirmRequest(line.Id),
            CancellationToken.None,
            idempotency);

        Assert.Equal(nameof(SupplierInvoiceStatus.Applied), result.Status);
        Assert.False(idempotency.PersistedInTransaction);
        var savedProduct = await context.Products.SingleAsync(p => p.Id == product.Id);
        Assert.Equal(8m, savedProduct.StockQuantity);
    }

    [Fact]
    public async Task ConfirmEndpoint_DuplicateKeyReplaysOriginalInvoice_AndDifferentPayloadReturnsConflict()
    {
        var (inventoryContext, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var inventoryScope = inventoryContext;
        var (invoice, product, line) = await SeedDraftInvoiceAsync(inventoryContext, "CONF-HTTP-01");

        using var salesContext = TestDatabaseFactory.CreateSqliteSalesDbContext(connection);
        var invoiceService = CreateService(inventoryContext);
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(user => user.UserId).Returns("7");
        var idempotencyService = new IdempotencyService(salesContext);

        await using var application = await CreateApplicationAsync(
            invoiceService,
            idempotencyService,
            currentUser.Object);
        using var client = application.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Admin");

        const string key = "confirm-http-key-1";
        var payload = CreateConfirmRequest(line.Id);

        using var firstResponse = await PostConfirmAsync(client, invoice.Id, payload, key);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var confirmed = await firstResponse.Content.ReadFromJsonAsync<SupplierInvoiceDetailDto>();
        Assert.NotNull(confirmed);
        Assert.Equal(nameof(SupplierInvoiceStatus.Applied), confirmed!.Status);

        var storedAfterFirst = await ReadStoredIdempotencyRowAsync(inventoryContext, key);
        Assert.NotNull(storedAfterFirst);
        Assert.Equal(StatusCodes.Status200OK, storedAfterFirst!.StatusCode);
        Assert.Equal(1, await CountIdempotencyRowsAsync(inventoryContext, key));

        using var replayResponse = await PostConfirmAsync(client, invoice.Id, payload, key);
        Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
        Assert.Equal("HIT", replayResponse.Headers.GetValues("X-Cache-Lookup").Single());
        var replayed = await replayResponse.Content.ReadFromJsonAsync<SupplierInvoiceDetailDto>();
        Assert.NotNull(replayed);
        Assert.Equal(confirmed.Id, replayed!.Id);
        Assert.Equal(confirmed.Status, replayed.Status);

        var savedProductAfterReplay = await inventoryContext.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(8m, savedProductAfterReplay.StockQuantity);
        Assert.Equal(1, await inventoryContext.StockMovements.AsNoTracking().CountAsync());

        var differentPayload = new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, 45m, null)
        });
        using var conflictResponse = await PostConfirmAsync(client, invoice.Id, differentPayload, key);
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
        var conflictBody = await conflictResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            SupplierInvoiceStageIdempotency.PayloadMismatchMessage,
            conflictBody.GetProperty("detail").GetString());

        var savedProductAfterConflict = await inventoryContext.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(8m, savedProductAfterConflict.StockQuantity);
        Assert.Equal(1, await inventoryContext.StockMovements.AsNoTracking().CountAsync());
        Assert.Equal(1, await CountIdempotencyRowsAsync(inventoryContext, key));
    }

    [Fact]
    public async Task ConfirmEndpoint_WhenServiceResolvesReplay_SetsHitHeaderAndReturnsJsonContent()
    {
        var dto = CreateSampleDetailDto(45);
        var serviceMock = new Mock<ISupplierInvoiceService>();
        serviceMock
            .Setup(s => s.ConfirmAsync(
                45,
                It.IsAny<ConfirmSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<SupplierInvoiceStageIdempotency?>()))
            .Callback<int, ConfirmSupplierInvoiceRequestDto, CancellationToken, SupplierInvoiceStageIdempotency?>(
                (_, _, _, idem) =>
                {
                    Assert.NotNull(idem);
                    idem!.WasReplay = true;
                    idem.PersistedInTransaction = true;
                })
            .ReturnsAsync(dto);

        var controller = CreateControllerWithNewIdempotency(serviceMock.Object, "CONFIRM-RACE-REPLAY", out _);
        var actionResult = await controller.ConfirmAsync(45, CreateConfirmRequest(1), CancellationToken.None);

        var content = Assert.IsType<ContentResult>(actionResult.Result);
        Assert.Equal("application/json", content.ContentType);
        Assert.Contains("\"id\":45", content.Content);
        Assert.Equal("HIT", controller.Response.Headers["X-Cache-Lookup"].ToString());
    }

    [Fact]
    public async Task ConfirmEndpoint_WithNewIdempotencyKey_DoesNotCallRegisterSuccessAsyncAndForwardsContext()
    {
        var dto = CreateSampleDetailDto(45);
        SupplierInvoiceStageIdempotency? captured = null;
        var serviceMock = new Mock<ISupplierInvoiceService>();
        serviceMock
            .Setup(s => s.ConfirmAsync(
                45,
                It.IsAny<ConfirmSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<SupplierInvoiceStageIdempotency?>()))
            .Callback<int, ConfirmSupplierInvoiceRequestDto, CancellationToken, SupplierInvoiceStageIdempotency?>(
                (_, _, _, idem) => captured = idem)
            .ReturnsAsync(dto);

        var controller = CreateControllerWithNewIdempotency(serviceMock.Object, "CONFIRM-NEW-KEY", out var idempotencyMock);
        var actionResult = await controller.ConfirmAsync(45, CreateConfirmRequest(1), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var returned = Assert.IsType<SupplierInvoiceDetailDto>(ok.Value);
        Assert.Equal(45, returned.Id);
        Assert.NotNull(captured);
        Assert.Equal("CONFIRM-NEW-KEY", captured!.Key);
        Assert.Equal("/api/supplier-invoices/45/confirm", captured.RequestPath);
        Assert.Equal(7, captured.UserId);
        Assert.Equal(TimeSpan.FromHours(1), captured.Ttl);
        idempotencyMock.Verify(
            s => s.RegisterSuccessAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<int>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ConfirmEndpoint_WhenServiceFlagsMismatch_Returns409Conflict()
    {
        var serviceMock = new Mock<ISupplierInvoiceService>();
        serviceMock
            .Setup(s => s.ConfirmAsync(
                45,
                It.IsAny<ConfirmSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<SupplierInvoiceStageIdempotency?>()))
            .Callback<int, ConfirmSupplierInvoiceRequestDto, CancellationToken, SupplierInvoiceStageIdempotency?>(
                (_, _, _, idem) => idem!.IsMismatch = true)
            .ThrowsAsync(new InvalidOperationException(SupplierInvoiceStageIdempotency.PayloadMismatchMessage));

        var controller = CreateControllerWithNewIdempotency(serviceMock.Object, "CONFIRM-RACE-MISMATCH", out _);
        var actionResult = await controller.ConfirmAsync(45, CreateConfirmRequest(1), CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(actionResult.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal(IdempotencyRequestResolver.PayloadMismatchMessage, problem.Detail);
    }

    [Fact]
    public async Task ConfirmEndpoint_WhenServiceThrowsIdempotencyUniqueViolation_Returns409Conflict()
    {
        const string message = "SQLite Error 19: 'UNIQUE constraint failed: IdempotentRequests.Key, IdempotentRequests.RequestPath'.";
        var uniqueEx = new DbUpdateException(message, new SqliteException(message, 19));
        var serviceMock = new Mock<ISupplierInvoiceService>();
        serviceMock
            .Setup(s => s.ConfirmAsync(
                45,
                It.IsAny<ConfirmSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<SupplierInvoiceStageIdempotency?>()))
            .ThrowsAsync(uniqueEx);

        var controller = CreateControllerWithNewIdempotency(serviceMock.Object, "CONFIRM-RACE-UNIQUE", out _);
        var actionResult = await controller.ConfirmAsync(45, CreateConfirmRequest(1), CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(actionResult.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal("Operación concurrente en progreso para esta clave de idempotencia.", problem.Detail);
    }

    [Fact]
    public async Task ConfirmEndpoint_WhenServiceThrowsInProgress_Returns409Conflict()
    {
        var serviceMock = new Mock<ISupplierInvoiceService>();
        serviceMock
            .Setup(s => s.ConfirmAsync(
                45,
                It.IsAny<ConfirmSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<SupplierInvoiceStageIdempotency?>()))
            .ThrowsAsync(new InvalidOperationException(SupplierInvoiceStageIdempotency.InProgressMessage));

        var controller = CreateControllerWithNewIdempotency(serviceMock.Object, "CONFIRM-RACE-INPROG", out _);
        var actionResult = await controller.ConfirmAsync(45, CreateConfirmRequest(1), CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(actionResult.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(conflict.Value);
        Assert.Equal(SupplierInvoiceStageIdempotency.InProgressMessage, problem.Detail);
    }

    [Fact]
    public async Task ConfirmEndpoint_WithoutIdempotencyKey_CallsThreeArgumentOverloadAndReturnsOk()
    {
        var dto = CreateSampleDetailDto(45);
        var serviceMock = new Mock<ISupplierInvoiceService>();
        serviceMock
            .Setup(s => s.ConfirmAsync(45, It.IsAny<ConfirmSupplierInvoiceRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dto);

        var currentUserMock = new Mock<ICurrentUserService>();
        currentUserMock.SetupGet(u => u.UserId).Returns("7");
        var idempotencyMock = new Mock<IIdempotencyService>(MockBehavior.Strict);

        var controller = new SupplierInvoicesController(
            serviceMock.Object,
            Mock.Of<IOcrExtractionService>(),
            currentUserMock.Object,
            idempotencyMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var actionResult = await controller.ConfirmAsync(45, CreateConfirmRequest(1), CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var returned = Assert.IsType<SupplierInvoiceDetailDto>(ok.Value);
        Assert.Equal(45, returned.Id);
        serviceMock.Verify(
            s => s.ConfirmAsync(45, It.IsAny<ConfirmSupplierInvoiceRequestDto>(), It.IsAny<CancellationToken>()),
            Times.Once);
        serviceMock.Verify(
            s => s.ConfirmAsync(
                It.IsAny<int>(),
                It.IsAny<ConfirmSupplierInvoiceRequestDto>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<SupplierInvoiceStageIdempotency?>()),
            Times.Never);
    }

    private static SupplierInvoicesController CreateControllerWithNewIdempotency(
        ISupplierInvoiceService service,
        string key,
        out Mock<IIdempotencyService> idempotencyMock)
    {
        var currentUserMock = new Mock<ICurrentUserService>();
        currentUserMock.SetupGet(u => u.UserId).Returns("7");

        idempotencyMock = new Mock<IIdempotencyService>();
        idempotencyMock.Setup(i => i.ValidateKeyFormat(key, out It.Ref<string?>.IsAny))
            .Returns(true);
        idempotencyMock.Setup(i => i.ComputePayloadHash(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>()))
            .Returns(SHA256.HashData(Encoding.UTF8.GetBytes("payload")));
        idempotencyMock.Setup(i => i.CheckAsync(key, It.IsAny<string>(), It.IsAny<byte[]>(), 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(IdempotencyCheckResult.New());

        var services = new ServiceCollection();
        services.AddSingleton(new IdempotencyTtl(TimeSpan.FromHours(1)));
        var httpContext = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        httpContext.Request.Method = "POST";
        httpContext.Request.Headers["Idempotency-Key"] = key;

        return new SupplierInvoicesController(
            service,
            Mock.Of<IOcrExtractionService>(),
            currentUserMock.Object,
            idempotencyMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private static async Task<HttpResponseMessage> PostConfirmAsync(
        HttpClient client,
        int invoiceId,
        ConfirmSupplierInvoiceRequestDto payload,
        string idempotencyKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/supplier-invoices/{invoiceId}/confirm")
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request);
    }

    private static async Task<WebApplication> CreateApplicationAsync(
        ISupplierInvoiceService invoiceService,
        IIdempotencyService idempotencyService,
        ICurrentUserService currentUserService)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Idempotency:RequireCashSessionAndInvoiceStage"] = "false"
        });
        builder.Services.AddRouting();
        builder.Services.Configure<MvcOptions>(options =>
            options.SuppressAsyncSuffixInActionNames = false);
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(SupplierInvoicesController).Assembly);
        builder.Services.AddAuthentication("TestAuth")
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("TestAuth", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IConfiguration>(builder.Configuration);
        builder.Services.AddSingleton<ISupplierInvoiceService>(invoiceService);
        builder.Services.AddSingleton<IIdempotencyService>(idempotencyService);
        builder.Services.AddSingleton<ICurrentUserService>(currentUserService);
        builder.Services.AddSingleton(new IdempotencyTtl(TimeSpan.FromHours(1)));
        builder.Services.AddScoped<IOcrExtractionService>(_ => Mock.Of<IOcrExtractionService>());

        var application = builder.Build();
        application.UseRouting();
        application.UseAuthentication();
        application.UseAuthorization();
        application.MapControllers();
        await application.StartAsync();
        return application;
    }

    private static async Task<(InventoryDbContext Context, SqliteConnection Connection)> CreateInventoryDbWithIdempotencyTableAsync()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteInventoryDbContext();
        await context.Database.ExecuteSqlRawAsync(
            "CREATE TABLE IF NOT EXISTS \"IdempotentRequests\" (" +
            "\"Id\" INTEGER PRIMARY KEY AUTOINCREMENT, " +
            "\"Key\" TEXT NOT NULL, " +
            "\"RequestPath\" TEXT NOT NULL, " +
            "\"PayloadHash\" BLOB NOT NULL, " +
            "\"StatusCode\" INTEGER NOT NULL, " +
            "\"ResponseBody\" TEXT NOT NULL, " +
            "\"UserId\" INTEGER NULL, " +
            "\"CreatedAtUtc\" TEXT NOT NULL, " +
            "\"ExpiresAtUtc\" TEXT NOT NULL)");
        await context.Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_IdempotentRequests_Key_RequestPath\" " +
            "ON \"IdempotentRequests\" (\"Key\", \"RequestPath\")");
        return (context, connection);
    }

    private static async Task<(SupplierInvoice Invoice, Product Product, SupplierInvoiceLine Line)> SeedDraftInvoiceAsync(
        InventoryDbContext context,
        string sku)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var supplier = new Supplier
        {
            RifOrNit = $"J-{suffix}",
            NormalizedRifOrNit = $"J{suffix}".ToUpperInvariant(),
            CommercialName = $"Idempotent Confirm Supplier {suffix}",
            NormalizedCommercialName = $"IDEMPOTENT CONFIRM SUPPLIER {suffix}".ToUpperInvariant()
        };
        var product = new Product
        {
            Name = sku,
            SKU = sku,
            CostPriceUSD = 4m,
            Cost = 4m,
            ProfitMarginRetail = 25m,
            ProfitMarginWholesale = 25m,
            ProfitPercentage = 25m,
            PriceUSD = 5m,
            PriceRetailUSD = 5m,
            PriceWholesaleUSD = 5m,
            PriceBsS = 200m,
            LastConversionRate = 40m,
            StockQuantity = 5m
        };
        var line = new SupplierInvoiceLine
        {
            Name = product.Name,
            Quantity = 3m,
            UnitCostDocument = 8m,
            UnitCostUSD = 8m,
            Status = SupplierInvoiceLineStatus.Update,
            ResolvedProduct = product,
            MatchMethod = MatchMethod.Barcode
        };
        var invoice = new SupplierInvoice
        {
            Supplier = supplier,
            Status = SupplierInvoiceStatus.Draft,
            Currency = CurrencyCodes.Usd,
            AppliedRate = 1m,
            Lines = new List<SupplierInvoiceLine> { line }
        };

        context.SupplierInvoices.Add(invoice);
        await context.SaveChangesAsync();
        return (invoice, product, line);
    }

    private static ConfirmSupplierInvoiceRequestDto CreateConfirmRequest(int lineId) => new(new[]
    {
        new ConfirmLineDto(lineId, true, null, null)
    });

    private static SupplierInvoiceStageIdempotency CreateIdempotency(
        int invoiceId,
        string key,
        string payload,
        int? userId = 7,
        TimeSpan? ttl = null) => new(
        key,
        $"/api/supplier-invoices/{invoiceId}/confirm",
        SHA256.HashData(Encoding.UTF8.GetBytes(payload)),
        userId,
        ttl ?? TimeSpan.FromHours(1));

    private static SupplierInvoiceService CreateService(InventoryDbContext context) => new(
        context,
        Mock.Of<ISystemSettingsService>(),
        Mock.Of<ISupplierProductSimilaritySearch>(),
        Mock.Of<ICurrentUserService>(),
        Mock.Of<IProductManagementService>());

    private static SupplierInvoiceDetailDto CreateSampleDetailDto(int invoiceId) => new(
        invoiceId,
        1,
        nameof(SupplierInvoiceStatus.Applied),
        CurrencyCodes.Usd,
        1m,
        Array.Empty<SupplierInvoiceLineDto>());

    private static Task<StoredIdempotencyRow?> ReadStoredIdempotencyRowAsync(InventoryDbContext context, string key) =>
        context.Database
            .SqlQueryRaw<StoredIdempotencyRow>(
                "SELECT \"StatusCode\", \"ResponseBody\" FROM \"IdempotentRequests\" WHERE \"Key\" = {0}",
                key)
            .FirstOrDefaultAsync();

    private static Task<int> CountIdempotencyRowsAsync(InventoryDbContext context, string key) =>
        context.Database
            .SqlQueryRaw<int>(
                "SELECT COUNT(*) AS \"Value\" FROM \"IdempotentRequests\" WHERE \"Key\" = {0}",
                key)
            .SingleAsync();

    private static async Task InsertIdempotencyRowAsync(
        InventoryDbContext context,
        string key,
        string requestPath,
        byte[] payloadHash,
        int statusCode,
        string responseBody,
        int? userId,
        DateTime expiresAtUtc)
    {
        await context.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"IdempotentRequests\" (\"Key\", \"RequestPath\", \"PayloadHash\", \"StatusCode\", \"ResponseBody\", \"UserId\", \"CreatedAtUtc\", \"ExpiresAtUtc\") " +
            "VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7})",
            new object[]
            {
                key,
                requestPath,
                payloadHash,
                statusCode,
                responseBody,
                userId.HasValue ? (object)userId.Value : DBNull.Value,
                DateTime.UtcNow,
                expiresAtUtc
            });
    }

    private sealed class StoredIdempotencyRow
    {
        public int StatusCode { get; set; }
        public string ResponseBody { get; set; } = string.Empty;
    }

    private sealed class SimulatedIdempotencyCollisionInterceptor : DbCommandInterceptor
    {
        private readonly string _winningKey;
        private readonly string _winningPath;
        private readonly byte[] _winningPayloadHash;
        private readonly string _winningResponseBody;
        private readonly int? _winningUserId;
        private bool _collisionThrown;
        private bool _winnerInserted;

        public SimulatedIdempotencyCollisionInterceptor(
            string winningKey,
            string winningPath,
            byte[] winningPayloadHash,
            string winningResponseBody,
            int? winningUserId)
        {
            _winningKey = winningKey;
            _winningPath = winningPath;
            _winningPayloadHash = winningPayloadHash;
            _winningResponseBody = winningResponseBody;
            _winningUserId = winningUserId;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_collisionThrown && command.CommandText.Contains("INSERT INTO \"IdempotentRequests\"", StringComparison.Ordinal))
            {
                _collisionThrown = true;
                throw new SqliteException(
                    "SQLite Error 19: 'UNIQUE constraint failed: IdempotentRequests.Key, IdempotentRequests.RequestPath'.",
                    19);
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (_collisionThrown
                && !_winnerInserted
                && command.Transaction is null
                && command.CommandText.Contains("FROM \"IdempotentRequests\"", StringComparison.Ordinal))
            {
                _winnerInserted = true;
                await using var insert = command.Connection!.CreateCommand();
                insert.CommandText =
                    "INSERT INTO \"IdempotentRequests\" (\"Key\", \"RequestPath\", \"PayloadHash\", \"StatusCode\", \"ResponseBody\", \"UserId\", \"CreatedAtUtc\", \"ExpiresAtUtc\") " +
                    "VALUES (@key, @path, @hash, 200, @body, @userId, @createdAt, @expiresAt)";
                AddParameter(insert, "@key", _winningKey);
                AddParameter(insert, "@path", _winningPath);
                AddParameter(insert, "@hash", _winningPayloadHash);
                AddParameter(insert, "@body", _winningResponseBody);
                AddParameter(insert, "@userId", _winningUserId.HasValue ? _winningUserId.Value : DBNull.Value);
                var now = DateTime.UtcNow;
                AddParameter(insert, "@createdAt", now);
                AddParameter(insert, "@expiresAt", now.AddHours(1));
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }

        private static void AddParameter(DbCommand command, string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    private sealed class TestAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public TestAuthenticationHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Test-Role"].ToString();
            if (string.IsNullOrWhiteSpace(role))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "7"),
                new Claim(ClaimTypes.Role, role)
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
