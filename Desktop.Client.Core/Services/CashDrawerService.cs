using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Helpers;

namespace Desktop.Client.Services;

public class CashDrawerService : ICashDrawerService
{
    private readonly HttpClient _httpClient;
    private readonly IdempotentAttemptKey _openAttempt = new();
    private readonly IdempotentAttemptKey _closeAttempt = new();
    private readonly IdempotentAttemptKey _transactionAttempt = new();
    private readonly IdempotentAttemptKey _cashAdvanceAttempt = new();

    public CashDrawerService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<CashDrawerSessionDto?> GetActiveSessionAsync()
    {
        var response = await _httpClient.GetAsync("api/cashdrawer/active-session");
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CashDrawerSessionDto>();
    }

    public Task<CashDrawerSessionDto> OpenSessionAsync(decimal openingBalanceLocal, decimal currentExchangeRate, decimal openingBalanceUsd = 0m)
        => OpenSessionAsync(openingBalanceLocal, currentExchangeRate, openingBalanceUsd, methodBalances: null);

    public async Task<CashDrawerSessionDto> OpenSessionAsync(
        decimal openingBalanceLocal,
        decimal currentExchangeRate,
        decimal openingBalanceUsd,
        IReadOnlyList<OpenSessionMethodBalanceClientRequest>? methodBalances,
        CancellationToken cancellationToken = default)
    {
        var request = new System.Collections.Generic.Dictionary<string, object?>
        {
            ["OpeningBalanceLocal"] = openingBalanceLocal,
            ["OpeningBalanceUsd"] = openingBalanceUsd,
            ["CurrentExchangeRate"] = currentExchangeRate
        };
        if (methodBalances is { Count: > 0 })
        {
            request["MethodBalances"] = methodBalances;
        }

        var signature = JsonSerializer.Serialize(request);
        var idempotencyKey = _openAttempt.GetOrCreate(signature);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/cashdrawer/open")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await _httpClient.SendAsync(httpRequest);
        response.EnsureSuccessStatusCode();
        var session = (await response.Content.ReadFromJsonAsync<CashDrawerSessionDto>())!;
        _openAttempt.Reset();
        return session;
    }

    public Task<CashDrawerSessionDto> CloseSessionAsync(decimal actualClosingBalanceLocal, decimal currentExchangeRate)
        => CloseSessionAsync(actualClosingBalanceLocal, currentExchangeRate, actualClosingBalanceUsd: null, expectedSessionId: null);

    public Task<CashDrawerSessionDto> CloseSessionAsync(
        decimal actualClosingBalanceLocal,
        decimal currentExchangeRate,
        decimal? actualClosingBalanceUsd)
        => CloseSessionAsync(actualClosingBalanceLocal, currentExchangeRate, actualClosingBalanceUsd, expectedSessionId: null);

    public Task<CashDrawerSessionDto> CloseSessionAsync(
        decimal actualClosingBalanceLocal,
        decimal currentExchangeRate,
        decimal? actualClosingBalanceUsd,
        int? expectedSessionId)
        => CloseSessionCoreAsync(actualClosingBalanceLocal, currentExchangeRate, actualClosingBalanceUsd, expectedSessionId, null, null);

    public Task<CashDrawerSessionDto> CloseSessionAsync(
        decimal actualClosingBalanceLocal,
        decimal currentExchangeRate,
        decimal? actualClosingBalanceUsd,
        int? expectedSessionId,
        decimal? nextOpeningFundLocal,
        decimal? nextOpeningFundUsd)
        => CloseSessionCoreAsync(actualClosingBalanceLocal, currentExchangeRate, actualClosingBalanceUsd, expectedSessionId, nextOpeningFundLocal, nextOpeningFundUsd);

    private async Task<CashDrawerSessionDto> CloseSessionCoreAsync(
        decimal actualClosingBalanceLocal,
        decimal currentExchangeRate,
        decimal? actualClosingBalanceUsd,
        int? expectedSessionId,
        decimal? nextOpeningFundLocal,
        decimal? nextOpeningFundUsd)
    {
        // T4 (Paso 13 / 8.188, S2): el campo USD solo viaja cuando el operador informó el conteo;
        // sin él, el servidor conserva el comportamiento previo y deja ClosingBalanceUsd en null.
        var request = new System.Collections.Generic.Dictionary<string, object?>
        {
            ["actualClosingBalanceLocal"] = actualClosingBalanceLocal,
            ["currentExchangeRate"] = currentExchangeRate
        };
        if (actualClosingBalanceUsd.HasValue)
        {
            request["actualClosingBalanceUsd"] = actualClosingBalanceUsd.Value;
        }
        if (expectedSessionId.HasValue)
        {
            request["expectedSessionId"] = expectedSessionId.Value;
        }
        // Model A (S2): the next-shift fund only travels when informed (0 is a valid zero open).
        if (nextOpeningFundLocal.HasValue)
        {
            request["nextOpeningFundLocal"] = nextOpeningFundLocal.Value;
        }
        if (nextOpeningFundUsd.HasValue)
        {
            request["nextOpeningFundUsd"] = nextOpeningFundUsd.Value;
        }

        var signature = JsonSerializer.Serialize(request);
        var idempotencyKey = _closeAttempt.GetOrCreate(signature);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/cashdrawer/close")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await _httpClient.SendAsync(httpRequest);
        response.EnsureSuccessStatusCode();
        var session = (await response.Content.ReadFromJsonAsync<CashDrawerSessionDto>())!;
        _closeAttempt.Reset();
        return session;
    }

    public async Task<decimal> GetCurrentBalanceLocalAsync(int sessionId)
    {
        var response = await _httpClient.GetAsync($"api/cashdrawer/current-balance?sessionId={sessionId}");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<decimal>();
    }

    public async Task<IReadOnlyList<PhysicalMethodBalanceClientDto>> GetPhysicalMethodBalancesAsync(
        int sessionId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/cashdrawer/physical-method-balances?sessionId={sessionId}",
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<PhysicalMethodBalanceClientDto>>(
            cancellationToken: cancellationToken) ?? new List<PhysicalMethodBalanceClientDto>();
    }

    public async Task<System.Collections.Generic.List<CashTransactionDto>> GetHistoryAsync(int limit = 300)
    {
        var response = await _httpClient.GetAsync($"api/cashdrawer/history?limit={limit}");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<System.Collections.Generic.List<CashTransactionDto>>())!;
    }

    public Task<CashTransactionDto> AddTransactionAsync(int sessionId, decimal amountLocal, CashTransactionType type, CashTransactionSource source, string description, decimal exchangeRate)
        => AddTransactionAsync(sessionId, amountLocal, type, source, description, exchangeRate, paymentMethodId: null, referenceNumber: null);

    public async Task<CashTransactionDto> AddTransactionAsync(
        int sessionId,
        decimal amountLocal,
        CashTransactionType type,
        CashTransactionSource source,
        string description,
        decimal exchangeRate,
        int? paymentMethodId = null,
        string? referenceNumber = null)
    {
        string? normalizedReference = string.IsNullOrWhiteSpace(referenceNumber) ? null : referenceNumber.Trim();
        var request = new System.Collections.Generic.Dictionary<string, object?>
        {
            ["SessionId"] = sessionId,
            ["AmountLocal"] = amountLocal,
            ["Type"] = type,
            ["Source"] = source,
            ["Description"] = description,
            ["ExchangeRate"] = exchangeRate
        };
        if (paymentMethodId.HasValue)
        {
            request["PaymentMethodId"] = paymentMethodId.Value;
        }
        if (normalizedReference is not null)
        {
            request["ReferenceNumber"] = normalizedReference;
        }

        string signature = IdempotentAttemptSignature.Build(new
        {
            SessionId = sessionId,
            AmountLocal = amountLocal,
            Type = type,
            Source = source,
            Description = description,
            ExchangeRate = exchangeRate,
            PaymentMethodId = paymentMethodId,
            ReferenceNumber = normalizedReference
        });
        string idempotencyKey = _transactionAttempt.GetOrCreate(signature);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/cashdrawer/transaction")
        {
            Content = JsonContent.Create(request)
        };
        // A timeout after commit must replay the same movement, not duplicate the drawer entry.
        httpRequest.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await _httpClient.SendAsync(httpRequest);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCashDrawerApiErrorAsync(response, "No se pudo registrar el movimiento de caja.");
        }

        var transaction = (await response.Content.ReadFromJsonAsync<CashTransactionDto>())!;
        _transactionAttempt.Reset();
        return transaction;
    }

    public async Task<decimal?> GetAdvanceCommissionAsync(bool isTransfer, System.Threading.CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.GetAsync($"api/cashdrawer/advance-commission?isTransfer={(isTransfer ? "true" : "false")}", cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<AdvanceCommissionClientDto>(cancellationToken: cancellationToken);

        return dto != null && dto.Percentage > 0 ? dto.Percentage : null;
    }

    public Task<CashAdvanceResultClientDto?> ProcessCashAdvanceAsync(
        int sessionId,
        decimal requestedAmountLocal,
        int paymentMethodId,
        string paymentMethodName,
        bool isTransfer,
        decimal exchangeRate)
        => ProcessCashAdvanceAsync(
            sessionId,
            requestedAmountLocal,
            paymentMethodId,
            paymentMethodName,
            isTransfer,
            exchangeRate,
            dispensedCashPaymentMethodId: null,
            dispensedAmount: null,
            receivedPaymentMethodId: null,
            referenceNumber: null);

    public Task<CashAdvanceResultClientDto?> ProcessCashAdvanceAsync(
        int sessionId,
        decimal requestedAmountLocal,
        int paymentMethodId,
        string paymentMethodName,
        bool isTransfer,
        decimal exchangeRate,
        string? referenceNumber)
        => ProcessCashAdvanceAsync(
            sessionId,
            requestedAmountLocal,
            paymentMethodId,
            paymentMethodName,
            isTransfer,
            exchangeRate,
            dispensedCashPaymentMethodId: null,
            dispensedAmount: null,
            receivedPaymentMethodId: null,
            referenceNumber: referenceNumber);

    public Task<CashAdvanceResultClientDto?> ProcessCashAdvanceAsync(
        int sessionId,
        decimal requestedAmountLocal,
        int paymentMethodId,
        string paymentMethodName,
        bool isTransfer,
        decimal exchangeRate,
        int? dispensedCashPaymentMethodId,
        decimal? dispensedAmount,
        int? receivedPaymentMethodId)
        => ProcessCashAdvanceAsync(
            sessionId,
            requestedAmountLocal,
            paymentMethodId,
            paymentMethodName,
            isTransfer,
            exchangeRate,
            dispensedCashPaymentMethodId,
            dispensedAmount,
            receivedPaymentMethodId,
            referenceNumber: null);

    public async Task<CashAdvanceResultClientDto?> ProcessCashAdvanceAsync(
        int sessionId,
        decimal requestedAmountLocal,
        int paymentMethodId,
        string paymentMethodName,
        bool isTransfer,
        decimal exchangeRate,
        int? dispensedCashPaymentMethodId,
        decimal? dispensedAmount,
        int? receivedPaymentMethodId,
        string? referenceNumber)
    {
        string? normalizedReference = string.IsNullOrWhiteSpace(referenceNumber) ? null : referenceNumber.Trim();
        // 8.154 (SEC-03): la identidad del adelanto la resuelve el backend desde el token JWT;
        // el cliente solo envia los datos del movimiento.
        var request = new System.Collections.Generic.Dictionary<string, object?>
        {
            ["SessionId"] = sessionId,
            ["RequestedAmountLocal"] = requestedAmountLocal,
            ["PaymentMethodId"] = paymentMethodId,
            ["PaymentMethodName"] = paymentMethodName,
            ["IsTransfer"] = isTransfer,
            ["ExchangeRate"] = exchangeRate
        };
        if (dispensedCashPaymentMethodId.HasValue)
        {
            request["DispensedCashPaymentMethodId"] = dispensedCashPaymentMethodId.Value;
        }

        if (dispensedAmount.HasValue)
        {
            request["DispensedAmount"] = dispensedAmount.Value;
        }

        if (receivedPaymentMethodId.HasValue)
        {
            request["ReceivedPaymentMethodId"] = receivedPaymentMethodId.Value;
        }

        if (normalizedReference is not null)
        {
            request["ReferenceNumber"] = normalizedReference;
        }

        // ExchangeRate is excluded so a rate tick between retries never rotates the key and duplicates payout.
        var signature = IdempotentAttemptSignature.Build(new
        {
            SessionId = sessionId,
            RequestedAmountLocal = requestedAmountLocal,
            PaymentMethodId = paymentMethodId,
            PaymentMethodName = paymentMethodName,
            IsTransfer = isTransfer,
            DispensedCashPaymentMethodId = dispensedCashPaymentMethodId,
            DispensedAmount = dispensedAmount,
            ReceivedPaymentMethodId = receivedPaymentMethodId,
            ReferenceNumber = normalizedReference
        });
        var idempotencyKey = _cashAdvanceAttempt.GetOrCreate(signature);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/cashdrawer/cash-advance")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await _httpClient.SendAsync(httpRequest);
        if ((int)response.StatusCode is >= 200 and < 300 or >= 400 and < 500)
        {
            _cashAdvanceAttempt.Reset();
        }

        if (!response.IsSuccessStatusCode)
        {
            await ThrowCashDrawerApiErrorAsync(response, "No se pudo procesar el adelanto de efectivo.");
        }

        return await response.Content.ReadFromJsonAsync<CashAdvanceResultClientDto>();
    }

    private static async Task ThrowCashDrawerApiErrorAsync(HttpResponseMessage response, string fallback)
    {
        HttpContent? content = response.Content;
        string body = content is null ? string.Empty : await content.ReadAsStringAsync();
        string message = ApiErrorParser.FromBody(body, fallback);
        throw new HttpRequestException(message, null, response.StatusCode);
    }

    public async Task<PettyCashExpenseClientDto> RegisterPettyCashExpenseAsync(
        PettyCashExpenseClientRequest request,
        string? authorizationToken = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/cashdrawer/petty-cash")
        {
            Content = JsonContent.Create(request)
        };
        if (!string.IsNullOrWhiteSpace(authorizationToken))
        {
            httpRequest.Headers.TryAddWithoutValidation("X-Authorization-Token", authorizationToken);
        }

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudo registrar el gasto de caja chica.", cancellationToken, static (_, msg) => new InvalidOperationException(msg), bodyExceptionFactory: TryMapPettyCashError);
        }

        return (await response.Content.ReadFromJsonAsync<PettyCashExpenseClientDto>(cancellationToken: cancellationToken))!;
    }

    public async Task<PettyCashExpenseClientDto> CancelPettyCashExpenseAsync(
        int expenseId,
        string reason,
        string? authorizationToken = null,
        CancellationToken cancellationToken = default)
    {
        var request = new PettyCashCancelClientRequest { Reason = reason };

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"api/cashdrawer/petty-cash/{expenseId}/cancel")
        {
            Content = JsonContent.Create(request)
        };
        if (!string.IsNullOrWhiteSpace(authorizationToken))
        {
            httpRequest.Headers.TryAddWithoutValidation("X-Authorization-Token", authorizationToken);
        }

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudo anular el gasto de caja chica.", cancellationToken, static (_, msg) => new InvalidOperationException(msg), bodyExceptionFactory: TryMapPettyCashError);
        }

        return (await response.Content.ReadFromJsonAsync<PettyCashExpenseClientDto>(cancellationToken: cancellationToken))!;
    }

    public async Task<IReadOnlyList<PettyCashExpenseClientDto>> GetPettyCashExpensesAsync(
        int sessionId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/cashdrawer/petty-cash?sessionId={sessionId}",
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudieron consultar los gastos de caja chica.", cancellationToken, static (_, msg) => new InvalidOperationException(msg), bodyExceptionFactory: TryMapPettyCashError);
        }

        var rows = await response.Content.ReadFromJsonAsync<List<PettyCashExpenseClientDto>>(
            cancellationToken: cancellationToken);
        return rows ?? new List<PettyCashExpenseClientDto>();
    }

    public async Task<byte[]?> GetPettyCashVoucherAsync(
        int expenseId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/cashdrawer/petty-cash/{expenseId}/receipt",
            cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudo generar el vale de caja chica.", cancellationToken, static (_, msg) => new InvalidOperationException(msg), bodyExceptionFactory: TryMapPettyCashError);
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task<PettyCashPhysicalBalancesClientDto> GetPhysicalBalancesAsync(
        int sessionId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/cashdrawer/physical-balances?sessionId={sessionId}",
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ApiErrorParser.ThrowMappedAsync(response, "No se pudieron consultar los saldos físicos de caja.", cancellationToken, static (_, msg) => new InvalidOperationException(msg), bodyExceptionFactory: TryMapPettyCashError);
        }

        return await response.Content.ReadFromJsonAsync<PettyCashPhysicalBalancesClientDto>(
            cancellationToken: cancellationToken) ?? new PettyCashPhysicalBalancesClientDto();
    }

    // #9 follow-up: pre-chequeo tipado del gasto de caja chica como factory consciente del
    // cuerpo para ThrowMappedAsync (403 PettyCashExpense tipado o autorización genérica);
    // null = mapeo por defecto. Reemplaza los 5 bloques inline duplicados.
    private static Exception? TryMapPettyCashError(
        System.Net.Http.HttpResponseMessage response,
        string body,
        string message)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden
            && ApiErrorParser.TryGetAuthorizationRequirement(body, out var authorizationAction))
        {
            if (string.Equals(authorizationAction, "PettyCashExpense", System.StringComparison.OrdinalIgnoreCase)
                && TryParsePettyCashContext(body, out var context))
            {
                return new PettyCashAuthorizationException(message, context!);
            }

            return new AuthorizationRequiredException(message, authorizationAction);
        }

        return null;
    }

    private static bool TryParsePettyCashContext(
        string body,
        out PettyCashExpenseAuthorizationRequestContext? context)
    {
        context = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetJsonProperty(root, "authorizationContext", out var payload)
                || payload.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetJsonProperty(payload, "sessionId", out var sessionElement)
                || !sessionElement.TryGetInt32(out int sessionId)
                || !TryGetJsonProperty(payload, "currency", out var currencyElement)
                || !currencyElement.TryGetInt32(out int currencyValue)
                || !System.Enum.IsDefined(typeof(PettyCashCurrencyClient), currencyValue)
                || !TryGetJsonProperty(payload, "amountBss", out var amountBsSElement)
                || !amountBsSElement.TryGetDecimal(out decimal amountBsS)
                || !TryGetJsonProperty(payload, "amountUsd", out var amountUsdElement)
                || !amountUsdElement.TryGetDecimal(out decimal amountUsd)
                || !TryGetJsonProperty(payload, "category", out var categoryElement)
                || !categoryElement.TryGetInt32(out int categoryValue)
                || !System.Enum.IsDefined(typeof(PettyCashCategoryClient), categoryValue))
            {
                return false;
            }

            bool isCancellation = TryGetJsonProperty(payload, "isCancellation", out var cancelElement)
                && cancelElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                && cancelElement.GetBoolean();
            int? expenseId = TryGetJsonProperty(payload, "expenseId", out var expenseElement)
                && expenseElement.ValueKind == JsonValueKind.Number
                && expenseElement.TryGetInt32(out int parsedExpenseId)
                && parsedExpenseId > 0
                    ? parsedExpenseId
                    : null;
            string? beneficiary = TryGetJsonProperty(payload, "beneficiary", out var beneficiaryElement)
                && beneficiaryElement.ValueKind == JsonValueKind.String
                    ? beneficiaryElement.GetString()
                    : null;
            string? concept = TryGetJsonProperty(payload, "concept", out var conceptElement)
                && conceptElement.ValueKind == JsonValueKind.String
                    ? conceptElement.GetString()
                    : null;

            // Lote 10 (S7): el contrato exige gasto exacto en anulaciones y ambos textos; sin ellos
            // el hash no puede reproducirse y la solicitud se rechazaria en el servidor.
            if (string.IsNullOrWhiteSpace(beneficiary) || string.IsNullOrWhiteSpace(concept))
            {
                return false;
            }

            if (isCancellation && !expenseId.HasValue)
            {
                return false;
            }

            context = new PettyCashExpenseAuthorizationRequestContext
            {
                SessionId = sessionId,
                Currency = (PettyCashCurrencyClient)currencyValue,
                AmountBsS = amountBsS,
                AmountUsd = amountUsd,
                Category = (PettyCashCategoryClient)categoryValue,
                Terminal = System.Environment.MachineName,
                IsCancellation = isCancellation,
                ExpenseId = expenseId,
                Beneficiary = beneficiary,
                Concept = concept
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetJsonProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, System.StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
