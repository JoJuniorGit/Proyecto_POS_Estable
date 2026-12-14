using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Helpers;

namespace Desktop.Client.Services;

public partial class SalesService
{
    private readonly IdempotentAttemptKey _voidCreditPaymentAttempt = new();

    public async Task<CreditPaymentResultClientDto> VoidCreditPaymentAsync(
        int paymentId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var signature = IdempotentAttemptSignature.Build(new
        {
            PaymentId = paymentId,
            Reason = reason.Trim()
        });
        var key = _voidCreditPaymentAttempt.GetOrCreate(signature);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/credit-payments/{paymentId}/void")
        {
            Content = JsonContent.Create(new { reason })
        };
        httpRequest.Headers.Add("Idempotency-Key", key);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if ((int)response.StatusCode is >= 200 and < 300 or >= 400 and < 500)
        {
            _voidCreditPaymentAttempt.Reset();
        }

        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudo anular el abono.", cancellationToken, bodyExceptionFactory: TryMapCreditError);
        }

        return await response.Content.ReadFromJsonAsync<CreditPaymentResultClientDto>(cancellationToken: cancellationToken)
            ?? throw new Exception("No se pudo leer el resultado de la anulación.");
    }
}
