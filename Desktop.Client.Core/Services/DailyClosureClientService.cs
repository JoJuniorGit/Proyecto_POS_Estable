using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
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

    public async Task<DailyClosurePreviewClientDto?> GetPreviewAsync(DateTime dateUtc, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/dailyclosure/preview?dateUtc={dateUtc:O}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DailyClosurePreviewClientDto>(cancellationToken: cancellationToken);
    }

    public async Task<DailyClosureDto?> GetClosureByDateAsync(DateTime date, CancellationToken cancellationToken = default)
    {
        var dateParam = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var response = await _httpClient.GetAsync(
            $"api/dailyclosure/by-date?date={dateParam}",
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DailyClosureDto>(cancellationToken: cancellationToken);
    }

    public async Task<DailyClosureCashierBreakdownClientDto?> GetCashierBreakdownAsync(int closureId, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/dailyclosure/{closureId}/cashier-breakdown",
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DailyClosureCashierBreakdownClientDto>(cancellationToken: cancellationToken);
    }

    public async Task<DailyClosureCashierBreakdownClientDto?> GetCashierBreakdownByDateAsync(DateTime date, CancellationToken cancellationToken = default)
    {
        var dateParam = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var response = await _httpClient.GetAsync(
            $"api/dailyclosure/by-date/cashier-breakdown?date={dateParam}",
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DailyClosureCashierBreakdownClientDto>(cancellationToken: cancellationToken);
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
