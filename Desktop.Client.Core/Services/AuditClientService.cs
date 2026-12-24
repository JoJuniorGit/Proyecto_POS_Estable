using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

public class AuditClientService : IAuditClientService
{
    private readonly HttpClient _httpClient;

    public AuditClientService(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    public async Task<SalesAuditResponseDto> GetSalesAuditAsync(
        int? closureId = null,
        CancellationToken cancellationToken = default)
    {
        var url = closureId.HasValue
            ? $"api/audit/sales?closureId={closureId.Value.ToString(CultureInfo.InvariantCulture)}"
            : "api/audit/sales";

        using var response = await _httpClient.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken);
            var fallback = $"Error HTTP {(int)response.StatusCode}";
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                fallback = "Acceso denegado: este rol no puede consultar la Auditoría.";
            }

            throw new Exception(ApiErrorParser.FromBody(error, fallback));
        }

        return await response.Content.ReadFromJsonAsync<SalesAuditResponseDto>(
                   cancellationToken: cancellationToken)
               ?? new SalesAuditResponseDto();
    }
}
