using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public partial class SalesService
{
    public async Task ConfirmPickupAsync(int saleId, Guid? claimToken, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/confirm-pickup");
        AttachClaimToken(request, claimToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowOperationErrorAsync(response, "Error del servidor", cancellationToken);
        }
    }

    public async Task<DeliveryReceiptClientDto> DeliverPartialAsync(
        int saleId,
        IReadOnlyList<PartialDeliveryItemRequestDto> items,
        string? notes,
        string idempotencyKey,
        Guid? claimToken,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/deliveries")
        {
            Content = JsonContent.Create(new { Items = items, Notes = notes })
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        AttachClaimToken(request, claimToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowOperationErrorAsync(response, $"Error del servidor ({(int)response.StatusCode})", cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<DeliveryReceiptClientDto>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("No se pudo leer el comprobante de despacho.");
    }

    public async Task<CreditPaymentResultClientDto> RegisterCreditPaymentAsync(
        CreditPaymentRequestClientDto request,
        Guid? claimToken,
        CancellationToken cancellationToken = default)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/sales/credit-payments")
        {
            Content = JsonContent.Create(request)
        };
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            httpRequest.Headers.Add("Idempotency-Key", request.IdempotencyKey);
        }
        AttachClaimToken(httpRequest, claimToken);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo registrar el abono.");
        }

        return await response.Content.ReadFromJsonAsync<CreditPaymentResultClientDto>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("No se pudo leer el resultado del abono.");
    }

    public async Task<CreditCancelClientResultDto> CancelCreditSaleAsync(
        int saleId,
        string? reason,
        Guid? claimToken,
        CancellationToken cancellationToken = default)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/credit-cancel")
        {
            Content = JsonContent.Create(new { Reason = reason })
        };
        AttachClaimToken(httpRequest, claimToken);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo anular la venta a crédito.");
        }

        return await response.Content.ReadFromJsonAsync<CreditCancelClientResultDto>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("No se pudo leer el resultado de la anulación.");
    }

    public async Task<CreditReturnClientResultDto> RegisterCreditReturnAsync(
        int saleId,
        CreditReturnRequestClientDto request,
        Guid? claimToken,
        CancellationToken cancellationToken = default)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/credit-return")
        {
            Content = JsonContent.Create(request)
        };
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            httpRequest.Headers.Add("Idempotency-Key", request.IdempotencyKey);
        }
        AttachClaimToken(httpRequest, claimToken);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo registrar la devolución.");
        }

        return await response.Content.ReadFromJsonAsync<CreditReturnClientResultDto>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("No se pudo leer el resultado de la devolución.");
    }

    public Task<ResourceClaimClientDto?> ClaimPendingPickupAsync(
        int saleId,
        string? action = null,
        bool takeover = false,
        CancellationToken cancellationToken = default)
        => SendClaimPostAsync(
            $"api/sales/pending-pickups/{saleId}/claim?force={takeover.ToString().ToLowerInvariant()}",
            new Core.DTOs.ClaimResourceRequestDto { Action = action ?? "Management", Takeover = takeover },
            null,
            "No se pudo reclamar el retiro pendiente.",
            cancellationToken);

    public Task<ResourceClaimClientDto?> HeartbeatPendingPickupAsync(
        int saleId,
        Guid? claimToken,
        CancellationToken cancellationToken = default)
        => SendClaimPostAsync(
            $"api/sales/pending-pickups/{saleId}/heartbeat",
            new Core.DTOs.HeartbeatClaimRequestDto { ClaimToken = claimToken },
            claimToken,
            "No se pudo renovar el control del retiro pendiente.",
            cancellationToken);

    public Task ReleasePendingPickupAsync(
        int saleId,
        Guid? claimToken = null,
        bool force = false,
        CancellationToken cancellationToken = default)
        => SendReleasePostAsync(
            $"api/sales/pending-pickups/{saleId}/release?force={force.ToString().ToLowerInvariant()}",
            new Core.DTOs.ReleaseClaimRequestDto { ClaimToken = claimToken },
            claimToken,
            "No se pudo liberar el retiro pendiente.",
            cancellationToken);

    public Task<ResourceClaimClientDto?> ClaimCustomerCreditAsync(
        int customerId,
        string? action = null,
        bool takeover = false,
        CancellationToken cancellationToken = default)
        => SendClaimPostAsync(
            $"api/sales/customers/{customerId}/credit-claim?force={takeover.ToString().ToLowerInvariant()}",
            new Core.DTOs.ClaimResourceRequestDto { Action = action ?? "Management", Takeover = takeover },
            null,
            "No se pudo reclamar la cartera del cliente.",
            cancellationToken);

    public Task<ResourceClaimClientDto?> HeartbeatCustomerCreditAsync(
        int customerId,
        Guid? claimToken,
        CancellationToken cancellationToken = default)
        => SendClaimPostAsync(
            $"api/sales/customers/{customerId}/credit-heartbeat",
            new Core.DTOs.HeartbeatClaimRequestDto { ClaimToken = claimToken },
            claimToken,
            "No se pudo renovar el control sobre la cartera del cliente.",
            cancellationToken);

    public Task ReleaseCustomerCreditAsync(
        int customerId,
        Guid? claimToken = null,
        bool force = false,
        CancellationToken cancellationToken = default)
        => SendReleasePostAsync(
            $"api/sales/customers/{customerId}/credit-release?force={force.ToString().ToLowerInvariant()}",
            new Core.DTOs.ReleaseClaimRequestDto { ClaimToken = claimToken },
            claimToken,
            "No se pudo liberar el control sobre la cartera del cliente.",
            cancellationToken);

    private async Task<ResourceClaimClientDto?> SendClaimPostAsync<TBody>(
        string url,
        TBody body,
        Guid? claimToken,
        string fallbackError,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        AttachClaimToken(request, claimToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowOperationErrorAsync(response, fallbackError, cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<ResourceClaimClientDto>(cancellationToken: cancellationToken);
    }

    private async Task SendReleasePostAsync(
        string url,
        Core.DTOs.ReleaseClaimRequestDto body,
        Guid? claimToken,
        string fallbackError,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        AttachClaimToken(request, claimToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowOperationErrorAsync(response, fallbackError, cancellationToken);
        }
    }

    private static void AttachClaimToken(HttpRequestMessage request, Guid? claimToken)
    {
        if (claimToken.HasValue && claimToken.Value != Guid.Empty)
        {
            request.Headers.Remove("X-Claim-Token");
            request.Headers.Add("X-Claim-Token", claimToken.Value.ToString("D"));
        }
    }

    private static async Task ThrowOperationErrorAsync(
        HttpResponseMessage response,
        string fallback,
        CancellationToken cancellationToken = default)
    {
        var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict
            && ClaimConflictException.TryParseFromBody(errorContent, out var claimConflict)
            && claimConflict != null)
        {
            throw claimConflict;
        }

        throw new InvalidOperationException(ApiErrorParser.FromBody(errorContent, fallback));
    }
}
