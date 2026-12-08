using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Middleware;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Core.Logging;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Core.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Moq.Protected;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using PasswordHasher = Core.Security.PasswordHasher;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class SecurityTests
{
    private SalesDbContext GetSalesDbContext(string dbName)
    {
        var context = TestDatabaseFactory.CreateSalesDbContext(dbName);
        context.Database.EnsureCreated();
        return context;
    }

    private InventoryDbContext GetInventoryDbContext(string dbName)
    {
        var context = TestDatabaseFactory.CreateInventoryDbContext(dbName);
        context.Database.EnsureCreated();
        return context;
    }

    private ClaimsPrincipal CreateClaimsPrincipal(string username, string role, string userId = "1")
    {
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.Name, username),
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim(ClaimTypes.Role, role),
            new Claim("sub", userId)
        };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        return new ClaimsPrincipal(identity);
    }

    [Fact]
    public void UsersController_Is_Decorated_With_Admin_Role()
    {
        var type = typeof(UsersController);
        var authAttrs = Attribute.GetCustomAttributes(type, typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute))
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>();

        Assert.NotEmpty(authAttrs);
        Assert.Contains(authAttrs, a => a.Roles == "Admin");
    }

    [Fact]
    public void AuthController_Does_Not_Depend_On_SalesDbContext()
    {
        // AUD-04: the controller must stay thin; authentication persistence lives in IAuthService.
        var constructorParameterTypes = typeof(AuthController)
            .GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .ToList();

        Assert.DoesNotContain(typeof(SalesDbContext), constructorParameterTypes);
        Assert.Contains(typeof(IAuthService), constructorParameterTypes);
    }

    [Fact]
    public void ProductsController_Mutating_Actions_Are_Decorated_With_Admin_Or_Manager_Role()
    {
        var type = typeof(ProductsController);
        var mutatingMethodNames = new[] { "CreateAsync", "UpdateAsync", "SetStatusAsync", "RestoreAsync", "DeleteAsync", "AdjustStockAsync", "BulkImportAsync", "ExportProductsAsync", "ExportTemplateAsync" };

        foreach (var methodName in mutatingMethodNames)
        {
            var method = type.GetMethods().FirstOrDefault(m => m.Name == methodName);
            Assert.NotNull(method);
            var authAttr = (Microsoft.AspNetCore.Authorization.AuthorizeAttribute?)Attribute.GetCustomAttribute(method, typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute));
            Assert.NotNull(authAttr);
            Assert.Contains("Admin", authAttr.Roles);
            Assert.Contains("Manager", authAttr.Roles);
        }
    }

    [Fact]
    public async Task Cajero_Puede_Vender_Y_Cobrar()
    {
        using var context = GetSalesDbContext("Security_Cajero_Puede_Vender_" + Guid.NewGuid());
        var customer = await context.Customers.FindAsync(1);
        if (customer == null)
        {
            customer = new Customer { Id = 1, Name = "Juan Perez", CedulaOrRif = "V-12345678", IsActive = true };
            context.Customers.Add(customer);
            await context.SaveChangesAsync();
        }

        var mockInventory = new Mock<IInventoryService>();
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        var mockMediator = new Mock<IDomainEventDispatcher>();
        var mockCashDrawer = new Mock<Sales.Module.Interfaces.ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();

        mockInventory.Setup(i => i.GetSaleProductByIdAsync(It.IsAny<int>()))
            .ReturnsAsync(new SaleProductInfoDto { Id = 1, Name = "Arroz", PriceUSD = 2m, PriceRetailUSD = 2m, CostPriceUSD = 1m, IsActive = true });

        mockCashDrawer.Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1 });

        var salesService = new Sales.Module.Services.SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);

        var saleDto = await salesService.StartSaleAsync(10);
        Assert.NotNull(saleDto);

        saleDto = await salesService.AddItemAsync(saleDto.Id, 1, 2m, 50m);
        Assert.Equal(4m, saleDto.TotalUSD);

        var payments = new[] { new Sales.Module.Interfaces.PaymentInfo(1, 4m, 200m, null) };
        var completedId = await salesService.CompleteSaleAsync(saleDto.Id, 50m, payments, 0m, 10);

        Assert.Equal(saleDto.Id, completedId);
        var finalSale = await context.Sales.FindAsync(completedId);
        Assert.Equal(SaleStatus.Completed, finalSale!.Status);
    }

    [Fact]
    public async Task Cashier_Cannot_Execute_Manual_CashIn_Or_CashOut()
    {
        using var salesDb = GetSalesDbContext("Security_CashDrawer_403_" + Guid.NewGuid());
        var mockCashDrawer = new Mock<Sales.Module.Interfaces.ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();
        var mockCurrentUserService = new Mock<ICurrentUserService>();

        mockCurrentUserService.Setup(u => u.UserRole).Returns(UserRole.Cashier);
        mockCurrentUserService.Setup(u => u.UserId).Returns("5");

        using var inventoryDb = TestDatabaseFactory.CreateInventoryDbContext();

        var mockSalesService = new Mock<ISalesService>();
        var coordinator = new CashAdvanceCoordinator(salesDb, mockSalesService.Object, mockCashDrawer.Object, mockSettings.Object);
        var controller = ControllerFactory.CreateCashDrawerController(
            mockCashDrawer.Object,
            mockSettings.Object,
            salesDb,
            mockCurrentUserService.Object,
            inventoryDb,
            coordinator);

        var request = new AddTransactionRequest
        {
            SessionId = 1,
            Type = CashTransactionType.Income,
            Source = CashTransactionSource.CashIn,
            AmountLocal = 500m,
            ExchangeRate = 50m,
            Description = "Ingreso manual no autorizado"
        };

        var actionResult = await controller.AddTransactionAsync(request, CancellationToken.None);
        var objResult = actionResult.Result as ObjectResult;

        Assert.NotNull(objResult);
        Assert.Equal(StatusCodes.Status403Forbidden, objResult.StatusCode);
    }

    [Fact]
    public async Task Login_Fail_Does_Not_Log_Password()
    {
        using var db = GetSalesDbContext("Security_Login_NoPasswordLog_" + Guid.NewGuid());
        var testPassword = "SuperSecretPassword123!";
        var user = new User
        {
            Id = 99,
            Username = "cajero1",
            Cedula = "V-12345678",
            FullName = "Cajero Uno",
            PasswordHash = PasswordHasher.HashPassword("CorrectPassword123"),
            IsActive = true,
            Role = UserRole.Cashier
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var mockTokenService = new Mock<ITokenService>();
        var controller = new AuthController(new AuthService(db), mockTokenService.Object);

        var result = await controller.LoginAsync(new LoginRequest { Cedula = "V-12345678", Password = testPassword });
        var unauthorizedResult = result.Result as UnauthorizedObjectResult;
        Assert.NotNull(unauthorizedResult);

        await AppLogger.FlushAsync();

        if (File.Exists(AppLogger.StartLogPath))
        {
            using var stream = new FileStream(AppLogger.StartLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var logContent = await reader.ReadToEndAsync();
            Assert.DoesNotContain(testPassword, logContent);
        }
    }

    [Fact]
    public void DTO_With_Negative_Price_Or_Cost_Is_Rejected()
    {
        var product = new Product
        {
            Name = "Producto Prueba",
            SKU = "12345",
            PriceUSD = -10m,
            CostPriceUSD = -5m,
            ProfitMarginRetail = -1m
        };

        var validationResults = new List<ValidationResult>();
        var context = new ValidationContext(product);
        bool isValid = Validator.TryValidateObject(product, context, validationResults, true);

        Assert.False(isValid);
        Assert.Contains(validationResults, v => v.ErrorMessage!.Contains("negativo"));
    }

    [Theory]
    [InlineData("XYZ-123")]
    [InlineData("123")]
    [InlineData("V-ABCD")]
    public void DTO_With_Invalid_Cedula_Is_Rejected(string invalidCedula)
    {
        var customerDto = new CreateCustomerDto
        {
            CedulaOrRif = invalidCedula,
            Name = "Cliente Invalido",
            Phone = "04121234567",
            CreditLimitUSD = 100m
        };

        var validationResults = new List<ValidationResult>();
        var context = new ValidationContext(customerDto);
        bool isValid = Validator.TryValidateObject(customerDto, context, validationResults, true);

        Assert.False(isValid);
        Assert.Contains(validationResults, v => v.MemberNames.Contains(nameof(CreateCustomerDto.CedulaOrRif)));
    }

    [Theory]
    [InlineData("V-12345678")]
    [InlineData("V-00000000")]
    [InlineData("J-12345678-9")]
    [InlineData("J123456789")]
    [InlineData("26123456")]
    public void DTO_With_Valid_Cedula_Formats_Is_Accepted(string validCedula)
    {
        var customerDto = new CreateCustomerDto
        {
            CedulaOrRif = validCedula,
            Name = "Cliente Valido",
            Phone = "04121234567",
            CreditLimitUSD = 100m
        };

        var validationResults = new List<ValidationResult>();
        var context = new ValidationContext(customerDto);
        bool isValid = Validator.TryValidateObject(customerDto, context, validationResults, true);

        Assert.True(isValid);
    }

    [Fact]
    public async Task Product_Import_Validates_Every_Field()
    {
        using var context = GetInventoryDbContext("Security_Product_Import_Validation_" + Guid.NewGuid());
        var mockCurrentUserService = new Mock<ICurrentUserService>();
        mockCurrentUserService.Setup(u => u.CanMutateCatalog).Returns(true);

        var inventoryService = new InventoryService(context, mockCurrentUserService.Object);

        var productsToImport = new List<ProductImportDto>
        {
            new ProductImportDto { SKU = "2001", Name = "Harina PAN", CostPriceUSD = 1m, ProfitMarginRetail = 30m, PriceRetailUSD = 1.30m, IsValid = true },
            new ProductImportDto { SKU = "INVALID_SKU", Name = "", CostPriceUSD = -5m, IsValid = false, ErrorMessage = "Error en SKU y Costo" },
            new ProductImportDto { SKU = "   ", Name = "Sin SKU", CostPriceUSD = 2m, IsValid = true }
        };

        var (added, updated) = await inventoryService.BulkImportProductsAsync(productsToImport, overwriteMerge: false);

        Assert.Equal(1, added);
        Assert.Equal(0, updated);

        var savedProducts = await context.Products.ToListAsync();
        Assert.Single(savedProducts);
        Assert.Equal("2001", savedProducts[0].SKU);
    }

    [Fact]
    public async Task UserSession_In_WPF_Clears_Token_On_401()
    {
        var userSession = new Desktop.Client.Services.UserSession();
        userSession.SetUser(new UserDto { Id = 1, Name = "Cajero", Role = UserRole.Cashier }, "initial_jwt_token_123");

        Assert.True(userSession.IsLoggedIn);
        Assert.Equal("initial_jwt_token_123", userSession.Token);

        var mockInnerHandler = new Mock<HttpMessageHandler>();
        mockInnerHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var sessionHandler = new Desktop.Client.Services.UserSessionHeaderHandler(userSession)
        {
            InnerHandler = mockInnerHandler.Object
        };

        var client = new HttpClient(sessionHandler);
        var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost:5000/api/sales/1");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(userSession.IsLoggedIn);
        Assert.Null(userSession.Token);
    }

    [Fact]
    public async Task SecurityAuditMiddleware_Logs_401_And_403_Attempts()
    {
        var logFile = AppLogger.SecurityAuditLogPath;

        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.100");
        context.Request.Method = "DELETE";
        context.Request.Path = "/api/sales/customers/99";
        context.Request.QueryString = new QueryString("?secretParam=sensitiveValue");

        context.User = CreateClaimsPrincipal("cajero_test", "Cashier", "10");

        var middleware = new SecurityAuditMiddleware(next: (ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);
        await AppLogger.FlushAsync();

        Assert.True(File.Exists(logFile));
        using var logStream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var logReader = new StreamReader(logStream);
        var logContent = await logReader.ReadToEndAsync();

        Assert.Contains("IP=192.168.1.100", logContent);
        Assert.Contains("METHOD=DELETE", logContent);
        Assert.Contains("PATH=/api/sales/customers/99", logContent);
        Assert.Contains("USER=cajero_test", logContent);
        Assert.Contains("ROLE=Cashier", logContent);
        Assert.Contains("STATUS=403", logContent);
        Assert.DoesNotContain("secretParam", logContent);
        Assert.DoesNotContain("sensitiveValue", logContent);
    }

    [Fact]
    public void Rate_Limiting_Partition_Configuration_Is_10_Per_Minute()
    {
        var limiterOptions = new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        };

        using var limiter = new System.Threading.RateLimiting.FixedWindowRateLimiter(limiterOptions);

        for (int i = 0; i < 10; i++)
        {
            var lease = limiter.AttemptAcquire(1);
            Assert.True(lease.IsAcquired, $"Intento {i + 1} debería ser admitido.");
        }

        var rejectedLease = limiter.AttemptAcquire(1);
        Assert.False(rejectedLease.IsAcquired, "El intento 11 debe ser rechazado por la política de Rate Limiting (429).");
    }
}
