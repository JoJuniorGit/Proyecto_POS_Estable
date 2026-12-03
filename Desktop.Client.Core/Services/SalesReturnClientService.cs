using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

public class SalesReturnClientService : ISalesReturnClientService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;

    public SalesReturnClientService(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task<ReturnableSaleDto> GetReturnableSaleAsync(
        int saleId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/sales-returns/sales/{saleId}/returnable", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowParsedErrorAsync(response, "No se pudo consultar la elegibilidad de devolución de la factura.");
        }

        return await response.Content.ReadFromJsonAsync<ReturnableSaleDto>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("El servidor no devolvió los artículos retornables de la factura.");
    }

    public async Task<SalesReturnPreviewDto> PreviewReturnAsync(
        int saleId,
        PreviewSalesReturnRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var response = await _httpClient.PostAsJsonAsync(
            $"api/sales-returns/sales/{saleId}/preview",
            request,
            JsonOptions,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            await ThrowParsedErrorAsync(response, "No se pudo calcular la previsualización de la devolución.");
        }

        return await response.Content.ReadFromJsonAsync<SalesReturnPreviewDto>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("El servidor no devolvió el impacto financiero de la devolución.");
    }

    public async Task<SalesReturnResultDto> ExecuteReturnAsync(
        int saleId,
        CreateSalesReturnRequest request,
        string? authorizationToken = null,
        SalesReturnClaimClientContext? claimContext = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string key = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : request.IdempotencyKey.Trim();
        request.IdempotencyKey = key;

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales-returns/sales/{saleId}")
        {
            Content = JsonContent.Create(request, options: JsonOptions)
        };
        httpRequest.Headers.Add("Idempotency-Key", key);

        if (!string.IsNullOrWhiteSpace(authorizationToken))
        {
            httpRequest.Headers.Add("X-Authorization-Token", authorizationToken.Trim());
        }

        if (claimContext != null)
        {
            if (claimContext.ClaimToken.HasValue)
            {
                httpRequest.Headers.Add("X-Claim-Token", claimContext.ClaimToken.Value.ToString());
            }

            if (!string.IsNullOrWhiteSpace(claimContext.SessionId))
            {
                httpRequest.Headers.Add("X-Claim-Session", claimContext.SessionId.Trim());
            }

            if (claimContext.RequireActiveClaim)
            {
                httpRequest.Headers.Add("X-Require-Active-Claim", "true");
            }
        }

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.Forbidden
                && TryBuildAuthorizationException(body, saleId, (int)request.ResolutionType, request.ReassignCustomerId, out var authEx))
            {
                throw authEx;
            }

            if (response.StatusCode == HttpStatusCode.Conflict
                && TryBuildClaimConflictException(body, out var claimConflict))
            {
                throw claimConflict!;
            }

            string message = ApiErrorParser.FromBody(body, "No se pudo completar la devolución.");
            throw MapStatusException(response.StatusCode, message);
        }

        return await response.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("El servidor no devolvió el comprobante de devolución.");
    }

    public async Task<IReadOnlyList<SalesReturnSummaryDto>> GetReturnsForSaleAsync(
        int saleId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/sales-returns/sales/{saleId}", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowParsedErrorAsync(response, "No se pudo cargar el historial de devoluciones de la factura.");
        }

        return await response.Content.ReadFromJsonAsync<List<SalesReturnSummaryDto>>(JsonOptions, cancellationToken)
            ?? new List<SalesReturnSummaryDto>();
    }

    public async Task<SalesReturnResultDto?> GetReturnByIdAsync(
        int returnId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/sales-returns/{returnId}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            await ThrowParsedErrorAsync(response, "No se pudo cargar la devolución solicitada.");
        }

        return await response.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions, cancellationToken);
    }

    public async Task<SalesReturnTicketDto?> GetReturnTicketAsync(
        int returnId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/sales-returns/{returnId}/ticket", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            await ThrowParsedErrorAsync(response, "No se pudo obtener el ticket de devolución.");
        }

        return await response.Content.ReadFromJsonAsync<SalesReturnTicketDto>(JsonOptions, cancellationToken);
    }

    public async Task<byte[]?> DownloadReturnReceiptPdfAsync(
        int returnId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/sales-returns/{returnId}/receipt", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            await ThrowParsedErrorAsync(response, "No se pudo descargar el PDF del comprobante de devolución.");
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task<int> GetReturnWindowDaysAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync("api/settings/return-window-days", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return 0;
        }

        var dto = await response.Content.ReadFromJsonAsync<ReturnWindowSettingDto>(JsonOptions, cancellationToken);
        return Math.Max(0, dto?.Days ?? 0);
    }

    public async Task<int> SetReturnWindowDaysAsync(int days, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            "api/settings/return-window-days",
            new ReturnWindowSettingDto { Days = days },
            JsonOptions,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            await ThrowParsedErrorAsync(response, "No se pudo guardar el plazo máximo de devolución.");
        }

        var saved = await response.Content.ReadFromJsonAsync<ReturnWindowSettingDto>(JsonOptions, cancellationToken);
        return saved?.Days ?? days;
    }

    private static async Task ThrowParsedErrorAsync(HttpResponseMessage response, string fallback)
    {
        string body = await response.Content.ReadAsStringAsync();
        string message = ApiErrorParser.FromBody(body, fallback);
        throw MapStatusException(response.StatusCode, message);
    }

    private static Exception MapStatusException(HttpStatusCode statusCode, string message) => statusCode switch
    {
        HttpStatusCode.BadRequest => new ArgumentException(message),
        HttpStatusCode.NotFound => new KeyNotFoundException(message),
        _ => new InvalidOperationException(message)
    };

    private static bool TryBuildAuthorizationException(
        string body,
        int saleId,
        int fallbackResolutionType,
        int? fallbackCustomerId,
        out SalesReturnAuthorizationException exception)
    {
        exception = null!;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("authorizationRequired", out var reqEl) || !reqEl.GetBoolean())
            {
                return false;
            }

            string action = root.TryGetProperty("authorizationAction", out var actEl) ? (actEl.GetString() ?? string.Empty) : string.Empty;
            if (!string.Equals(action, "SalesReturn", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string detail = root.TryGetProperty("detail", out var dEl)
                ? (dEl.GetString() ?? string.Empty)
                : (root.TryGetProperty("message", out var mEl) ? (mEl.GetString() ?? string.Empty) : string.Empty);

            int ctxSaleId = saleId;
            int ctxResType = fallbackResolutionType;
            decimal ctxTotalBsS = 0m;
            int? ctxCustId = fallbackCustomerId;

            if (root.TryGetProperty("authorizationContext", out var ctxEl) && ctxEl.ValueKind == JsonValueKind.Object)
            {
                if (ctxEl.TryGetProperty("saleId", out var sEl) && sEl.TryGetInt32(out int parsedSale))
                {
                    ctxSaleId = parsedSale;
                }
                if (ctxEl.TryGetProperty("returnResolutionType", out var rEl) && rEl.TryGetInt32(out int parsedRes))
                {
                    ctxResType = parsedRes;
                }
                if (ctxEl.TryGetProperty("returnTotalBsS", out var tEl) && tEl.TryGetDecimal(out decimal parsedTot))
                {
                    ctxTotalBsS = parsedTot;
                }
                if (ctxEl.TryGetProperty("customerId", out var cEl) && cEl.ValueKind == JsonValueKind.Number && cEl.TryGetInt32(out int parsedCust))
                {
                    ctxCustId = parsedCust;
                }
            }

            exception = new SalesReturnAuthorizationException(detail, ctxSaleId, ctxResType, ctxTotalBsS, ctxCustId);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryBuildClaimConflictException(string body, out ClaimConflictException? exception)
    {
        if (ClaimConflictException.TryParseFromBody(body, out exception))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("reason", out var reasonEl)
                && string.Equals(reasonEl.GetString(), "ResourceLocked", StringComparison.OrdinalIgnoreCase))
            {
                string msg = ApiErrorParser.FromBody(body, "Esta operación está siendo atendida actualmente por otra caja.");
                exception = new ClaimConflictException(msg);
                return true;
            }
        }
        catch
        {
            // Ignora JSON inválido para dejar caer en MapStatusException.
        }

        return false;
    }
}
