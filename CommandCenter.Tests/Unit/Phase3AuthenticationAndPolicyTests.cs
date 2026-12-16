using System;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Middleware;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Core.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Services;
using PasswordHasher = Core.Security.PasswordHasher;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class Phase3AuthenticationAndPolicyTests
{
    private readonly PasswordPolicyService _policyService = new();

    #region 1. Unit Tests for PasswordPolicyService

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Ab12345")]     // 7 caracteres (mínimo 8)
    [InlineData("1234567")]     // 7 caracteres (mínimo 8)
    public void ValidatePassword_RejectsShortOrEmptyPasswords(string password)
    {
        var (isValid, errorMsg) = _policyService.ValidatePassword(password);
        Assert.False(isValid);
        Assert.NotNull(errorMsg);
    }

    [Fact]
    public void ValidatePassword_RejectsExcessivelyLongPasswords_Over128Chars()
    {
        var longPassword = new string('A', 100) + new string('a', 25) + "123!@#" + "extra_chars"; // > 128 chars
        var (isValid, errorMsg) = _policyService.ValidatePassword(longPassword);
        Assert.False(isValid);
        Assert.Contains("128", errorMsg);
    }

    [Fact]
    public void ValidatePassword_RejectsMissingCharacterClasses()
    {
        // Falta letra
        var (v1, e1) = _policyService.ValidatePassword("39281746");
        Assert.False(v1);
        Assert.Contains("letra", e1);

        // Falta número
        var (v2, e2) = _policyService.ValidatePassword("sololetras");
        Assert.False(v2);
        Assert.Contains("número", e2);

        // Cumple regla mínima: 8+ caracteres, con letra y número (aceptada sin mayúscula/especial)
        var (v3, e3) = _policyService.ValidatePassword("solo1234");
        Assert.True(v3);
        Assert.Null(e3);
    }

    [Fact]
    public void ValidatePassword_RejectsContainingUsernameOrCedula()
    {
        var (v1, e1) = _policyService.ValidatePassword("SuperAdmin2026!", username: "admin");
        Assert.False(v1);
        Assert.Contains("nombre de usuario o cédula", e1);

        var (v2, e2) = _policyService.ValidatePassword("MiClave28192831!", username: "V-28192831");
        Assert.False(v2);
        Assert.Contains("cédula", e2);
    }

    [Fact]
    public void ValidatePassword_RejectsCommonBlacklistPasswords()
    {
        var (v1, e1) = _policyService.ValidatePassword("posadmin");
        Assert.False(v1);
        Assert.Contains("común o predecible", e1);
    }

    [Fact]
    public void ValidatePassword_AcceptsCompliantPassword()
    {
        var (isValid, errorMsg) = _policyService.ValidatePassword("K#9mP$2vXw7!");
        Assert.True(isValid);
        Assert.Null(errorMsg);
    }

    [Fact]
    public void GenerateSecureTemporaryPassword_ExcludesAmbiguousChars_AndCompliesWithPolicy()
    {
        for (int i = 0; i < 20; i++)
        {
            var tempPass = _policyService.GenerateSecureTemporaryPassword(12);

            Assert.Equal(12, tempPass.Length);

            // Caracteres ambiguos prohibidos: 0, O, o, 1, l, I, 8, B
            var forbiddenAmbiguous = new[] { '0', 'O', 'o', '1', 'l', 'I', '8', 'B' };
            foreach (var ch in forbiddenAmbiguous)
            {
                Assert.DoesNotContain(ch, tempPass);
            }

            // Debe aprobar la política de contraseñas
            var (isValid, errorMsg) = _policyService.ValidatePassword(tempPass);
            Assert.True(isValid, $"Contraseña generada falló política: {errorMsg}");
        }
    }

    #endregion

    #region 2. Controller & Integration Tests

    [Fact]
    public async Task ChangePassword_RejectsWeakNewPassword_WithBadRequest()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        var user = new User
        {
            Id = 10,
            Username = "cajero1",
            Cedula = "V-20000001",
            PasswordHash = TestPasswordHashes.GetOrCreate("OldStrongPass123!"),
            IsActive = true
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var tokenServiceMock = new Mock<ITokenService>();
        var authController = new AuthController(new AuthService(context, _policyService), tokenServiceMock.Object);

        var request = new ChangePasswordRequest
        {
            Cedula = "V-20000001",
            CurrentPassword = "OldStrongPass123!",
            NewPassword = "weak" // No cumple política
        };

        var result = await authController.ChangePasswordAsync(request);
        var badReq = Assert.IsType<BadRequestObjectResult>(result);
        Assert.NotNull(badReq.Value);
    }

    [Fact]
    public async Task ChangePasswordAsync_WithSamePassword_ReturnsPolicyViolationAndKeepsMustChangePassword()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        const string password = "OldStrongPass123!";
        const string initialStamp = "initial-stamp-same-password";
        var initialHash = TestPasswordHashes.GetOrCreate(password);
        var user = new User
        {
            Id = 12,
            Username = "cajero3",
            Cedula = "V-20000003",
            PasswordHash = initialHash,
            IsActive = true,
            MustChangePassword = true,
            SecurityStamp = initialStamp
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var authService = new AuthService(context, _policyService);
        var result = await authService.ChangePasswordAsync("V-20000003", password, password);

        Assert.Equal(PasswordChangeOutcome.PolicyViolation, result.Outcome);
        Assert.Equal("La nueva contraseña debe ser diferente a la actual.", result.PolicyError);

        var unchangedUser = await context.Users.AsNoTracking().SingleAsync(u => u.Id == 12);
        Assert.True(unchangedUser.MustChangePassword);
        Assert.Equal(initialHash, unchangedUser.PasswordHash);
        Assert.Equal(initialStamp, unchangedUser.SecurityStamp);
    }

    [Fact]
    public async Task ChangePassword_WithSamePassword_ReturnsBadRequestProblemDetails()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        const string password = "OldStrongPass123!";
        var user = new User
        {
            Id = 13,
            Username = "cajero4",
            Cedula = "V-20000004",
            PasswordHash = TestPasswordHashes.GetOrCreate(password),
            IsActive = true,
            MustChangePassword = true,
            SecurityStamp = "initial-stamp-controller-same"
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var tokenServiceMock = new Mock<ITokenService>();
        var authController = new AuthController(new AuthService(context, _policyService), tokenServiceMock.Object);

        var result = await authController.ChangePasswordAsync(new ChangePasswordRequest
        {
            Cedula = "V-20000004",
            CurrentPassword = password,
            NewPassword = password
        });

        var badReq = Assert.IsType<BadRequestObjectResult>(result);
        var problem = Assert.IsType<ProblemDetails>(badReq.Value);
        Assert.Equal(StatusCodes.Status400BadRequest, problem.Status);
        Assert.Equal("La nueva contraseña debe ser diferente a la actual.", problem.Detail);

        var unchangedUser = await context.Users.AsNoTracking().SingleAsync(u => u.Id == 13);
        Assert.True(unchangedUser.MustChangePassword);
    }

    [Fact]
    public async Task ChangePassword_Succeeds_RegeneratesSecurityStamp_AndClearsMustChangePassword()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        var initialStamp = "initial-security-stamp";
        var user = new User
        {
            Id = 11,
            Username = "cajero2",
            Cedula = "V-20000002",
            PasswordHash = TestPasswordHashes.GetOrCreate("OldStrongPass123!"),
            IsActive = true,
            MustChangePassword = true,
            SecurityStamp = initialStamp
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var tokenServiceMock = new Mock<ITokenService>();
        var stampValidatorMock = new Mock<ISecurityStampValidator>();
        var authController = new AuthController(new AuthService(context, _policyService), tokenServiceMock.Object, stampValidatorMock.Object);

        var request = new ChangePasswordRequest
        {
            Cedula = "V-20000002",
            CurrentPassword = "OldStrongPass123!",
            NewPassword = "NewStrong#Password2026"
        };

        var result = await authController.ChangePasswordAsync(request);
        Assert.IsType<OkObjectResult>(result);

        var updatedUser = await context.Users.FindAsync(11);
        Assert.NotNull(updatedUser);
        Assert.False(updatedUser.MustChangePassword);
        Assert.NotEqual(initialStamp, updatedUser.SecurityStamp);
        Assert.True(PasswordHasher.VerifyPassword("NewStrong#Password2026", updatedUser.PasswordHash));
        // 8.157 (SEC-07): el contrato pasó de invalidar solo la caché a invalidar + desconectar sesiones.
        stampValidatorMock.Verify(s => s.InvalidateUserSessionsAsync(11), Times.Once);
    }

    [Fact]
    public async Task CreateUser_WithoutPassword_GeneratesSecureTemporaryPassword_AndSetsMustChange()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        var stampValidatorMock = new Mock<ISecurityStampValidator>();
        var usersController = ControllerFactory.CreateUsersController(context, _policyService, stampValidatorMock.Object);

        var createDto = new CreateUserDto
        {
            Cedula = "V-30000001",
            Name = "Nuevo Operador",
            Password = null, // Sin clave explícita -> debe generar temporal aleatoria
            Role = UserRole.Cashier
        };

        var actionResult = await usersController.CreateUserAsync(createDto);
        var createdResult = Assert.IsType<CreatedAtActionResult>(actionResult.Result);
        var createdUserDto = Assert.IsType<UserCreatedDto>(createdResult.Value);

        Assert.True(createdUserDto.MustChangePassword);
        Assert.NotNull(createdUserDto.TemporaryPassword);
        Assert.NotEqual("V-30000001", createdUserDto.TemporaryPassword); // NUNCA debe ser la cédula

        // Verificar que la clave temporal cumple la política
        var (isValid, _) = _policyService.ValidatePassword(createdUserDto.TemporaryPassword);
        Assert.True(isValid);

        // Verificar que el hash almacenado coincide con la contraseña temporal
        var dbUser = await context.Users.FindAsync(createdUserDto.Id);
        Assert.NotNull(dbUser);
        Assert.True(dbUser.MustChangePassword);
        Assert.True(PasswordHasher.VerifyPassword(createdUserDto.TemporaryPassword, dbUser.PasswordHash));
    }

    [Fact]
    public async Task ResetTemporaryPassword_GeneratesNewSecureKey_AndRegeneratesStamp()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        var initialStamp = "stamp-before-reset";
        var user = new User
        {
            Id = 25,
            Username = "cajero_reset",
            Cedula = "V-40000001",
            PasswordHash = TestPasswordHashes.GetOrCreate("OldPass#1234"),
            IsActive = true,
            MustChangePassword = false,
            SecurityStamp = initialStamp
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var stampValidatorMock = new Mock<ISecurityStampValidator>();
        var usersController = ControllerFactory.CreateUsersController(context, _policyService, stampValidatorMock.Object);

        var actionResult = await usersController.ResetTemporaryPasswordAsync(25);
        var okResult = Assert.IsType<OkObjectResult>(actionResult.Result);
        var response = Assert.IsType<ResetTemporaryPasswordResponseDto>(okResult.Value);

        Assert.Equal(25, response.UserId);
        Assert.NotNull(response.TemporaryPassword);

        var (isValid, _) = _policyService.ValidatePassword(response.TemporaryPassword);
        Assert.True(isValid);

        var updatedUser = await context.Users.FindAsync(25);
        Assert.NotNull(updatedUser);
        Assert.True(updatedUser.MustChangePassword);
        Assert.NotEqual(initialStamp, updatedUser.SecurityStamp);
        Assert.True(PasswordHasher.VerifyPassword(response.TemporaryPassword, updatedUser.PasswordHash));
        // 8.157 (SEC-07): mismo contrato nuevo que ChangePassword (reset regenera sello → desconecta).
        stampValidatorMock.Verify(s => s.InvalidateUserSessionsAsync(25), Times.Once);
    }

    [Fact]
    public async Task Login_WithMustChangePassword_Returns403ProblemDetailsWithRequiresPasswordChangeFlag()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        var user = new User
        {
            Id = 88,
            Username = "cajero_temp",
            Cedula = "V-50000001",
            Name = "Cajero Temporal",
            FullName = "Cajero Temporal",
            PasswordHash = TestPasswordHashes.GetOrCreate("TempPass#1234"),
            IsActive = true,
            Role = UserRole.Cashier,
            MustChangePassword = true
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();

        var controller = new AuthController(new AuthService(context, _policyService), Mock.Of<ITokenService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.LoginAsync(new LoginRequest { Cedula = "V-50000001", Password = "TempPass#1234" });

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, objectResult.StatusCode);
        var problemDetails = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.True(Assert.IsType<bool>(problemDetails.Extensions["requiresPasswordChange"]));
        Assert.False(string.IsNullOrWhiteSpace(problemDetails.Extensions["message"]?.ToString()));
    }

    [Fact]
    public async Task MustChangePasswordMiddleware_BlocksProtectedEndpoints_WhenClaimIsTrue()
    {
        var middleware = new MustChangePasswordMiddleware(innerContext => Task.CompletedTask);

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/sales/1/items";
        context.Response.Body = new MemoryStream();

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "1"),
            new Claim("must_change_password", "true")
        };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);

        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var reader = new StreamReader(context.Response.Body);
        var jsonText = await reader.ReadToEndAsync();
        var doc = JsonDocument.Parse(jsonText);

        Assert.True(doc.RootElement.GetProperty("requiresPasswordChange").GetBoolean());
    }

    [Fact]
    public async Task MustChangePasswordMiddleware_AllowsChangePasswordEndpoint_EvenWhenClaimIsTrue()
    {
        bool nextCalled = false;
        var middleware = new MustChangePasswordMiddleware(innerContext =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/auth/change-password";

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "1"),
            new Claim("must_change_password", "true")
        };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    #endregion
}
