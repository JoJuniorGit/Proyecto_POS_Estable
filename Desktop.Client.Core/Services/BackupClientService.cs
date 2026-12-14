using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

public sealed class BackupClientService : IBackupClientService
{
    private readonly HttpClient _httpClient;

    public BackupClientService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<BackupOverviewDto> GetOverviewAsync(int page = 1, int pageSize = 20, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/admin/backups?page={page}&pageSize={pageSize}", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, $"Error HTTP {(int)response.StatusCode} al consultar respaldos.", cancellationToken, static (_, message) => new InvalidOperationException(message));
        }

        return await response.Content.ReadFromJsonAsync<BackupOverviewDto>(cancellationToken: cancellationToken)
            ?? new BackupOverviewDto();
    }

    public async Task<BackupSettingsDto> UpdateSettingsAsync(UpdateBackupSettingsDto dto, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PutAsJsonAsync("api/admin/backups/settings", dto, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, $"Error HTTP {(int)response.StatusCode} al guardar configuración de respaldos.", cancellationToken, static (_, message) => new InvalidOperationException(message));
        }

        return await response.Content.ReadFromJsonAsync<BackupSettingsDto>(cancellationToken: cancellationToken)
            ?? new BackupSettingsDto();
    }

    public Task<BackupExecutionLogDto> RunManualBackupAsync(CancellationToken cancellationToken = default) =>
        PostBackupCommandAsync("api/admin/backups/run", "al ejecutar respaldo", cancellationToken);

    public Task<BackupExecutionLogDto> VerifyLatestBackupAsync(CancellationToken cancellationToken = default) =>
        PostBackupCommandAsync("api/admin/backups/verify-latest", "al verificar restauración", cancellationToken);

    private async Task<BackupExecutionLogDto> PostBackupCommandAsync(
        string endpoint,
        string actionDescription,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.PostAsync(endpoint, content: null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string fallback = $"Error HTTP {(int)response.StatusCode} {actionDescription}.";
            // S5 (#9) + follow-up: el resumen del backupLog y el fallback ante HTML preceden al
            // mapeo unificado vía bodyExceptionFactory (una sola lectura del cuerpo).
            await ApiErrorParser.ThrowMappedAsync(response, fallback, cancellationToken,
                static (_, message) => new InvalidOperationException(message),
                bodyExceptionFactory: (_, body, _) =>
                    TryParseBackupLogError(body, out var backupError)
                        ? new InvalidOperationException(backupError)
                        : body.TrimStart().StartsWith('<')
                            ? new InvalidOperationException(fallback)
                            : null);
        }

        return await response.Content.ReadFromJsonAsync<BackupExecutionLogDto>(cancellationToken: cancellationToken)
            ?? new BackupExecutionLogDto();
    }

    private static bool TryParseBackupLogError(string? body, out string errorSummary)
    {
        errorSummary = string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                TryGetPropertyIgnoreCase(doc.RootElement, "backupLog", out var backupLog) &&
                backupLog.ValueKind == System.Text.Json.JsonValueKind.Object &&
                TryGetPropertyIgnoreCase(backupLog, "errorSummary", out var summary) &&
                summary.ValueKind == System.Text.Json.JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(summary.GetString()))
            {
                errorSummary = summary.GetString()!;
                return true;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Sin JSON válido no hay backupLog.errorSummary: cae en el mapeo unificado.
        }

        return false;
    }

    private static bool TryGetPropertyIgnoreCase(
        System.Text.Json.JsonElement element,
        string propertyName,
        out System.Text.Json.JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public async Task DownloadBackupAsync(int id, string destinationPath, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/admin/backups/{id}/download", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, $"Error HTTP {(int)response.StatusCode} al descargar respaldo.", cancellationToken, static (_, message) => new InvalidOperationException(message));
        }

        await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var targetStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await sourceStream.CopyToAsync(targetStream, cancellationToken);
    }
}
