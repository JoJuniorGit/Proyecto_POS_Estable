using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S5 (#9): contrato único de <see cref="ApiErrorParser.ThrowMappedAsync"/> — mapeo por defecto
/// 400→ArgumentException, 404→KeyNotFoundException, resto→InvalidOperationException, con override
/// total vía factory cuando el servicio conserva un contrato histórico distinto.
/// </summary>
public class ApiErrorParserThrowMappedTests
{
    private const string Fallback = "Mensaje de respaldo.";

    [Fact]
    public async Task ThrowMappedAsync_BadRequest_ThrowsArgumentExceptionWithBodyDetail()
    {
        using var response = CreateResponse(HttpStatusCode.BadRequest, """{"detail":"Detalle de validación"}""");

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal("Detalle de validación", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_NotFound_ThrowsKeyNotFoundExceptionWithBodyMessage()
    {
        using var response = CreateResponse(HttpStatusCode.NotFound, """{"message":"No encontrado"}""");

        var ex = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal("No encontrado", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_UnprocessableEntityDefault_ThrowsInvalidOperationException()
    {
        using var response = CreateResponse(HttpStatusCode.UnprocessableEntity, """{"detail":"No procesable"}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal("No procesable", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_UnprocessableEntityWithFactory_ThrowsFactoryException()
    {
        using var response = CreateResponse(HttpStatusCode.UnprocessableEntity, """{"detail":"No procesable"}""");
        HttpStatusCode? factoryStatus = null;

        var ex = await Assert.ThrowsAsync<FactoryProbeException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback, exceptionFactory: (status, message) =>
            {
                factoryStatus = status;
                return new FactoryProbeException(message);
            }));

        Assert.Equal("No procesable", ex.Message);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, factoryStatus);
    }

    [Fact]
    public async Task ThrowMappedAsync_FactoryReplacesDefaultMappingForAnyStatus()
    {
        using var response = CreateResponse(HttpStatusCode.BadRequest, """{"detail":"Detalle"}""");

        var ex = await Assert.ThrowsAsync<FactoryProbeException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback, exceptionFactory: (_, message) => new FactoryProbeException(message)));

        Assert.Equal("Detalle", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_InternalServerError_ThrowsInvalidOperationExceptionWithBodyTitle()
    {
        using var response = CreateResponse(HttpStatusCode.InternalServerError, """{"title":"Error interno"}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal("Error interno", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_EmptyBody_UsesFallbackMessage()
    {
        using var response = CreateResponse(HttpStatusCode.InternalServerError, string.Empty);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal(Fallback, ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_WhitespaceBody_UsesFallbackMessage()
    {
        using var response = CreateResponse(HttpStatusCode.BadRequest, "   ");

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal(Fallback, ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_NonJsonBody_PreservesRawBodyAsMessage()
    {
        // Contrato FromBody vigente: cuerpo no-JSON se conserva tal cual como mensaje
        // (los seis lanzadores históricos se comportaban igual vía FromBody).
        using var response = CreateResponse(HttpStatusCode.InternalServerError, "texto plano de error");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal("texto plano de error", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_MessagePropertyHasPriorityOverDetailAndTitle()
    {
        using var response = CreateResponse(HttpStatusCode.InternalServerError, """{"message":"M","detail":"D","title":"T"}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal("M", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_DetailPropertyHasPriorityOverTitle()
    {
        using var response = CreateResponse(HttpStatusCode.InternalServerError, """{"detail":"D","title":"T"}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal("D", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_ValidationProblemDetails_ReturnsFieldErrorsInsteadOfGenericTitle()
    {
        using var response = CreateResponse(
            HttpStatusCode.BadRequest,
            """{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"Phone":["Formato de teléfono inválido. Use 11 dígitos, por ejemplo 0412-1234567."]}}""");

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal("Formato de teléfono inválido. Use 11 dígitos, por ejemplo 0412-1234567.", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_ValidationErrorsWithGenericMessage_ReturnsFieldErrors()
    {
        using var response = CreateResponse(
            HttpStatusCode.BadRequest,
            """{"message":"Validación fallida en los datos enviados.","errors":{"CedulaOrRif":["Formato de cédula o RIF inválido."],"Name":["El nombre debe tener entre 2 y 50 caracteres."]}}""");

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback));

        Assert.Equal("Formato de cédula o RIF inválido.; El nombre debe tener entre 2 y 50 caracteres.", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_ConflictWithClaimBodyAndClaimHandler_ThrowsClaimConflictException()
    {
        using var response = CreateResponse(HttpStatusCode.Conflict, """{"error":"ResourceLocked","detail":"bloqueado por otra caja"}""");

        var ex = await Assert.ThrowsAsync<ClaimConflictException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback, bodyExceptionFactory: ApiErrorParser.TryMapClaimConflict));

        Assert.Equal("bloqueado por otra caja", ex.Message);
    }

    [Fact]
    public async Task ThrowMappedAsync_ConflictWithoutClaimBody_FallsThroughToFactory()
    {
        using var response = CreateResponse(HttpStatusCode.Conflict, """{"detail":"conflicto generico"}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApiErrorParser.ThrowMappedAsync(response, Fallback, bodyExceptionFactory: ApiErrorParser.TryMapClaimConflict));

        Assert.Equal("conflicto generico", ex.Message);
    }

    private static HttpResponseMessage CreateResponse(HttpStatusCode statusCode, string body)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private sealed class FactoryProbeException : Exception
    {
        public FactoryProbeException(string message) : base(message)
        {
        }
    }
}
