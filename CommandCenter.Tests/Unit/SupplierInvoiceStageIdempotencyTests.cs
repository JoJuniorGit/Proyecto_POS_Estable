using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Wave 1 S4 (#4): staging de factura de proveedor con idempotencia atomica en una unica
/// transaccion de InventoryDbContext (IdempotentRequests + SupplierInvoices).
/// </summary>
public class SupplierInvoiceStageIdempotencyTests
{
    [Fact]
    public async Task StageAsync_SameKeyAndPayload_ReplaysOriginalInvoiceWithoutSecondDraft()
    {
        var (context, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var contextScope = context;
        var supplier = await AddSupplierAsync(context);
        var service = CreateService(context);
        var request = CreateRequest(supplier.Id);

        var first = await service.StageAsync(
            request,
            CancellationToken.None,
            CreateIdempotency("stage-key-replay", "payload-replay"));
        var replayIdempotency = CreateIdempotency("stage-key-replay", "payload-replay");
        var second = await service.StageAsync(request, CancellationToken.None, replayIdempotency);

        Assert.Equal(first.Id, second.Id);
        Assert.True(replayIdempotency.WasReplay);
        Assert.True(replayIdempotency.PersistedInTransaction);
        Assert.Equal(1, await context.SupplierInvoices.AsNoTracking().CountAsync());
        Assert.Equal(1, await context.SupplierInvoiceLines.AsNoTracking().CountAsync());

        var storedBody = await context.Database
            .SqlQueryRaw<string>(
                "SELECT \"ResponseBody\" AS \"Value\" FROM \"IdempotentRequests\" WHERE \"Key\" = {0}",
                "stage-key-replay")
            .SingleAsync();
        Assert.Contains($"\"id\":{first.Id}", storedBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StageAsync_SameKeyDifferentPayload_ThrowsConflictAndKeepsSingleDraft()
    {
        var (context, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var contextScope = context;
        var supplier = await AddSupplierAsync(context);
        var service = CreateService(context);
        var request = CreateRequest(supplier.Id);

        await service.StageAsync(
            request,
            CancellationToken.None,
            CreateIdempotency("stage-key-conflict", "payload-one"));
        var mismatchIdempotency = CreateIdempotency("stage-key-conflict", "payload-two");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StageAsync(request, CancellationToken.None, mismatchIdempotency));

        Assert.Equal(SupplierInvoiceStageIdempotency.PayloadMismatchMessage, exception.Message);
        Assert.True(mismatchIdempotency.IsMismatch);
        Assert.Equal(1, await context.SupplierInvoices.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task StageAsync_SameKeyDifferentUser_ThrowsConflictWithoutSecondDraft()
    {
        var (context, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var contextScope = context;
        var supplier = await AddSupplierAsync(context);
        var service = CreateService(context);
        var request = CreateRequest(supplier.Id);

        await service.StageAsync(
            request,
            CancellationToken.None,
            CreateIdempotency("stage-key-user", "payload-shared", userId: 7));
        var otherUser = CreateIdempotency("stage-key-user", "payload-shared", userId: 8);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StageAsync(request, CancellationToken.None, otherUser));

        Assert.Equal(SupplierInvoiceStageIdempotency.PayloadMismatchMessage, exception.Message);
        Assert.True(otherUser.IsMismatch);
        Assert.Equal(1, await context.SupplierInvoices.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task StageAsync_DifferentKeysSamePayload_StagesIndependentDrafts()
    {
        var (context, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var contextScope = context;
        var supplier = await AddSupplierAsync(context);
        var service = CreateService(context);
        var request = CreateRequest(supplier.Id);

        var first = await service.StageAsync(
            request,
            CancellationToken.None,
            CreateIdempotency("stage-key-a", "payload-shared"));
        var second = await service.StageAsync(
            request,
            CancellationToken.None,
            CreateIdempotency("stage-key-b", "payload-shared"));

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, await context.SupplierInvoices.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task StageEndpoint_DuplicateKeyReplaysOriginalInvoice_AndDifferentPayloadReturnsConflict()
    {
        var (inventoryContext, connection) = await CreateInventoryDbWithIdempotencyTableAsync();
        await using var connectionScope = connection;
        await using var inventoryScope = inventoryContext;
        var supplier = await AddSupplierAsync(inventoryContext);
        var supplierId = supplier.Id;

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

        const string key = "stage-http-key-1";
        var payload = CreateRequest(supplierId);

        using var firstResponse = await PostStageAsync(client, payload, key);
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        var created = await firstResponse.Content.ReadFromJsonAsync<SupplierInvoiceDetailDto>();
        Assert.NotNull(created);

        using var replayResponse = await PostStageAsync(client, payload, key);
        Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
        Assert.Equal("HIT", replayResponse.Headers.GetValues("X-Cache-Lookup").Single());
        var replayed = await replayResponse.Content.ReadFromJsonAsync<SupplierInvoiceDetailDto>();
        Assert.NotNull(replayed);
        Assert.Equal(created!.Id, replayed!.Id);
        Assert.Equal(1, await inventoryContext.SupplierInvoices.AsNoTracking().CountAsync());

        using var conflictResponse = await PostStageAsync(
            client,
            CreateRequest(supplierId, productName: "Different product"),
            key);
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
        var conflictBody = await conflictResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            SupplierInvoiceStageIdempotency.PayloadMismatchMessage,
            conflictBody.GetProperty("detail").GetString());
        Assert.Equal(1, await inventoryContext.SupplierInvoices.AsNoTracking().CountAsync());
    }

    private static async Task<HttpResponseMessage> PostStageAsync(
        HttpClient client,
        StageSupplierInvoiceRequestDto payload,
        string idempotencyKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/supplier-invoices")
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
        builder.Services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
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

    private static SupplierInvoiceStageIdempotency CreateIdempotency(
        string key,
        string payload,
        int? userId = 7,
        TimeSpan? ttl = null) => new(
        key,
        "/api/supplier-invoices",
        SHA256.HashData(Encoding.UTF8.GetBytes(payload)),
        userId,
        ttl ?? TimeSpan.FromHours(1));

    private static SupplierInvoiceService CreateService(InventoryDbContext context)
    {
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(service => service.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync(0.30d.ToString(CultureInfo.InvariantCulture));
        var similaritySearch = new Mock<ISupplierProductSimilaritySearch>();
        similaritySearch.Setup(search => search.FindCandidatesAsync(
                It.IsAny<string>(),
                It.IsAny<double>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SupplierProductSimilarityCandidate>());

        return new SupplierInvoiceService(
            context,
            settings.Object,
            similaritySearch.Object,
            Mock.Of<ICurrentUserService>(),
            Mock.Of<IProductManagementService>());
    }

    private static async Task<Supplier> AddSupplierAsync(InventoryDbContext context)
    {
        var supplier = new Supplier
        {
            RifOrNit = "J-12345678-9",
            NormalizedRifOrNit = "J123456789",
            CommercialName = "Idempotent Staging Supplier",
            NormalizedCommercialName = "IDEMPOTENT STAGING SUPPLIER"
        };
        context.Suppliers.Add(supplier);
        await context.SaveChangesAsync();
        return supplier;
    }

    private static StageSupplierInvoiceRequestDto CreateRequest(
        int supplierId,
        string productName = "Unmatched product") => new(
        supplierId,
        null,
        null,
        new SupplierColumnMappingDto("Barcode", "SupplierCode", "Name", "Quantity", "UnitCost"),
        new[] { new StageLineDto(null, null, productName, 2m, 5m) },
        CurrencyCodes.Usd,
        1m);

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
