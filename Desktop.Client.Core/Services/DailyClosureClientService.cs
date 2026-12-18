using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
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

    public async Task<List<ShiftPaymentMethodClientDto>> GetCurrentShiftPaymentMethodsAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync("api/shifts/current/payment-methods", cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<ShiftPaymentMethodClientDto>>(cancellationToken: cancellationToken)
            ?? new List<ShiftPaymentMethodClientDto>();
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

    public async Task<ShiftOperationalLocksClientDto> GetCurrentOperationalLocksAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync("api/shifts/current/locks", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowOperationalLockErrorAsync(response, "No se pudo consultar el estado de bloqueo del turno.", cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<ShiftOperationalLocksClientDto>(cancellationToken: cancellationToken)
            ?? new ShiftOperationalLocksClientDto();
    }

    public async Task<ShiftOperationalLocksClientDto> SetOperationalLockAsync(
        string lockType,
        bool locked,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ShiftOperationalLockRequest
        {
            LockType = lockType,
            Locked = locked,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/shifts/current/operational-locks")
        {
            Content = JsonContent.Create(request)
        };

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowOperationalLockErrorAsync(response, "No se pudo actualizar el bloqueo operativo del turno.", cancellationToken);
        }

        return await response.Content.ReadFromJsonAsync<ShiftOperationalLocksClientDto>(cancellationToken: cancellationToken)
            ?? new ShiftOperationalLocksClientDto();
    }

    private static async Task ThrowOperationalLockErrorAsync(
        HttpResponseMessage response,
        string fallback,
        CancellationToken cancellationToken)
    {
        string body = response.Content is null
            ? string.Empty
            : await response.Content.ReadAsStringAsync(cancellationToken);
        string message = ApiErrorParser.FromBody(body, fallback);
        throw new InvalidOperationException(message);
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
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var conflictBody = await response.Content.ReadAsStringAsync();
            if (TryParseBlindRecount(conflictBody, out string? recountMessage))
            {
                throw new BlindRecountRequiredException(recountMessage);
            }

            throw new DailyClosureConflictException(
                $"El cierre ya está registrado: {conflictBody}");
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync();
            string? serverMessage = TryExtractServerMessage(errorBody);
            if (!string.IsNullOrWhiteSpace(serverMessage))
            {
                throw new InvalidOperationException(serverMessage);
            }

            throw new InvalidOperationException(
                $"No se pudo guardar el cierre: {(int)response.StatusCode} {response.ReasonPhrase}. {errorBody}");
        }
        return await response.Content.ReadFromJsonAsync<DailyClosureDto>() ?? new();
    }

    private static bool TryParseBlindRecount(string body, out string? message)
    {
        message = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var root = document.RootElement;
            string? code = ReadString(root, "code") ?? ReadExtensionString(root, "code");
            JsonElement extensions = ReadProperty(root, "extensions");
            bool requiresRecount = ReadBool(root, "requiresRecount")
                ?? ReadBool(extensions, "requiresRecount")
                ?? false;
            if (!string.Equals(code, "BLIND_RECOUNT_REQUIRED", StringComparison.OrdinalIgnoreCase)
                && !requiresRecount)
            {
                return false;
            }

            message = ReadString(root, "message")
                ?? ReadExtensionString(root, "message");
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? TryExtractServerMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var root = document.RootElement;
            foreach (string property in new[] { "message", "detail" })
            {
                string? value = ReadString(root, property);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }

            string? extensionMessage = ReadExtensionString(root, "message");
            if (!string.IsNullOrWhiteSpace(extensionMessage))
            {
                return extensionMessage;
            }

            string? title = ReadString(root, "title");
            return string.IsNullOrWhiteSpace(title) ? null : title;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        JsonElement value = ReadProperty(element, propertyName);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string? ReadExtensionString(JsonElement element, string propertyName)
    {
        JsonElement extensions = ReadProperty(element, "extensions");
        return extensions.ValueKind == JsonValueKind.Object ? ReadString(extensions, propertyName) : null;
    }

    private static bool? ReadBool(JsonElement element, string propertyName)
    {
        JsonElement value = ReadProperty(element, propertyName);
        if (value.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (value.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        return value.ValueKind == JsonValueKind.String
            && bool.TryParse(value.GetString(), out bool parsed)
            ? parsed
            : null;
    }

    private static JsonElement ReadProperty(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value;
                }
            }
        }

        return default;
    }
}
