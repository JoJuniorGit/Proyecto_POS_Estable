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
using Xunit;

namespace CommandCenter.Tests.Unit;

public class AuthControllerCookieTests
{
    private static (AuthController Controller, Mock<ITokenService> TokenService) CreateController()
    {
        var user = new User
        {
            Id = 1,
            Cedula = "V-1",
            Username = "cashier",
            Name = "Ana",
            FullName = "Ana",
            Role = UserRole.Cashier,
            IsActive = true
        };

        var authService = new Mock<IAuthService>();
        authService
            .Setup(service => service.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AuthenticationResult(AuthenticationOutcome.Success, user));

        var tokenService = new Mock<ITokenService>();
        tokenService.SetupGet(service => service.ExpiryMinutes).Returns(720);
        tokenService
            .Setup(service => service.GenerateToken(It.IsAny<User>(), It.IsAny<string>()))
            .Returns("jwt-token");

        var controller = new AuthController(authService.Object, tokenService.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Scheme = "https";

        return (controller, tokenService);
    }

    [Fact]
    public async Task Login_Web_UsesSessionCookieWithoutExpiresOrMaxAge()
    {
        var (controller, _) = CreateController();

        var result = await controller.LoginAsync(new LoginRequest
        {
            Cedula = "V-1",
            Password = "secret",
            Platform = "Web"
        });

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var body = Assert.IsType<LoginResultDto>(ok.Value);
        Assert.Null(body.Token);

        var setCookie = controller.Response.Headers.SetCookie.ToString();
        Assert.Contains("pos_jwt=jwt-token", setCookie);
        Assert.Contains("httponly", setCookie, System.StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, System.StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires=", setCookie, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("max-age=", setCookie, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Login_Desktop_ReturnsBearerTokenAndDoesNotSetCookie()
    {
        var (controller, _) = CreateController();

        var result = await controller.LoginAsync(new LoginRequest
        {
            Cedula = "V-1",
            Password = "secret",
            Platform = "Desktop"
        });

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var body = Assert.IsType<LoginResultDto>(ok.Value);
        Assert.Equal("jwt-token", body.Token);
        Assert.True(string.IsNullOrEmpty(controller.Response.Headers.SetCookie.ToString()));
    }
}
