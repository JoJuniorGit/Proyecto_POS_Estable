using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sales.Module.Data;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Pipeline MVC real (TestServer + [ApiController]) para PUT /api/sales/customers/{id}:
/// el payload del modal Editar Cliente (RIF J-53165465, nombre de 50 caracteres, teléfono
/// formateado 0426-8888888, dirección opcional vacía, IsActive) responde 200 y no toca el perfil
/// crediticio; la entrada inválida responde 400 con errors por campo en español.
/// </summary>
public class CustomerUpdateEndpointTests
{
    [Fact]
    public async Task UpdateCustomer_BasicInfoPayload_ReturnsOkAndLeavesCreditProfileUntouched()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        await using var connectionScope = connection;
        await using var contextScope = context;

        var customer = new Customer
        {
            CedulaOrRif = "V-12345678",
            Name = "Cliente Original",
            Phone = "0412-1234567",
            Address = "Calle 1",
            CreditLimitUSD = 500m,
            IsCreditEnabled = true,
            PaymentTermDays = 45,
            CreditGraceDays = 5,
            CreditStatus = CreditStatus.ManuallyBlocked,
            CreditNotes = "Acuerdo original",
            IsActive = true
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();

        await using var app = await CreateApplicationAsync(context);
        using var client = CreateClient(app, "Admin");

        var name50 = ("Comercial Los Andes, C.A. & Hnos - " + new string('X', 50)).Substring(0, 50);
        using var response = await client.PutAsJsonAsync($"/api/sales/customers/{customer.Id}", new
        {
            cedulaOrRif = "J-53165465",
            name = name50,
            phone = "0426-8888888",
            address = "",
            creditLimitUSD = 9999m,
            isActive = false
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var body = payload.RootElement;
        Assert.Equal("J-53165465", body.GetProperty("cedulaOrRif").GetString());
        Assert.Equal(name50, body.GetProperty("name").GetString());
        Assert.Equal("0426-8888888", body.GetProperty("phone").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("address").ValueKind);
        Assert.False(body.GetProperty("isActive").GetBoolean());

        context.ChangeTracker.Clear();
        var persisted = await context.Customers.AsNoTracking().SingleAsync(c => c.Id == customer.Id);
        Assert.Equal("J-53165465", persisted.CedulaOrRif);
        Assert.Equal(name50, persisted.Name);
        Assert.Equal("0426-8888888", persisted.Phone);
        Assert.Null(persisted.Address);
        Assert.False(persisted.IsActive);
        Assert.Equal(500m, persisted.CreditLimitUSD);
        Assert.True(persisted.IsCreditEnabled);
        Assert.Equal(45, persisted.PaymentTermDays);
        Assert.Equal(5, persisted.CreditGraceDays);
        Assert.Equal(CreditStatus.ManuallyBlocked, persisted.CreditStatus);
        Assert.Equal("Acuerdo original", persisted.CreditNotes);
    }

    [Fact]
    public async Task UpdateCustomer_InvalidInput_Returns400WithSpanishFieldErrors()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        await using var connectionScope = connection;
        await using var contextScope = context;

        var customer = new Customer
        {
            CedulaOrRif = "V-12345678",
            Name = "Cliente Original",
            Phone = "0412-1234567",
            IsActive = true
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();

        await using var app = await CreateApplicationAsync(context);
        using var client = CreateClient(app, "Admin");

        using var response = await client.PutAsJsonAsync($"/api/sales/customers/{customer.Id}", new
        {
            cedulaOrRif = "XYZ-123",
            name = new string('N', 51),
            phone = "no-es-telefono",
            address = "",
            isActive = true
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = payload.RootElement;
        Assert.Equal("One or more validation errors occurred.", root.GetProperty("title").GetString());

        Assert.Contains("Formato de cédula o RIF inválido.", GetFieldErrors(root, "CedulaOrRif"));
        Assert.Contains("El nombre debe tener entre 2 y 50 caracteres.", GetFieldErrors(root, "Name"));
        Assert.Contains(
            "Formato de teléfono inválido. Use 11 dígitos, por ejemplo 0412-1234567.",
            GetFieldErrors(root, "Phone"));

        context.ChangeTracker.Clear();
        var persisted = await context.Customers.AsNoTracking().SingleAsync(c => c.Id == customer.Id);
        Assert.Equal("Cliente Original", persisted.Name);
    }

    private static IReadOnlyList<string> GetFieldErrors(JsonElement problemRoot, string field)
    {
        var errors = problemRoot.GetProperty("errors");
        foreach (var property in errors.EnumerateObject())
        {
            if (string.Equals(property.Name, field, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToList();
            }
        }

        return Array.Empty<string>();
    }

    private static HttpClient CreateClient(WebApplication app, string role)
    {
        var client = app.GetTestServer().CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        return client;
    }

    private static async Task<WebApplication> CreateApplicationAsync(SalesDbContext context)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(SalesController).Assembly)
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            });
        builder.Services.AddAuthentication("TestAuth")
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("TestAuth", _ => { });
        builder.Services.AddAuthorization();

        builder.Services.AddSingleton(context);
        builder.Services.AddSingleton<ISalesService>(new SalesService(
            context,
            new Mock<IInventoryService>().Object,
            new Mock<IDomainEventDispatcher>().Object,
            new Mock<ICashDrawerService>().Object,
            new Mock<ISystemSettingsService>().Object));

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(service => service.UserId).Returns("9");
        currentUser.SetupGet(service => service.UserRole).Returns(UserRole.Admin);
        builder.Services.AddSingleton(currentUser.Object);
        builder.Services.AddSingleton(new Mock<IIdempotencyService>().Object);
        builder.Services.AddSingleton(new Mock<IAuthorizationCoordinator>().Object);
        builder.Services.AddSingleton(new Mock<ICheckoutCalculationService>().Object);
        builder.Services.AddSingleton(new Mock<IManagementClaimService>().Object);
        builder.Services.AddSingleton(new Mock<IManualPricePolicy>().Object);

        var application = builder.Build();
        application.UseAuthentication();
        application.UseAuthorization();
        application.MapControllers();
        await application.StartAsync();
        return application;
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
                new Claim(ClaimTypes.NameIdentifier, "9"),
                new Claim(ClaimTypes.Role, role)
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            var ticket = new AuthenticationTicket(principal, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
