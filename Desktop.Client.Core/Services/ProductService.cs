using Core.DTOs;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public class ProductService : IProductService
{
    private readonly HttpClient _httpClient;

    public ProductService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<ProductDto?> GetByIdAsync(int id)
    {
        var response = await _httpClient.GetAsync($"api/products/{id}");
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }
        var rawJson = await response.Content.ReadAsStringAsync();
        return System.Text.Json.JsonSerializer.Deserialize<ProductDto>(rawJson, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }

    public async Task<ProductDto> CreateAsync(CreateProductDto dto)
    {
        var response = await _httpClient.PostAsJsonAsync("api/products", dto);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }
        var rawJson = await response.Content.ReadAsStringAsync();
        var created = System.Text.Json.JsonSerializer.Deserialize<ProductDto>(rawJson, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        return created ?? throw new System.Exception("No se pudo deserializar el producto devuelto.");
    }

    public async Task UpdateAsync(UpdateProductDto dto)
    {
        var response = await _httpClient.PutAsJsonAsync($"api/products/{dto.Id}", dto);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }
    }

    public async Task SetStatusAsync(int id, bool isActive, bool isDeleted)
    {
        var response = await _httpClient.PutAsJsonAsync($"api/products/{id}/status", new { IsActive = isActive, IsDeleted = isDeleted });
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }
    }

    public async Task<string> DeleteAsync(int id, bool hardDelete = false)
    {
        var response = await _httpClient.DeleteAsync($"api/products/{id}?hardDelete={hardDelete.ToString().ToLower()}");
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }
        var resObj = await response.Content.ReadFromJsonAsync<DeleteResultResponse>();
        return resObj?.Result ?? "ok";
    }

    public Task<List<Desktop.Client.Sync.LocalPriceVersionInfo>> GetPriceHistoryAsync(int productId, string? sku = null)
        // El hub no expone el historial de versiones; la UI lo lee del store local (04-C).
        => Task.FromResult(new List<Desktop.Client.Sync.LocalPriceVersionInfo>());

    public async Task RestoreAsync(int id)
    {
        var response = await _httpClient.PostAsync($"api/products/{id}/restore", null);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }
    }

    private class DeleteResultResponse { public string? Result { get; set; } }

    public async Task AdjustStockAsync(int productId, decimal quantityChange, string reason, Core.Entities.StockMovementReason? reasonCode = null, string? observation = null)
    {
        // 8.177-T3 (S1): el motivo estandarizado viaja numérico (contrato T1/T2) y la observación
        // es obligatoria en la UI; los defaults preservan las llamadas legadas.
        var dto = new { QuantityChange = quantityChange, Reason = reason, ReasonCode = reasonCode, Observation = observation };
        var response = await _httpClient.PostAsJsonAsync($"api/products/{productId}/adjust-stock", dto);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync();
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }
    }

    public async Task<Core.DTOs.ProductQuickInfoDto?> GetQuickInfoAsync(string sku)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<Core.DTOs.ProductQuickInfoDto>($"api/products/quick-check/{sku}");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<List<Core.DTOs.ProductQuickInfoDto>> GetSuggestionsAsync(string filter, bool activeOnly, System.Threading.CancellationToken token)
    {
        try
        {
            var url = $"api/products/suggestions?filter={System.Uri.EscapeDataString(filter ?? string.Empty)}&activeOnly={activeOnly.ToString().ToLower()}";
            return await _httpClient.GetFromJsonAsync<List<Core.DTOs.ProductQuickInfoDto>>(url, token)
                   ?? new List<Core.DTOs.ProductQuickInfoDto>();
        }
        catch (System.OperationCanceledException)
        {
            // Propagate cancellation
            throw;
        }
        catch (System.Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Fallo al consultar sugerencias de productos (filtro: '{filter}'): {ex.Message}", "ProductService");
            throw;
        }
    }

    public async Task<Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>> GetPagedAsync(string? filter, int page, int pageSize, string? statusFilter = null, string? sortBy = null, bool isDescending = false, System.Threading.CancellationToken token = default, int? categoryId = null)
    {
        var url = $"api/products?filter={System.Uri.EscapeDataString(filter ?? string.Empty)}&page={page}&pageSize={pageSize}";
        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            url += $"&statusFilter={System.Uri.EscapeDataString(statusFilter)}";
        }
        if (!string.IsNullOrWhiteSpace(sortBy))
        {
            url += $"&sortBy={System.Uri.EscapeDataString(sortBy)}&isDescending={isDescending}";
        }
        // 8.179-T2 (S4): filtro por categoría (subárbol) solo cuando hay selección; "Todas" viaja null.
        if (categoryId.HasValue)
        {
            url += $"&categoryId={categoryId.Value}";
        }
        return await _httpClient.GetFromJsonAsync<Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>>(url, token)
               ?? new Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>();
    }

    public async Task<List<Core.DTOs.ProductDto>> GetVariantsAsync(int parentProductId)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<List<Core.DTOs.ProductDto>>($"api/products/{parentProductId}/variants")
                   ?? new List<Core.DTOs.ProductDto>();
        }
        catch (System.Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error loading variants for parent {parentProductId}: {ex.Message}", nameof(ProductService));
            return new List<Core.DTOs.ProductDto>();
        }
    }

    public async Task<List<Core.DTOs.ProductDto>> GetParentsAsync()
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<List<Core.DTOs.ProductDto>>("api/products/parents")
                   ?? new List<Core.DTOs.ProductDto>();
        }
        catch (System.Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error loading parent products: {ex.Message}", nameof(ProductService));
            return new List<Core.DTOs.ProductDto>();
        }
    }

    public async Task<Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>> GetCandidateVariantsPagedAsync(int parentId, string? filter, int page, int pageSize, System.Threading.CancellationToken token = default)
    {
        var url = $"api/products/{parentId}/candidate-variants?page={page}&pageSize={pageSize}";
        if (!string.IsNullOrWhiteSpace(filter))
        {
            url += $"&filter={System.Uri.EscapeDataString(filter.Trim())}";
        }

        return await _httpClient.GetFromJsonAsync<Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>>(url, token)
               ?? new Core.DTOs.PagedResultDto<Core.DTOs.ProductDto>();
    }

    public async Task<List<Core.DTOs.ProductDto>> LinkVariantsBatchAsync(int parentId, List<int> productIds, System.Threading.CancellationToken token = default)
    {
        var response = await _httpClient.PostAsJsonAsync($"api/products/{parentId}/link-variants", productIds, token);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(token);
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                throw new System.Net.Http.HttpRequestException(ApiErrorParser.FromBody(err, "Conflicto de concurrencia al vincular variantes."), null, System.Net.HttpStatusCode.Conflict);
            }
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }
        var rawJson = await response.Content.ReadAsStringAsync(token);
        return System.Text.Json.JsonSerializer.Deserialize<List<Core.DTOs.ProductDto>>(rawJson, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? new List<Core.DTOs.ProductDto>();
    }

    public async Task<Core.DTOs.ProductDto> UnlinkVariantAsync(int parentId, int variantId, System.Threading.CancellationToken token = default)
    {
        var response = await _httpClient.PostAsync($"api/products/{parentId}/unlink-variant/{variantId}", null, token);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(token);
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                throw new System.Net.Http.HttpRequestException(ApiErrorParser.FromBody(err, "Conflicto de concurrencia al desvincular variante."), null, System.Net.HttpStatusCode.Conflict);
            }
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }
        var rawJson = await response.Content.ReadAsStringAsync(token);
        return System.Text.Json.JsonSerializer.Deserialize<Core.DTOs.ProductDto>(rawJson, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new System.Exception("No se pudo deserializar el producto desvinculado devuelto.");
    }

    public async Task<Core.DTOs.BulkPriceUpdateResultDto> PreviewBulkPricesAsync(Core.DTOs.BulkPriceUpdateRequestDto request, System.Threading.CancellationToken token = default)
    {
        // 8.181-T2 (S5): vista previa sin escrituras; comparte el resultado congelado con el apply.
        var response = await _httpClient.PostAsJsonAsync("api/products/bulk-prices/preview", request, token);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(token);
            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }

        var rawJson = await response.Content.ReadAsStringAsync(token);
        return System.Text.Json.JsonSerializer.Deserialize<Core.DTOs.BulkPriceUpdateResultDto>(
                   rawJson,
                   new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new System.Exception("No se pudo deserializar la vista previa de precios.");
    }

    public async Task<Core.DTOs.BulkPriceUpdateResultDto> ApplyBulkPricesAsync(Core.DTOs.BulkPriceUpdateRequestDto request, System.Threading.CancellationToken token = default)
    {
        // 8.181-T2 (S5): el 409 de concurrencia viaja tipado para que la UI lo distinga de un 400.
        var response = await _httpClient.PostAsJsonAsync("api/products/bulk-prices/apply", request, token);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(token);
            if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
                throw new System.Net.Http.HttpRequestException(
                    ApiErrorParser.FromBody(err, "Conflicto de concurrencia al aplicar la actualización masiva de precios."),
                    null,
                    System.Net.HttpStatusCode.Conflict);
            }

            throw new System.Exception(ApiErrorParser.FromBody(err, $"Error HTTP {(int)response.StatusCode}"));
        }

        var rawJson = await response.Content.ReadAsStringAsync(token);
        return System.Text.Json.JsonSerializer.Deserialize<Core.DTOs.BulkPriceUpdateResultDto>(
                   rawJson,
                   new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new System.Exception("No se pudo deserializar el resultado de la actualización masiva de precios.");
    }
}
