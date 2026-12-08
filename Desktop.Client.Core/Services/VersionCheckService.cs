using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public class VersionCheckResult
{
    public bool IsCompatible { get; set; } = true;
    public string MinimumClientVersion { get; set; } = "1.0.0";
    public string ServerVersion { get; set; } = "1.0.0";
    public string UpdateServerUrl { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
}

public interface IVersionCheckService
{
    Task<VersionCheckResult> CheckVersionAsync(System.Threading.CancellationToken cancellationToken = default);
}

public class VersionCheckService : IVersionCheckService
{
    private readonly HttpClient _httpClient;

    public VersionCheckService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    // 8.9-M12: CancellationToken obligatorio para que el arranque no cuelgue si el servidor no responde.
    public async Task<VersionCheckResult> CheckVersionAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        var result = new VersionCheckResult();
        try
        {
            var response = await _httpClient.GetAsync("api/system/version-check", cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.UpgradeRequired)
            {
                result.IsCompatible = false;
                result.ErrorMessage = "Su versión de cliente es obsoleta y el servidor requiere una actualización obligatoria.";
                await ApplyUpgradePayloadAsync(response, result);
                return result;
            }

            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadFromJsonAsync<JsonElement>();
                if (content.TryGetProperty("isClientCompatible", out var compatProp))
                {
                    result.IsCompatible = compatProp.GetBoolean();
                }
                if (content.TryGetProperty("minimumClientVersion", out var minVerProp))
                {
                    result.MinimumClientVersion = minVerProp.GetString() ?? "1.0.0";
                }
                if (content.TryGetProperty("serverVersion", out var srvVerProp))
                {
                    result.ServerVersion = srvVerProp.GetString() ?? "1.0.0";
                }
                if (content.TryGetProperty("updateServerUrl", out var updateUrlProp))
                {
                    result.UpdateServerUrl = updateUrlProp.GetString() ?? string.Empty;
                }
            }
        }
        catch (Exception ex)
        {
            // Network or server unreachable: allow startup or log
            Core.Logging.ClientStateLogger.LogWarning($"[VERSION_CHECK] No se pudo contactar el endpoint de versión: {ex.Message}", nameof(VersionCheckService));
        }

        return result;
    }

    // 15B/S9: el 426 trae el minimo y la URL de actualizacion; un cuerpo ausente o invalido no
    // debe tumbar el arranque, solo conserva los defaults del contrato.
    private static async Task ApplyUpgradePayloadAsync(HttpResponseMessage response, VersionCheckResult result)
    {
        try
        {
            var content = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (content.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (content.TryGetProperty("minimumClientVersion", out var minVerProp)
                && minVerProp.ValueKind == JsonValueKind.String
                && minVerProp.GetString() is { Length: > 0 } minVersion)
            {
                result.MinimumClientVersion = minVersion;
            }

            if (content.TryGetProperty("updateServerUrl", out var updateUrlProp)
                && updateUrlProp.ValueKind == JsonValueKind.String)
            {
                result.UpdateServerUrl = updateUrlProp.GetString() ?? string.Empty;
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or HttpRequestException)
        {
            // Body opcional: se mantiene el mensaje fijo del 426.
        }
    }
}
