using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

public class CustomerCreditClientService : ICustomerCreditClientService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;

    public CustomerCreditClientService(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task<CustomerCreditSummaryListDto> GetCustomerCreditsAsync(
        CustomerCreditFilterDto filter,
        CancellationToken cancellationToken = default)
    {
        filter ??= new CustomerCreditFilterDto();
        var query = BuildListQuery(filter);
        var result = await _httpClient.GetFromJsonAsync<CustomerCreditSummaryListDto>(query, JsonOptions, cancellationToken);
        return result ?? new CustomerCreditSummaryListDto();
    }

    public async Task<CustomerCreditDetailDto> GetCustomerCreditDetailAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/customer-credit/customers/{customerId}", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudo cargar la billetera de anticipos del cliente.", cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<CustomerCreditDetailDto>(JsonOptions, cancellationToken)
            ?? new CustomerCreditDetailDto { CustomerId = customerId };
    }

    public async Task<CustomerCreditBalancesDto> GetCustomerBalancesAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/customer-credit/customers/{customerId}/balances", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudo consultar el saldo a favor del cliente.", cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<CustomerCreditBalancesDto>(JsonOptions, cancellationToken)
            ?? new CustomerCreditBalancesDto { CustomerId = customerId };
    }

    public async Task<RegisterCustomerAdvanceResultDto> RegisterAdvanceAsync(
        RegisterCustomerAdvanceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? Guid.NewGuid().ToString("N") : request.IdempotencyKey.Trim();
        request.IdempotencyKey = key;

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/customer-credit/advances")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", key);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowMappedCreditErrorAsync(response, "No se pudo registrar el anticipo del cliente.", cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<RegisterCustomerAdvanceResultDto>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("El servidor no devolvió el comprobante del anticipo.");
    }

    public async Task<VoidCustomerAdvanceResultDto> VoidAdvanceAsync(
        int lotId,
        VoidCustomerAdvanceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? Guid.NewGuid().ToString("N") : request.IdempotencyKey.Trim();
        request.IdempotencyKey = key;

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/customer-credit/advances/{lotId}/void")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", key);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowMappedCreditErrorAsync(response, "No se pudo anular el anticipo.", cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<VoidCustomerAdvanceResultDto>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("El servidor no devolvió el resultado de la anulación.");
    }

    public async Task<RefundCustomerAdvanceResultDto> RefundAdvanceCashAsync(
        int customerId,
        RefundCustomerAdvanceRequest request,
        string? authorizationToken = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? Guid.NewGuid().ToString("N") : request.IdempotencyKey.Trim();
        request.IdempotencyKey = key;

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/customer-credit/customers/{customerId}/refund")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", key);
        if (!string.IsNullOrWhiteSpace(authorizationToken))
        {
            httpRequest.Headers.Add("X-Authorization-Token", authorizationToken);
        }

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (TryBuildRefundAuthorizationException(body, customerId, request, out var authEx))
            {
                throw authEx;
            }
            string message = ApiErrorParser.FromBody(body, "Acceso denegado: requiere autorización de Administrador.");
            throw new InvalidOperationException(message);
        }

        if (!response.IsSuccessStatusCode)
        {
            await ThrowMappedCreditErrorAsync(response, "No se pudo ejecutar el retiro de efectivo.", cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<RefundCustomerAdvanceResultDto>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("El servidor no devolvió el resultado del retiro.");
    }

    public async Task<byte[]?> DownloadAdvanceReceiptPdfAsync(int lotId, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/customer-credit/advances/{lotId}/receipt", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudo descargar el comprobante PDF del anticipo.", cancellationToken);
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task<CustomerAdvanceTicketDto?> GetAdvanceTicketAsync(int lotId, CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/customer-credit/advances/{lotId}/ticket", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudo obtener el ticket del anticipo.", cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<CustomerAdvanceTicketDto>(JsonOptions, cancellationToken);
    }

    public async Task<int> GetAdvanceExpirationDaysAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _httpClient.GetFromJsonAsync<AdvanceExpirationSettingDto>(
                "api/customer-credit/settings/advance-expiration-days",
                JsonOptions,
                cancellationToken);
            return Math.Max(0, result?.Days ?? 0);
        }
        catch
        {
            return 0;
        }
    }

    private static Task ThrowMappedCreditErrorAsync(
        HttpResponseMessage response,
        string fallback,
        CancellationToken cancellationToken)
    {
        if ((int)response.StatusCode >= 500)
        {
            return ThrowServerErrorAsync(response, fallback, cancellationToken);
        }

        return ApiErrorParser.ThrowMappedAsync(response, fallback, cancellationToken);
    }

    private static async Task ThrowServerErrorAsync(
        HttpResponseMessage response,
        string fallback,
        CancellationToken cancellationToken)
    {
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        string message = ApiErrorParser.FromBody(body, fallback);
        throw new HttpRequestException(message, null, response.StatusCode);
    }

    private static string BuildListQuery(CustomerCreditFilterDto filter)
    {
        var sb = new StringBuilder("api/customer-credit");
        char sep = '?';

        void Append(string key, string value)
        {
            sb.Append(sep).Append(key).Append('=').Append(Uri.EscapeDataString(value));
            sep = '&';
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            Append("search", filter.Search.Trim());
        }
        if (!string.IsNullOrWhiteSpace(filter.Status))
        {
            Append("status", filter.Status.Trim());
        }
        if (!string.IsNullOrWhiteSpace(filter.Currency))
        {
            Append("currency", filter.Currency.Trim());
        }
        Append("page", Math.Max(1, filter.Page).ToString(CultureInfo.InvariantCulture));
        Append("pageSize", Math.Clamp(filter.PageSize, 1, 100).ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static bool TryBuildRefundAuthorizationException(
        string body,
        int customerId,
        RefundCustomerAdvanceRequest request,
        out CustomerAdvanceRefundAuthorizationException exception)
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
            if (!string.Equals(action, "CustomerAdvanceRefund", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string detail = root.TryGetProperty("detail", out var dEl)
                ? (dEl.GetString() ?? string.Empty)
                : (root.TryGetProperty("message", out var mEl) ? (mEl.GetString() ?? string.Empty) : string.Empty);

            int ctxCustId = customerId;
            string ctxCurrency = request.Currency;
            decimal ctxAmount = request.Amount;

            if (root.TryGetProperty("authorizationContext", out var ctxEl) && ctxEl.ValueKind == JsonValueKind.Object)
            {
                if (ctxEl.TryGetProperty("customerId", out var cEl) && cEl.TryGetInt32(out int parsedCust))
                {
                    ctxCustId = parsedCust;
                }
                if (ctxEl.TryGetProperty("currency", out var curEl) && curEl.ValueKind == JsonValueKind.String)
                {
                    ctxCurrency = curEl.GetString() ?? ctxCurrency;
                }
                if (ctxEl.TryGetProperty("amount", out var amtEl) && amtEl.TryGetDecimal(out decimal parsedAmt))
                {
                    ctxAmount = parsedAmt;
                }
            }

            exception = new CustomerAdvanceRefundAuthorizationException(detail, ctxCustId, ctxCurrency, ctxAmount);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
