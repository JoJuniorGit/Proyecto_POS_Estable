using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Core.DTOs;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Messages;
using Desktop.Client.Sync;

namespace Desktop.Client.Services;

public class SalesService : ISalesService
{
    private readonly HttpClient _httpClient;
    private readonly OfflineSalesService? _offlineSales;
    private readonly object _saleLock = new object();
    private SaleDto? _currentSale;

    public SalesService(HttpClient httpClient, OfflineSalesService? offlineSales = null)
    {
        _httpClient = httpClient;
        _offlineSales = offlineSales;
    }

    public SaleDto? CurrentSale
    {
        get
        {
            lock (_saleLock) return _currentSale;
        }
    }

    private void SetCurrentSale(SaleDto? sale)
    {
        lock (_saleLock)
        {
            _currentSale = sale;
        }
        WeakReferenceMessenger.Default.Send(new CurrentSaleChangedMessage(sale));
    }

    public async Task<SaleDto> GetSaleAsync(int saleId)
    {
        if (OfflineSalesService.IsLocalSaleId(saleId))
        {
            return await RequireOfflineSales().GetSaleAsync(saleId);
        }

        var response = await _httpClient.GetAsync($"api/sales/{saleId}");
        response.EnsureSuccessStatusCode();
        var sale = await response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception($"Sale #{saleId} not found.");
        if (CurrentSale?.Id == saleId)
        {
            SetCurrentSale(sale);
        }
        return sale;
    }

    public async Task<byte[]?> GetReceiptAsync(int saleId)
    {
        var response = await _httpClient.GetAsync($"api/sales/{saleId}/receipt");
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync();
    }

    public async Task<SaleDto> StartSaleAsync(int? cashierId = null)
    {
        string url = cashierId.HasValue ? $"api/sales/start?cashierId={cashierId.Value}" : "api/sales/start";
        try
        {
            var _response = await _httpClient.PostAsync(url, null);
            _response.EnsureSuccessStatusCode();
            var sale = await _response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception("Failed to start sale.");
            SetCurrentSale(sale);
            return sale;
        }
        catch (Exception exception) when (_offlineSales is not null && OfflineFallback.ShouldFallback(exception))
        {
            // 04-B: sin hub y con snapshot local, el POS abre una venta local; el cajero no espera.
            var localSale = await _offlineSales!.StartSaleAsync(cashierId);
            Core.Logging.ClientStateLogger.LogWarning(
                "[OFFLINE] StartSale: el hub no responde; se inicia una venta local pendiente de sync.",
                nameof(SalesService));
            SetCurrentSale(localSale);
            return localSale;
        }
    }

    public async Task<SaleDto> AddItemAsync(int saleId, int productId, decimal quantity, decimal exchangeRate, decimal? customUnitPriceUSD = null, decimal? customUnitPriceBsS = null, string? authorizationToken = null)
    {
        if (OfflineSalesService.IsLocalSaleId(saleId))
        {
            if (customUnitPriceUSD.HasValue || customUnitPriceBsS.HasValue || !string.IsNullOrWhiteSpace(authorizationToken))
            {
                throw new System.InvalidOperationException(
                    "La modificación manual de precios es una operación sensible: requiere conexión con el hub.");
            }

            var localSale = await RequireOfflineSales().AddItemAsync(
                saleId, productId, quantity, exchangeRate, null, null);
            SetCurrentSale(localSale);
            return localSale;
        }

        var _request = new { ProductId = productId, Quantity = quantity, ExchangeRate = exchangeRate, CustomUnitPriceUSD = customUnitPriceUSD, CustomUnitPriceBsS = customUnitPriceBsS };
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/items")
        {
            Content = JsonContent.Create(_request)
        };
        // 8.149 (SRE-02): el backend exige Idempotency-Key; el retry del ResilienceHandler reenvia el
        // MISMO request, por lo que la clave se mantiene estable dentro del intento logico.
        httpRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        // 8.150 (T9): token efimero de autorizacion remota/local para el gate ManualPriceOverride.
        if (!string.IsNullOrWhiteSpace(authorizationToken))
        {
            httpRequest.Headers.Add("X-Authorization-Token", authorizationToken);
        }
        var _response = await _httpClient.SendAsync(httpRequest);
        if (!_response.IsSuccessStatusCode)
        {
            var errorBody = await _response.Content.ReadAsStringAsync();
            // 8.150 (T10, design D5/D7): el 403 del gate ManualPriceOverride llega como
            // ProblemDetails con extensiones; se traduce a una excepcion dedicada para que el POS
            // arranque el flujo de espera sin inspeccionar strings. El resto de los errores
            // conserva el contrato de mensaje historico (message/Message/fallback) y tolera
            // bodies no JSON sin romper el camino de error.
            if (_response.StatusCode == System.Net.HttpStatusCode.Forbidden &&
                ApiErrorParser.TryGetAuthorizationRequirement(errorBody, out var authorizationAction))
            {
                throw new AuthorizationRequiredException(
                    ApiErrorParser.FromBody(errorBody, "Failed to add item."),
                    authorizationAction);
            }

            System.Text.Json.Nodes.JsonObject? err = null;
            try
            {
                err = System.Text.Json.Nodes.JsonNode.Parse(errorBody) as System.Text.Json.Nodes.JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                // Body no JSON: se aplica el mismo fallback del contrato de error.
            }

            var msg = err?["message"]?.ToString() ?? err?["Message"]?.ToString() ?? "Failed to add item.";
            throw new System.InvalidOperationException(msg);
        }
        var sale = await _response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception("Failed to add item.");
        SetCurrentSale(sale);
        return sale;
    }

    public async Task<SaleDto> RemoveItemAsync(int saleId, int itemId, decimal exchangeRate)
    {
        if (OfflineSalesService.IsLocalSaleId(saleId))
        {
            var localSale = await RequireOfflineSales().RemoveItemAsync(saleId, itemId, exchangeRate);
            SetCurrentSale(localSale);
            return localSale;
        }

        var _response = await _httpClient.DeleteAsync($"api/sales/{saleId}/items/{itemId}?exchangeRate={exchangeRate.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        _response.EnsureSuccessStatusCode();
        var sale = await _response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception("Failed to remove item.");
        SetCurrentSale(sale);
        return sale;
    }

    public async Task<SaleDto> UpdateItemQuantityAsync(int saleId, int itemId, decimal quantity, decimal exchangeRate)
    {
        if (OfflineSalesService.IsLocalSaleId(saleId))
        {
            var localSale = await RequireOfflineSales().UpdateItemQuantityAsync(saleId, itemId, quantity, exchangeRate);
            SetCurrentSale(localSale);
            return localSale;
        }

        var _request = new { Quantity = quantity, ExchangeRate = exchangeRate };
        var _response = await _httpClient.PutAsJsonAsync($"api/sales/{saleId}/items/{itemId}", _request);
        if (!_response.IsSuccessStatusCode)
        {
            var err = await _response.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>();
            var msg = err?["message"]?.ToString() ?? err?["Message"]?.ToString() ?? "Failed to update item quantity.";
            throw new System.InvalidOperationException(msg);
        }
        var sale = await _response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception("Failed to update item quantity.");
        SetCurrentSale(sale);
        return sale;
    }

    public async Task<SaleDto> UpdateExchangeRateAsync(int saleId, decimal exchangeRate)
    {
        var _response = await _httpClient.PutAsync($"api/sales/{saleId}/exchange-rate?exchangeRate={exchangeRate.ToString(System.Globalization.CultureInfo.InvariantCulture)}", null);
        _response.EnsureSuccessStatusCode();
        var sale = await _response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception("Failed to update exchange rate.");
        SetCurrentSale(sale);
        return sale;
    }

    public async Task<SaleDto> UpdatePriceListAsync(int saleId, string priceListType)
    {
        if (OfflineSalesService.IsLocalSaleId(saleId))
        {
            var localSale = await RequireOfflineSales().UpdatePriceListAsync(saleId, priceListType);
            SetCurrentSale(localSale);
            return localSale;
        }

        var _request = new { PriceListType = priceListType };
        var _response = await _httpClient.PutAsJsonAsync($"api/sales/{saleId}/price-list", _request);
        if (!_response.IsSuccessStatusCode)
        {
            var err = await _response.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>();
            var msg = err?["message"]?.ToString() ?? err?["Message"]?.ToString() ?? "Error al actualizar lista de precios.";
            throw new System.InvalidOperationException(msg);
        }
        var sale = await _response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception("Failed to update price list.");
        SetCurrentSale(sale);
        return sale;
    }

    public async Task<int> CompleteSaleAsync(int saleId, decimal exchangeRate, IEnumerable<SalePaymentDto> payments, decimal roundingAdjustment = 0, int? cashierId = null, bool isPendingPickup = false, string? idempotencyKey = null, System.Threading.CancellationToken cancellationToken = default)
    {
        if (OfflineSalesService.IsLocalSaleId(saleId))
        {
            var localInvoice = await RequireOfflineSales().CompleteSaleAsync(
                saleId, exchangeRate, payments, cashierId, isPendingPickup, cancellationToken);
            // 04-B: la venta local no emite número; el POS informa "pendiente de sincronizar".
            WeakReferenceMessenger.Default.Send(new SaleCompletedNotificationMessage(localInvoice));
            return localInvoice;
        }

        var _request = new { ExchangeRate = exchangeRate, Payments = payments, RoundingAdjustment = roundingAdjustment, CashierId = cashierId, IsPendingPickup = isPendingPickup };
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/complete")
        {
            Content = JsonContent.Create(_request)
        };
        var effectiveKey = !string.IsNullOrWhiteSpace(idempotencyKey) ? idempotencyKey : Guid.NewGuid().ToString("N");
        httpRequest.Headers.Add("Idempotency-Key", effectiveKey);
        var _response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!_response.IsSuccessStatusCode)
        {
            var errorContent = await _response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(errorContent, $"Error del servidor ({(int)_response.StatusCode})"));
        }
        var contentStr = await _response.Content.ReadAsStringAsync();
        var invoiceNumber = int.Parse(contentStr);
        WeakReferenceMessenger.Default.Send(new SaleCompletedNotificationMessage(invoiceNumber));
        return invoiceNumber;
    }

    public async Task<CheckoutPreviewClientDto> GetCheckoutPreviewAsync(int saleId, decimal exchangeRate, IEnumerable<SalePaymentDto> payments)
    {
        if (OfflineSalesService.IsLocalSaleId(saleId))
        {
            return await RequireOfflineSales().GetCheckoutPreviewAsync(saleId, exchangeRate, payments);
        }

        // 8.156 (CLEAN-05): mismo body del web (exchangeRate + payments con amountLocal);
        // la respuesta es la fuente canónica del redondeo fiscal y del estado de pago total.
        var _request = new { ExchangeRate = exchangeRate, Payments = payments };
        var _response = await _httpClient.PostAsJsonAsync($"api/sales/{saleId}/checkout-preview", _request);
        _response.EnsureSuccessStatusCode();
        return await _response.Content.ReadFromJsonAsync<CheckoutPreviewClientDto>()
            ?? throw new System.Exception("Failed to load checkout preview.");
    }

    public async Task<(IEnumerable<SaleHistoryDto> Items, int TotalCount)> GetSalesHistoryAsync(int page, int pageSize, System.DateTime? startDate = null, System.DateTime? endDate = null, string? search = null, System.Threading.CancellationToken cancellationToken = default)
    {
        // 04-B: las ventas locales pendientes/cuarentena se suman a la primera página del historial
        // del hub. Si el hub no responde, el historial local completo sigue disponible.
        var localPending = _offlineSales is null
            ? new List<SaleHistoryDto>()
            : await _offlineSales.GetLocalHistoryAsync(startDate, endDate, search, includeConfirmed: false, limit: 100, cancellationToken);

        var _url = $"api/sales/history?page={page}&pageSize={pageSize}";
        if (startDate.HasValue) _url += $"&startDate={startDate.Value:yyyy-MM-dd}";
        if (endDate.HasValue) _url += $"&endDate={endDate.Value:yyyy-MM-dd}";
        if (!string.IsNullOrWhiteSpace(search)) _url += $"&search={System.Uri.EscapeDataString(search.Trim())}";

        try
        {
            var _response = await _httpClient.GetAsync(_url, cancellationToken);
            _response.EnsureSuccessStatusCode();

            var _result = await _response.Content.ReadFromJsonAsync<SalesHistoryResponse>(cancellationToken: cancellationToken);
            var items = (_result?.Items ?? new List<SaleHistoryDto>()).ToList();
            var total = _result?.TotalCount ?? 0;

            if (page <= 1 && localPending.Count > 0)
            {
                items.InsertRange(0, localPending);
                total += localPending.Count;
            }

            return (items, total);
        }
        catch (Exception exception) when (_offlineSales is not null && OfflineFallback.ShouldFallback(exception))
        {
            var localAll = await _offlineSales!.GetLocalHistoryAsync(
                startDate, endDate, search, includeConfirmed: true, limit: 200, cancellationToken);
            Core.Logging.ClientStateLogger.LogWarning(
                "[OFFLINE] GetSalesHistory: el hub no responde; se muestra solo el historial local.",
                nameof(SalesService));
            return (localAll, localAll.Count);
        }
    }

    public async Task<SaleHistoryDto> GetSaleHistoryDetailAsync(int saleId, System.Threading.CancellationToken cancellationToken = default)
    {
        if (saleId < 0 && _offlineSales is not null)
        {
            return await _offlineSales.GetLocalHistoryDetailAsync(saleId, cancellationToken)
                ?? throw new KeyNotFoundException($"Venta local #{saleId} no encontrada.");
        }

        var _response = await _httpClient.GetAsync($"api/sales/{saleId}/history-detail", cancellationToken);
        _response.EnsureSuccessStatusCode();

        return await _response.Content.ReadFromJsonAsync<SaleHistoryDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("Failed to load sale history detail.");
    }

    public async Task<SaleDto> HoldSaleAsync(int saleId, HoldSaleRequestDto request)
    {
        EnsureOnlineSaleOperation(saleId, "Guardar en espera requiere conexión con el hub.");
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/hold")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var response = await _httpClient.SendAsync(httpRequest);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, "Error del servidor"));
        }
        var sale = await response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception("Failed to hold sale.");
        SetCurrentSale(sale);
        return sale;
    }

    public async Task<SaleDto> AddPaymentToHoldSaleAsync(int saleId, AddPaymentRequestDto request)
    {
        EnsureOnlineSaleOperation(saleId, "Los abonos requieren conexión con el hub.");
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/payments")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var response = await _httpClient.SendAsync(httpRequest);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, "Error del servidor"));
        }
        var sale = await response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception("Failed to add payment.");
        SetCurrentSale(sale);
        return sale;
    }

    public async Task<SaleDto> ClaimSaleAsync(int saleId, string action, System.Threading.CancellationToken cancellationToken = default)
    {
        var _request = new { Action = action };
        var _response = await _httpClient.PostAsJsonAsync($"api/sales/{saleId}/claim", _request, cancellationToken);
        if (!_response.IsSuccessStatusCode)
        {
            var errorContent = await _response.Content.ReadAsStringAsync(cancellationToken);
            throw new System.Exception(ApiErrorParser.FromBody(errorContent, $"Error del servidor ({(int)_response.StatusCode})"));
        }
        return await _response.Content.ReadFromJsonAsync<SaleDto>(cancellationToken: cancellationToken) ?? throw new System.Exception("Failed to claim sale.");
    }

    public async Task<SaleDto> ReleaseSaleAsync(int saleId, bool force = false, System.Threading.CancellationToken cancellationToken = default)
    {
        var _response = await _httpClient.PostAsync($"api/sales/{saleId}/release?force={force.ToString().ToLowerInvariant()}", null, cancellationToken);
        if (!_response.IsSuccessStatusCode)
        {
            var errorContent = await _response.Content.ReadAsStringAsync(cancellationToken);
            throw new System.Exception(ApiErrorParser.FromBody(errorContent, $"Error del servidor ({(int)_response.StatusCode})"));
        }
        return await _response.Content.ReadFromJsonAsync<SaleDto>(cancellationToken: cancellationToken) ?? throw new System.Exception("Failed to release sale.");
    }

    public async Task CancelSaleAsync(int saleId, System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureOnlineSaleOperation(saleId, "Anular una venta requiere conexión con el hub.");
        using var response = await _httpClient.PostAsync($"api/sales/{saleId}/cancel", null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new System.Exception(ApiErrorParser.FromBody(errorContent, $"Error del servidor ({(int)response.StatusCode})"));
        }
    }
    public async Task<(IEnumerable<SaleDto> Items, int TotalCount)> GetPendingSalesPagedAsync(
        int limit = 200,
        int offset = 0,
        string? search = null)
    {
        var url = $"api/sales/pending?limit={limit}&offset={offset}";
        if (!string.IsNullOrWhiteSpace(search))
        {
            url += $"&search={Uri.EscapeDataString(search.Trim())}";
        }

        var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var items = await response.Content.ReadFromJsonAsync<IEnumerable<SaleDto>>() ?? new List<SaleDto>();
        return (items, ReadCountHeader(response, "X-Total-Count"));
    }

    private static int ReadCountHeader(HttpResponseMessage response, string headerName)
    {
        return response.Headers.TryGetValues(headerName, out var values)
            && int.TryParse(values.FirstOrDefault(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int value)
            ? value
            : 0;
    }

    public async Task<(IEnumerable<CustomerDto> Items, int TotalCount)> GetCustomersAsync(
        string? query = null,
        int page = 1,
        int pageSize = 20,
        bool recentOnly = false,
        bool? isActive = null)
    {
        var url = $"api/sales/customers?page={page}&pageSize={pageSize}&recentOnly={recentOnly}";
        if (!string.IsNullOrWhiteSpace(query))
        {
            url += $"&query={Uri.EscapeDataString(query)}";
        }
        if (isActive.HasValue)
        {
            url += $"&isActive={isActive.Value.ToString().ToLowerInvariant()}";
        }

        try
        {
            var pagedResult = await _httpClient.GetFromJsonAsync<CustomerPagedResultDto>(url);
            if (pagedResult != null && pagedResult.Items != null)
            {
                return (pagedResult.Items, pagedResult.TotalCount);
            }
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Paged customer query fallback triggered: {ex.Message}", nameof(SalesService));
            try
            {
                var list = await _httpClient.GetFromJsonAsync<List<CustomerDto>>(url);
                if (list != null) return (list, list.Count);
            }
            catch (Exception innerEx)
            {
                Core.Logging.ClientStateLogger.LogError($"Customer query fallback failed: {innerEx.Message}", nameof(SalesService));
            }
        }

        return (new List<CustomerDto>(), 0);
    }



    public async Task<CustomerDto> CreateCustomerAsync(CreateCustomerDto request)
    {
        var response = await _httpClient.PostAsJsonAsync("api/sales/customers", request);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, "Error del servidor"));
        }
        return await response.Content.ReadFromJsonAsync<CustomerDto>() ?? throw new System.Exception("Failed to create customer.");
    }

    public async Task<CustomerDto> UpdateCustomerAsync(int id, UpdateCustomerDto request)
    {
        var response = await _httpClient.PutAsJsonAsync($"api/sales/customers/{id}", request);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, "Error del servidor"));
        }
        return await response.Content.ReadFromJsonAsync<CustomerDto>() ?? throw new System.Exception("Failed to update customer.");
    }

    public async Task DeleteCustomerAsync(int id)
    {
        var response = await _httpClient.DeleteAsync($"api/sales/customers/{id}");
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, "Error del servidor"));
        }
    }

    public async Task<CustomerDto> GetDefaultCustomerAsync()
    {
        return await _httpClient.GetFromJsonAsync<CustomerDto>("api/sales/customers/default") 
               ?? throw new System.Exception("Failed to load default customer.");
    }

    public async Task<SaleDto> UpdateSaleCustomerAsync(int saleId, int customerId)
    {
        EnsureOnlineSaleOperation(saleId, "Asignar un cliente requiere conexión con el hub.");
        var response = await _httpClient.PutAsJsonAsync($"api/sales/{saleId}/customer", new { CustomerId = customerId });
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, "Error del servidor"));
        }
        var sale = await response.Content.ReadFromJsonAsync<SaleDto>() ?? throw new System.Exception("Failed to update sale customer.");
        SetCurrentSale(sale);
        return sale;
    }

    public async Task<(IEnumerable<PendingPickupClientDto> Items, int TotalCount, int NotPickedUpCount, int PartialCount)> GetPendingPickupsPagedAsync(
        int limit = 200,
        int offset = 0,
        string? search = null,
        string? status = null,
        string? sort = null)
    {
        var url = $"api/sales/pending-pickups?limit={limit}&offset={offset}";
        if (!string.IsNullOrWhiteSpace(search))
        {
            url += $"&search={Uri.EscapeDataString(search.Trim())}";
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            url += $"&status={Uri.EscapeDataString(status.Trim())}";
        }

        if (!string.IsNullOrWhiteSpace(sort))
        {
            url += $"&sort={Uri.EscapeDataString(sort.Trim())}";
        }

        var response = await _httpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var items = await response.Content.ReadFromJsonAsync<IEnumerable<PendingPickupClientDto>>() ?? new List<PendingPickupClientDto>();
        return (
            items,
            ReadCountHeader(response, "X-Total-Count"),
            ReadCountHeader(response, "X-Not-Picked-Count"),
            ReadCountHeader(response, "X-Partial-Count"));
    }

    public async Task ConfirmPickupAsync(int saleId)
    {
        var response = await _httpClient.PostAsync($"api/sales/{saleId}/confirm-pickup", null);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, "Error del servidor"));
        }
    }

    public async Task<DeliveryReceiptClientDto> DeliverPartialAsync(
        int saleId,
        IReadOnlyList<PartialDeliveryItemRequestDto> items,
        string? notes,
        string idempotencyKey,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/deliveries")
        {
            Content = JsonContent.Create(new { Items = items, Notes = notes })
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new System.Exception(ApiErrorParser.FromBody(
                errorContent,
                $"Error del servidor ({(int)response.StatusCode})"));
        }

        return await response.Content.ReadFromJsonAsync<DeliveryReceiptClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer el comprobante de despacho.");
    }

    public async Task<byte[]> GetDeliveryNoteAsync(
        int saleId,
        int deliveryId,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/sales/{saleId}/deliveries/{deliveryId}/receipt",
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new System.Exception(ApiErrorParser.FromBody(
                errorContent,
                $"Error del servidor ({(int)response.StatusCode})"));
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task UpdateSaleItemsAsync(int saleId, IEnumerable<UpdateSaleItemDto> items, decimal exchangeRate)
    {
        var body = new { ExchangeRate = exchangeRate, Items = items };
        var response = await _httpClient.PutAsJsonAsync($"api/sales/{saleId}/items", body);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, "Error del servidor"));
        }
    }

    // ── Paso 11/12 (F3): crédito CxC ──

    public async Task<CreditProfileClientDto> GetCreditProfileAsync(
        int customerId,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/sales/customers/{customerId}/credit-profile",
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo cargar el perfil crediticio del cliente.");
        }

        return await response.Content.ReadFromJsonAsync<CreditProfileClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer el perfil crediticio del cliente.");
    }

    public async Task<CreditProfileClientDto> UpdateCreditProfileAsync(
        int customerId,
        CreditProfileUpdateClientDto request,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PutAsJsonAsync(
            $"api/sales/customers/{customerId}/credit-profile",
            request,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo actualizar el perfil crediticio del cliente.");
        }

        return await response.Content.ReadFromJsonAsync<CreditProfileClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer el perfil crediticio actualizado.");
    }

    public async Task<CreditStatementClientDto> GetCreditStatementAsync(
        int customerId,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/sales/customers/{customerId}/credit-statement",
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo cargar el estado de cuenta del cliente.");
        }

        return await response.Content.ReadFromJsonAsync<CreditStatementClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer el estado de cuenta del cliente.");
    }

    public async Task<CreditReceivablesClientDto> GetCreditReceivablesAsync(
        CreditReceivablesFilterClientDto filter,
        System.Threading.CancellationToken cancellationToken = default)
    {
        filter ??= new CreditReceivablesFilterClientDto();
        var query = new System.Text.StringBuilder("api/sales/credit-receivables");
        var separator = '?';

        void Append(string name, string value)
        {
            query.Append(separator).Append(name).Append('=').Append(value);
            separator = '&';
        }

        if (filter.CustomerId.HasValue)
        {
            Append("customerId", filter.CustomerId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(filter.Status))
        {
            Append("status", Uri.EscapeDataString(filter.Status.Trim()));
        }

        if (filter.OverdueOnly)
        {
            Append("overdueOnly", "true");
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            Append("search", Uri.EscapeDataString(filter.Search.Trim()));
        }

        Append("page", filter.Page.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Append("pageSize", filter.PageSize.ToString(System.Globalization.CultureInfo.InvariantCulture));

        using var response = await _httpClient.GetAsync(query.ToString(), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo cargar la cartera de cuentas por cobrar.");
        }

        return await response.Content.ReadFromJsonAsync<CreditReceivablesClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer la cartera de cuentas por cobrar.");
    }

    public async Task<PaidReceivablesClientDto> GetPaidReceivablesAsync(
        PaidReceivablesFilterClientDto filter,
        System.Threading.CancellationToken cancellationToken = default)
    {
        filter ??= new PaidReceivablesFilterClientDto();
        string path = BuildPaidReceivablesQuery("api/receivables/paid", filter);
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo cargar el historial de deudas pagadas.");
        }

        return await response.Content.ReadFromJsonAsync<PaidReceivablesClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer el historial de deudas pagadas.");
    }

    public async Task<ReceivablePaymentTimelineClientDto> GetReceivablePaymentTimelineAsync(
        int obligationId,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/receivables/{obligationId}/payments", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo cargar la cronología de abonos.");
        }

        return await response.Content.ReadFromJsonAsync<ReceivablePaymentTimelineClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer la cronología de abonos.");
    }

    public async Task<PaidReceivablePaymentsClientDto> GetPaidReceivablePaymentsAsync(
        PaidReceivablesFilterClientDto filter,
        System.Threading.CancellationToken cancellationToken = default)
    {
        filter ??= new PaidReceivablesFilterClientDto();
        string path = BuildPaidReceivablesQuery("api/receivables/paid/payments", filter);
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo cargar la bitácora de abonos.");
        }

        return await response.Content.ReadFromJsonAsync<PaidReceivablePaymentsClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer la bitácora de abonos.");
    }

    public async Task<ExportFileClientDto> GetPaidReceivablesExportAsync(
        PaidReceivablesFilterClientDto filter,
        string mode,
        string format,
        System.Threading.CancellationToken cancellationToken = default)
    {
        filter ??= new PaidReceivablesFilterClientDto();
        string path = BuildPaidReceivablesQuery("api/receivables/paid/export", filter);
        path += (path.Contains('?') ? "&" : "?") + $"format={Uri.EscapeDataString(format)}&mode={Uri.EscapeDataString(mode)}";
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo exportar el historial de deudas pagadas.");
        }

        return await ReadExportFileAsync(response, $"DeudasPagadas.{format}", cancellationToken);
    }

    public async Task<ExportFileClientDto> GetReceivableStatementPdfAsync(
        int obligationId,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/receivables/{obligationId}/payments/pdf", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo generar la constancia de cancelación.");
        }

        return await ReadExportFileAsync(response, $"Constancia_CxC_{obligationId}.pdf", cancellationToken);
    }

    private static async Task<ExportFileClientDto> ReadExportFileAsync(
        HttpResponseMessage response,
        string fallbackFileName,
        System.Threading.CancellationToken cancellationToken)
    {
        byte[] content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        string fileName = response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
            ?? fallbackFileName;

        return new ExportFileClientDto
        {
            Content = content,
            ContentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
            FileName = fileName
        };
    }

    private static string BuildPaidReceivablesQuery(string path, PaidReceivablesFilterClientDto filter)
    {
        var query = new System.Text.StringBuilder(path);
        var separator = '?';

        void Append(string name, string value)
        {
            query.Append(separator).Append(name).Append('=').Append(value);
            separator = '&';
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            Append("search", Uri.EscapeDataString(filter.Search.Trim()));
        }

        if (filter.PaidFrom.HasValue)
        {
            Append("paidFrom", filter.PaidFrom.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (filter.PaidTo.HasValue)
        {
            Append("paidTo", filter.PaidTo.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (filter.PaymentMethodId.HasValue)
        {
            Append("paymentMethodId", filter.PaymentMethodId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (filter.Page.HasValue)
        {
            Append("page", filter.Page.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (filter.PageSize.HasValue)
        {
            Append("pageSize", filter.PageSize.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return query.ToString();
    }

    public async Task<int> CompleteCreditSaleAsync(
        int saleId,
        decimal exchangeRate,
        IEnumerable<SalePaymentDto> payments,
        int? cashierId = null,
        string? authorizationToken = null,
        string? idempotencyKey = null,
        System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureOnlineSaleOperation(saleId, "La venta a crédito requiere conexión con el hub.");
        var effectiveKey = !string.IsNullOrWhiteSpace(idempotencyKey) ? idempotencyKey : Guid.NewGuid().ToString("N");
        var request = new { ExchangeRate = exchangeRate, Payments = payments, CashierId = cashierId, IdempotencyKey = effectiveKey };
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/complete-credit")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", effectiveKey);
        if (!string.IsNullOrWhiteSpace(authorizationToken))
        {
            httpRequest.Headers.Add("X-Authorization-Token", authorizationToken);
        }

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, $"Error del servidor ({(int)response.StatusCode})");
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        int invoiceNumber = int.Parse(content, System.Globalization.CultureInfo.InvariantCulture);
        WeakReferenceMessenger.Default.Send(new SaleCompletedNotificationMessage(invoiceNumber));
        return invoiceNumber;
    }

    public async Task<CreditPaymentResultClientDto> RegisterCreditPaymentAsync(
        CreditPaymentRequestClientDto request,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/sales/credit-payments")
        {
            Content = JsonContent.Create(request)
        };
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            httpRequest.Headers.Add("Idempotency-Key", request.IdempotencyKey);
        }

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo registrar el abono.");
        }

        return await response.Content.ReadFromJsonAsync<CreditPaymentResultClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer el resultado del abono.");
    }

    public async Task<CreateCreditDebtResultClientDto> CreateCreditDebtAsync(
        CreateCreditDebtRequestClientDto request,
        System.Threading.CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string effectiveKey = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : request.IdempotencyKey!;
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/sales/credit-debts")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", effectiveKey);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo registrar la deuda.");
        }

        return await response.Content.ReadFromJsonAsync<CreateCreditDebtResultClientDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer el resultado de la deuda.");
    }

    public async Task<SaleDto> AddReceivableCollectionItemAsync(
        int saleId,
        int receivableId,
        decimal amountUSD,
        decimal exchangeRate,
        System.Threading.CancellationToken cancellationToken = default)
    {
        EnsureOnlineSaleOperation(saleId, "Agregar una deuda al carrito requiere conexión con el hub.");

        var request = new { ReceivableId = receivableId, AmountUSD = amountUSD, ExchangeRate = exchangeRate };
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/receivable-lines")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new System.InvalidOperationException(
                ApiErrorParser.FromBody(body, "No se pudo agregar la deuda al carrito."));
        }

        var sale = await response.Content.ReadFromJsonAsync<SaleDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer la venta actualizada.");
        SetCurrentSale(sale);
        return sale;
    }

    public async Task<CreditCancelClientResultDto> CancelCreditSaleAsync(
        int saleId,
        string? reason,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.PostAsJsonAsync(
            $"api/sales/{saleId}/credit-cancel",
            new { Reason = reason },
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo anular la venta a crédito.");
        }

        return await response.Content.ReadFromJsonAsync<CreditCancelClientResultDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer el resultado de la anulación.");
    }

    public async Task<CreditReturnClientResultDto> RegisterCreditReturnAsync(
        int saleId,
        CreditReturnRequestClientDto request,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"api/sales/{saleId}/credit-return")
        {
            Content = JsonContent.Create(request)
        };
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            httpRequest.Headers.Add("Idempotency-Key", request.IdempotencyKey);
        }

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo registrar la devolución.");
        }

        return await response.Content.ReadFromJsonAsync<CreditReturnClientResultDto>(cancellationToken: cancellationToken)
            ?? throw new System.Exception("No se pudo leer el resultado de la devolución.");
    }

    public async Task<byte[]?> GetCreditSaleReceiptAsync(
        int saleId,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/sales/{saleId}/credit-receipt", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo generar el comprobante de venta a crédito.");
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task<byte[]?> GetCreditPaymentReceiptAsync(
        int paymentId,
        System.Threading.CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"api/sales/credit-payments/{paymentId}/receipt", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            await ThrowCreditErrorAsync(response, "No se pudo generar el comprobante de abono.");
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private OfflineSalesService RequireOfflineSales()
        => _offlineSales ?? throw new System.InvalidOperationException("El modo offline no está disponible en este cliente.");

    private static void EnsureOnlineSaleOperation(int saleId, string message)
    {
        if (OfflineSalesService.IsLocalSaleId(saleId))
        {
            throw new System.InvalidOperationException(message);
        }
    }

    private static async Task ThrowCreditErrorAsync(
        System.Net.Http.HttpResponseMessage response,
        string fallback)
    {
        string body = await response.Content.ReadAsStringAsync();
        string message = ApiErrorParser.FromBody(body, fallback);

        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden
            && ApiErrorParser.TryGetAuthorizationRequirement(body, out var authorizationAction))
        {
            if (string.Equals(
                    authorizationAction,
                    nameof(Core.Entities.AuthorizationActionType.CreditOverLimit),
                    System.StringComparison.OrdinalIgnoreCase)
                && TryParseCreditOverLimitContext(body, out var context))
            {
                throw new CreditOverLimitAuthorizationException(message, context!);
            }

            throw new AuthorizationRequiredException(message, authorizationAction);
        }

        throw new System.InvalidOperationException(message);
    }

    /// <summary>
    /// Reconstruye el contexto exacto del 403 de sobregiro. Si el cuerpo no trae todos los campos
    /// del contrato, el llamador degrada al 403 genérico (sin contexto no se puede pedir el token).
    /// </summary>
    private static bool TryParseCreditOverLimitContext(
        string body,
        out CreditOverLimitAuthorizationRequestContext? context)
    {
        context = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !TryGetJsonProperty(root, "authorizationContext", out var payload)
                || payload.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetJsonProperty(payload, "saleId", out var saleElement)
                || !saleElement.TryGetInt32(out int saleId)
                || !TryGetJsonProperty(payload, "customerId", out var customerElement)
                || !customerElement.TryGetInt32(out int customerId)
                || !TryGetJsonProperty(payload, "financedUSD", out var financedElement)
                || !financedElement.TryGetDecimal(out decimal financedUsd)
                || !TryGetJsonProperty(payload, "availableCreditUSD", out var availableElement)
                || !availableElement.TryGetDecimal(out decimal availableCreditUsd))
            {
                return false;
            }

            string? customerName = TryGetJsonProperty(payload, "customerName", out var nameElement)
                && nameElement.ValueKind == System.Text.Json.JsonValueKind.String
                    ? nameElement.GetString()
                    : null;

            context = new CreditOverLimitAuthorizationRequestContext
            {
                SaleId = saleId,
                CustomerId = customerId,
                CustomerName = customerName,
                FinancedUSD = financedUsd,
                AvailableCreditUSD = availableCreditUsd,
                Terminal = System.Environment.MachineName
            };
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static bool TryGetJsonProperty(
        System.Text.Json.JsonElement element,
        string name,
        out System.Text.Json.JsonElement value)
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



public class SalesHistoryResponse
{
    public IEnumerable<SaleHistoryDto> Items { get; set; } = new List<SaleHistoryDto>();
    public int TotalCount { get; set; }
}

