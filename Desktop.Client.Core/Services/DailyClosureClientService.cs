using System;
using System.Collections.Generic;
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

    public async Task<List<ExpectedTotalDto>> GetExpectedTotalsAsync(DateTime dateUtc, DateTime? cutoffUtc = null)
    {
        string url = $"api/dailyclosure/expected-totals?dateUtc={dateUtc:O}";
        if (cutoffUtc.HasValue)
        {
            url += $"&cutoffUtc={cutoffUtc.Value:O}";
        }

        var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ExpectedTotalDto>>() ?? new();
    }

    public async Task<DailyClosureDto> CreateClosureAsync(CreateClosureRequest request)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/dailyclosure")
        {
            Content = JsonContent.Create(request)
        };
        // 8.149 (SRE-02): el backend exige Idempotency-Key; el retry del ResilienceHandler reenvia el
        // MISMO request, por lo que la clave se mantiene estable dentro del intento logico.
        httpRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var response = await _httpClient.SendAsync(httpRequest);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException(
                $"No se pudo guardar el cierre: {(int)response.StatusCode} {response.ReasonPhrase}. {errorBody}");
        }
        return await response.Content.ReadFromJsonAsync<DailyClosureDto>() ?? new();
    }

    public async Task<DateOnly> GetCurrentBusinessDayAsync(CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.GetAsync("api/shifts/current-business-day", cancellationToken);
        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<CurrentBusinessDayDto>(cancellationToken);
        if (dto is null || dto.BusinessDay == default)
        {
            throw new InvalidOperationException("El servidor no devolvió un día de caja válido.");
        }

        return dto.BusinessDay;
    }
}
