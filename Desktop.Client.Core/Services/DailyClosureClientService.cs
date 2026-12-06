using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public class DailyClosureClientService : IDailyClosureClientService
{
    private readonly HttpClient _httpClient;

    public DailyClosureClientService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<List<ExpectedTotalDto>> GetExpectedTotalsAsync(DateTime dateUtc)
    {
        var response = await _httpClient.GetAsync($"api/dailyclosure/expected-totals?dateUtc={dateUtc:O}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ExpectedTotalDto>>() ?? new();
    }

    public async Task<DailyClosureDto> CreateClosureAsync(CreateClosureRequest request, string? idempotencyKey = null)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/dailyclosure")
        {
            Content = JsonContent.Create(request)
        };
        // The ViewModel freezes the key for the logical attempt; a retry replays the same closure.
        string effectiveKey = string.IsNullOrWhiteSpace(idempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : idempotencyKey.Trim();
        httpRequest.Headers.Add("Idempotency-Key", effectiveKey);
        using var response = await _httpClient.SendAsync(httpRequest);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            var conflictBody = await response.Content.ReadAsStringAsync();
            throw new DailyClosureConflictException(
                $"El cierre ya está registrado: {conflictBody}");
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException(
                $"No se pudo guardar el cierre: {(int)response.StatusCode} {response.ReasonPhrase}. {errorBody}");
        }
        return await response.Content.ReadFromJsonAsync<DailyClosureDto>() ?? new();
    }
}
