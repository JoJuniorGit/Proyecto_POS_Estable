using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class AuthClientContractTests
{
    [Fact]
    public async Task WpfLoginClient_When403WithRequiresPasswordChange_ReturnsFlagAndMessage()
    {
        const string body = "{\"type\":\"https://httpstatuses.com/403\",\"title\":\"Forbidden\",\"status\":403,\"detail\":\"Debe cambiar su contraseña antes de continuar.\",\"message\":\"Debe cambiar su contraseña antes de continuar.\",\"requiresPasswordChange\":true,\"traceId\":\"test\"}";

        var httpClient = new HttpClient(new StaticResponseHandler(HttpStatusCode.Forbidden, body))
        {
            BaseAddress = new Uri("https://localhost:5001/")
        };

        var service = new Desktop.Client.Services.UserService(httpClient);

        var result = await service.LoginAsync("V-50000001", "TempPass#1234");

        Assert.NotNull(result);
        Assert.True(result!.RequiresPasswordChange);
        Assert.Equal("Debe cambiar su contraseña antes de continuar.", result.Message);
    }

    [Fact]
    public async Task CreateUserAsync_When400ProblemDetails_ThrowsBackendMessageInsteadOfJsonException()
    {
        const string expectedMessage = "La contraseña no puede contener su nombre de usuario o cédula.";
        const string body = "{\"type\":\"https://httpstatuses.com/400\",\"title\":\"Bad Request\",\"status\":400,\"detail\":\"La contraseña no puede contener su nombre de usuario o cédula.\",\"instance\":\"/api/users\",\"message\":\"La contraseña no puede contener su nombre de usuario o cédula.\",\"traceId\":\"test-trace\"}";

        var service = CreateUserService(HttpStatusCode.BadRequest, body);

        var ex = await Assert.ThrowsAsync<Exception>(() => service.CreateUserAsync(new CreateUserDto
        {
            Cedula = "12",
            Name = "Junior",
            Password = "Junior123",
            Role = UserRole.Cashier
        }));

        Assert.IsNotType<JsonException>(ex);
        Assert.Equal(expectedMessage, ex.Message);
    }

    [Fact]
    public async Task UserMutations_WhenProblemDetailsError_SurfaceBackendMessage()
    {
        const string badRequestMessage = "Ya existe un usuario registrado con ese nombre de usuario.";
        const string badRequestBody = "{\"type\":\"https://httpstatuses.com/400\",\"title\":\"Bad Request\",\"status\":400,\"detail\":\"Ya existe un usuario registrado con ese nombre de usuario.\",\"message\":\"Ya existe un usuario registrado con ese nombre de usuario.\",\"traceId\":\"trace-1\"}";
        const string notFoundMessage = "Usuario no encontrado.";
        const string notFoundBody = "{\"type\":\"https://httpstatuses.com/404\",\"title\":\"Not Found\",\"status\":404,\"detail\":\"Usuario no encontrado.\",\"message\":\"Usuario no encontrado.\",\"traceId\":\"trace-2\"}";

        var updateEx = await Assert.ThrowsAsync<Exception>(() => CreateUserService(HttpStatusCode.BadRequest, badRequestBody)
            .UpdateUserAsync(5, new UpdateUserDto { Cedula = "12", Name = "Junior", Role = UserRole.Cashier, IsActive = true }));
        Assert.IsNotType<JsonException>(updateEx);
        Assert.Equal(badRequestMessage, updateEx.Message);

        var softDeleteEx = await Assert.ThrowsAsync<Exception>(() => CreateUserService(HttpStatusCode.NotFound, notFoundBody)
            .SoftDeleteUserAsync(5));
        Assert.IsNotType<JsonException>(softDeleteEx);
        Assert.Equal(notFoundMessage, softDeleteEx.Message);

        var reactivateEx = await Assert.ThrowsAsync<Exception>(() => CreateUserService(HttpStatusCode.NotFound, notFoundBody)
            .ReactivateUserAsync(5));
        Assert.IsNotType<JsonException>(reactivateEx);
        Assert.Equal(notFoundMessage, reactivateEx.Message);

        var hardDeleteEx = await Assert.ThrowsAsync<Exception>(() => CreateUserService(HttpStatusCode.BadRequest, badRequestBody)
            .PermanentDeleteUserAsync(5));
        Assert.IsNotType<JsonException>(hardDeleteEx);
        Assert.Equal(badRequestMessage, hardDeleteEx.Message);
    }

    [Fact]
    public async Task CreateUserAsync_WhenValidationProblemDetailsWithoutMessage_ReturnsTitle()
    {
        const string body = "{\"type\":\"https://tools.ietf.org/html/rfc9110#section-15.5.1\",\"title\":\"One or more validation errors occurred.\",\"status\":400,\"errors\":{\"Cedula\":[\"The Cedula field is required.\"]}}";

        var service = CreateUserService(HttpStatusCode.BadRequest, body);

        var ex = await Assert.ThrowsAsync<Exception>(() => service.CreateUserAsync(new CreateUserDto
        {
            Cedula = "",
            Name = "Junior"
        }));

        Assert.IsNotType<JsonException>(ex);
        Assert.Equal("One or more validation errors occurred.", ex.Message);
    }

    [Fact]
    public async Task CreateUserAsync_When401WithEmptyBody_ReturnsFallbackNotLoginCredentialsError()
    {
        var service = CreateUserService(HttpStatusCode.Unauthorized, string.Empty);

        var ex = await Assert.ThrowsAsync<Exception>(() => service.CreateUserAsync(new CreateUserDto
        {
            Cedula = "12",
            Name = "Junior"
        }));

        Assert.IsNotType<JsonException>(ex);
        Assert.Equal("Error al crear usuario.", ex.Message);
    }

    private static Desktop.Client.Services.UserService CreateUserService(HttpStatusCode statusCode, string body)
    {
        var httpClient = new HttpClient(new StaticResponseHandler(statusCode, body))
        {
            BaseAddress = new Uri("https://localhost:5001/")
        };
        return new Desktop.Client.Services.UserService(httpClient);
    }

    private sealed class StaticResponseHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _body;

        public StaticResponseHandler(HttpStatusCode statusCode, string body)
        {
            _statusCode = statusCode;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
        }
    }
}
