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
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(ApiErrorParser.FromBody(body, $"Error HTTP {(int)response.StatusCode} al consultar respaldos."));
        }

        return await response.Content.ReadFromJsonAsync<BackupOverviewDto>(cancellationToken: cancellationToken)
            ?? new BackupOverviewDto();
    }

    public async Task<BackupSettingsDto> UpdateSettingsAsync(UpdateBackupSettingsDto dto, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PutAsJsonAsync("api/admin/backups/settings", dto, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(ApiErrorParser.FromBody(body, $"Error HTTP {(int)response.StatusCode} al guardar configuración de respaldos."));
        }

        return await response.Content.ReadFromJsonAsync<BackupSettingsDto>(cancellationToken: cancellationToken)
            ?? new BackupSettingsDto();
    }

    public async Task<BackupExecutionLogDto> RunManualBackupAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PostAsync("api/admin/backups/run", content: null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(ApiErrorParser.FromBody(body, $"Error HTTP {(int)response.StatusCode} al ejecutar respaldo."));
        }

        return await response.Content.ReadFromJsonAsync<BackupExecutionLogDto>(cancellationToken: cancellationToken)
            ?? new BackupExecutionLogDto();
    }

    public async Task<BackupExecutionLogDto> VerifyLatestBackupAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PostAsync("api/admin/backups/verify-latest", content: null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(ApiErrorParser.FromBody(body, $"Error HTTP {(int)response.StatusCode} al verificar restauración."));
        }

        return await response.Content.ReadFromJsonAsync<BackupExecutionLogDto>(cancellationToken: cancellationToken)
            ?? new BackupExecutionLogDto();
    }

    public async Task DownloadBackupAsync(int id, string destinationPath, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/admin/backups/{id}/download", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(ApiErrorParser.FromBody(body, $"Error HTTP {(int)response.StatusCode} al descargar respaldo."));
        }

        await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var targetStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await sourceStream.CopyToAsync(targetStream, cancellationToken);
    }
}
