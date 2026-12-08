using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Core.DTOs;

namespace Desktop.Client.Sync;

/// <summary>El hub no respondió por red/timeout; el modo offline puede seguir operando.</summary>
public sealed class SyncHubUnavailableException : Exception
{
    public SyncHubUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>El hub respondió un error de protocolo/autorización (401/403/409/500...).</summary>
public sealed class SyncHubRejectedException : Exception
{
    public SyncHubRejectedException(string message, HttpStatusCode? statusCode, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode? StatusCode { get; }
}

/// <summary>El checksum del snapshot no coincide con lo reconstruido por el cliente.</summary>
public sealed class SyncSnapshotIntegrityException : Exception
{
    public SyncSnapshotIntegrityException(string message)
        : base(message)
    {
    }
}

public interface ISyncApiClient
{
    Task<SyncPushResponse> PushAsync(SyncPushRequest request, CancellationToken cancellationToken = default);

    Task<SyncPullResponse> PullAsync(Guid deviceId, long afterSequence, int limit, CancellationToken cancellationToken = default);

    Task<SyncSnapshotDto> GetSnapshotPageAsync(Guid deviceId, int page, int pageSize, CancellationToken cancellationToken = default);
}

/// <summary>
/// Cliente HTTP del protocolo de sync. Usa el mismo pipeline de sesión/certificado que el resto
/// del Desktop, pero sin el ResilienceHandler: el coordinador es dueño del backoff y del orden
/// (push → pull) para no duplicar reintentos ni romper la idempotencia del journal.
/// </summary>
public sealed class SyncApiClient : ISyncApiClient
{
    private readonly HttpClient _httpClient;

    public SyncApiClient(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    public async Task<SyncPushResponse> PushAsync(SyncPushRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var response = await ExecuteAsync(
            () => _httpClient.PostAsJsonAsync("api/sync/push", request, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        return await ReadAsync<SyncPushResponse>(response, cancellationToken).ConfigureAwait(false)
            ?? new SyncPushResponse();
    }

    public async Task<SyncPullResponse> PullAsync(
        Guid deviceId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var url = $"api/sync/pull?deviceId={deviceId:D}&afterSequence={afterSequence}&limit={limit}";
        using var response = await ExecuteAsync(
            () => _httpClient.GetAsync(url, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        return await ReadAsync<SyncPullResponse>(response, cancellationToken).ConfigureAwait(false)
            ?? new SyncPullResponse();
    }

    public async Task<SyncSnapshotDto> GetSnapshotPageAsync(
        Guid deviceId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var url = $"api/sync/snapshot?deviceId={deviceId:D}&page={page}&pageSize={pageSize}";
        using var response = await ExecuteAsync(
            () => _httpClient.GetAsync(url, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        return await ReadAsync<SyncSnapshotDto>(response, cancellationToken).ConfigureAwait(false)
            ?? throw new SyncHubRejectedException("El snapshot del hub llegó vacío.", null);
    }

    private static async Task<HttpResponseMessage> ExecuteAsync(
        Func<Task<HttpResponseMessage>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await action().ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout)
            {
                var statusCode = (int)response.StatusCode;
                response.Dispose();
                throw new SyncHubUnavailableException($"El hub no está disponible (HTTP {statusCode}).");
            }

            return response;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timeout del HttpClient (no cancelación del coordinador).
            throw new SyncHubUnavailableException("El hub no respondió dentro del tiempo esperado.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.BadGateway
            or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.RequestTimeout)
        {
            throw new SyncHubUnavailableException("No se pudo conectar con el hub.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SyncHubRejectedException("El hub rechazó la petición de sync.", ex.StatusCode, ex);
        }
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new SyncHubRejectedException(
                ExtractError(body) ?? $"El hub respondió HTTP {(int)response.StatusCode}.",
                response.StatusCode);
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new SyncHubRejectedException("La respuesta del hub no tiene el contrato de sync esperado.", response.StatusCode, ex);
        }
    }

    private static string? ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in new[] { "message", "detail", "title" })
                {
                    if (document.RootElement.TryGetProperty(property, out var value)
                        && value.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(value.GetString()))
                    {
                        return value.GetString();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // El cuerpo no es JSON (por ejemplo un HTML de proxy); se usa el mensaje genérico.
        }

        return body.Length <= 300 ? body : null;
    }
}
