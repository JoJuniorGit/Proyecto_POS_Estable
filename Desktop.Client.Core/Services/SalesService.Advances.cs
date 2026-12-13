using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public partial class SalesService
{
    public async Task<CreditPaymentResultClientDto> VoidCreditPaymentAsync(
        int paymentId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var key = Guid.NewGuid().ToString("N");
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/credit-payments/{paymentId}/void")
        {
            Content = JsonContent.Create(new { reason })
        };
        httpRequest.Headers.Add("Idempotency-Key", key);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudo anular el abono.", cancellationToken, bodyExceptionFactory: TryMapCreditError);
        }

        return await response.Content.ReadFromJsonAsync<CreditPaymentResultClientDto>(cancellationToken: cancellationToken)
            ?? throw new Exception("No se pudo leer el resultado de la anulación.");
    }
}
