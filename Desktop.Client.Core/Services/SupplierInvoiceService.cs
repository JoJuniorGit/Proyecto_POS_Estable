using Core.DTOs;
using Core.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public partial class SupplierInvoiceService : ISupplierInvoiceService, ISupplierInvoicePreviewMatcher
{
    private readonly HttpClient _httpClient;
    private readonly object _stageIdempotencyLock = new();
    private string? _stagePayloadSignature;
    private string? _stageIdempotencyKey;

    public SupplierInvoiceService(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    public async Task<IReadOnlyList<SupplierSummaryDto>> GetSuppliersAsync(
        string? rifOrNit,
        string? commercialName,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(rifOrNit))
        {
            query.Add($"rif={Uri.EscapeDataString(rifOrNit.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(commercialName))
        {
            query.Add($"commercialName={Uri.EscapeDataString(commercialName.Trim())}");
        }

        // 8.161: sin filtros consulta el listado completo (selector de la vista); con RIF/NIT o
        // nombre conserva la busqueda exacta.
        var route = query.Count == 0
            ? "api/suppliers"
            : $"api/suppliers?{string.Join("&", query)}";
        using var response = await _httpClient.GetAsync(route, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<SupplierSummaryDto>>(
                   cancellationToken: cancellationToken)
               ?? [];
    }

    public async Task<SupplierSummaryDto> CreateSupplierAsync(
        CreateSupplierRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var response = await _httpClient.PostAsJsonAsync(
            "api/suppliers",
            request,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadRequiredResponseAsync<SupplierSummaryDto>(response, cancellationToken);
    }

    public Task<OcrExtractionResultDto> ExtractOcrAsync(
        string filePath,
        int? supplierId,
        SupplierColumnMappingDto? columnMapping,
        CancellationToken cancellationToken = default) =>
        ExtractOcrAsync(filePath, supplierId, columnMapping, null, cancellationToken);

    // 8.147-T6/D12: sube la imagen/PDF al endpoint de extracción OCR. El mapping viaja como
    // campos planos y solo cuando hay plantilla del proveedor; sin él el parser usa keywords
    // genéricas. El archivo va como stream con nombre para conservar la extensión.
    public async Task<OcrExtractionResultDto> ExtractOcrAsync(
        string filePath,
        int? supplierId,
        SupplierColumnMappingDto? columnMapping,
        SupplierOcrTemplateDto? ocrTemplate,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        using var fileStream = File.OpenRead(filePath);
        using var content = new MultipartFormDataContent();
        using var fileContent = new StreamContent(fileStream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(ResolveOcrContentType(filePath));
        content.Add(fileContent, "file", Path.GetFileName(filePath));

        if (supplierId is not null)
        {
            content.Add(
                new StringContent(supplierId.Value.ToString(CultureInfo.InvariantCulture)),
                "supplierId");
        }

        if (columnMapping is not null)
        {
            content.Add(new StringContent(columnMapping.NameColumnName), "nameColumn");
            content.Add(new StringContent(columnMapping.QuantityColumnName), "quantityColumn");
            content.Add(new StringContent(columnMapping.UnitCostColumnName), "unitCostColumn");
            if (!string.IsNullOrWhiteSpace(columnMapping.SupplierCodeColumnName))
            {
                content.Add(new StringContent(columnMapping.SupplierCodeColumnName), "supplierCodeColumn");
            }

            if (!string.IsNullOrWhiteSpace(columnMapping.BarcodeColumnName))
            {
                content.Add(new StringContent(columnMapping.BarcodeColumnName), "barcodeColumn");
            }
        }

        if (ocrTemplate is not null)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(ocrTemplate);
            content.Add(new StringContent(json), "ocrTemplateJson");
        }

        using var response = await _httpClient.PostAsync(
            "api/supplier-invoices/ocr-extract",
            content,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadRequiredResponseAsync<OcrExtractionResultDto>(response, cancellationToken);
    }

    public async Task<SupplierOcrTemplateDto?> GetSupplierOcrTemplateAsync(
        int supplierId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/supplier-invoices/suppliers/{supplierId}/ocr-template",
            cancellationToken);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<SupplierOcrTemplateDto>(cancellationToken: cancellationToken);
    }

    public async Task<SupplierOcrTemplateDto> SaveSupplierOcrTemplateAsync(
        int supplierId,
        SupplierOcrTemplateDto template,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        using var response = await _httpClient.PutAsJsonAsync(
            $"api/supplier-invoices/suppliers/{supplierId}/ocr-template",
            template,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadRequiredResponseAsync<SupplierOcrTemplateDto>(response, cancellationToken);
    }

    private static string ResolveOcrContentType(string filePath) =>
        Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".tif" or ".tiff" => "image/tiff",
            ".pdf" => "application/pdf",
            _ => "application/octet-stream"
        };

    public async Task<IReadOnlyList<SupplierInvoiceLineMatchPreviewDto>> PreviewMatchesAsync(
        SupplierInvoiceMatchPreviewRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var response = await _httpClient.PostAsJsonAsync(
            "api/supplier-invoices/match-preview",
            request,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<SupplierInvoiceLineMatchPreviewDto>>(
                   cancellationToken: cancellationToken)
               ?? [];
    }

    public Task<SupplierInvoiceDetailDto> StageAsync(
        StageSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default)
        => StageWithIdempotencyKeyAsync(request, idempotencyKey: null, cancellationToken);

    /// <summary>
    /// 04-C: staging con una clave de idempotencia persistida por el cliente offline. El replay usa
    /// la misma clave tras un corte para que el hub devuelva la factura ya staged en vez de duplicarla.
    /// </summary>
    public async Task<SupplierInvoiceDetailDto> StageWithIdempotencyKeyAsync(
        StageSupplierInvoiceRequestDto request,
        string? idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string payloadSignature = JsonSerializer.Serialize(request);
        string effectiveKey = string.IsNullOrWhiteSpace(idempotencyKey)
            ? GetStageIdempotencyKey(payloadSignature)
            : idempotencyKey!;
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/supplier-invoices")
        {
            Content = JsonContent.Create(request)
        };
        httpRequest.Headers.Add("Idempotency-Key", effectiveKey);
        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        response.EnsureSuccessStatusCode();
        var staged = await ReadRequiredResponseAsync<SupplierInvoiceDetailDto>(response, cancellationToken);
        ClearStageIdempotencyKey(payloadSignature);
        return staged;
    }

    private string GetStageIdempotencyKey(string payloadSignature)
    {
        lock (_stageIdempotencyLock)
        {
            if (!string.Equals(_stagePayloadSignature, payloadSignature, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(_stageIdempotencyKey))
            {
                _stagePayloadSignature = payloadSignature;
                _stageIdempotencyKey = Guid.NewGuid().ToString("N");
            }

            return _stageIdempotencyKey;
        }
    }

    private void ClearStageIdempotencyKey(string payloadSignature)
    {
        lock (_stageIdempotencyLock)
        {
            if (string.Equals(_stagePayloadSignature, payloadSignature, StringComparison.Ordinal))
            {
                _stagePayloadSignature = null;
                _stageIdempotencyKey = null;
            }
        }
    }

    public async Task<SupplierInvoiceDetailDto?> GetInvoiceAsync(
        int invoiceId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"api/supplier-invoices/{invoiceId}",
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await ReadRequiredResponseAsync<SupplierInvoiceDetailDto>(response, cancellationToken);
    }

    public async Task<SupplierInvoiceDetailDto> ConfirmAsync(
        int invoiceId,
        ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"api/supplier-invoices/{invoiceId}/confirm")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Add("Idempotency-Key", $"inv-conf-{invoiceId}-{Guid.NewGuid():N}");
        using var response = await _httpClient.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadRequiredResponseAsync<SupplierInvoiceDetailDto>(response, cancellationToken);
    }

    public async Task<SupplierInvoiceDetailDto> CreateProductFromLineAsync(
        int invoiceId,
        int lineId,
        CreateInvoiceProductRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var response = await _httpClient.PostAsJsonAsync(
            $"api/supplier-invoices/{invoiceId}/lines/{lineId}/create-product",
            request,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadRequiredResponseAsync<SupplierInvoiceDetailDto>(response, cancellationToken);
    }

    public async Task<SupplierInvoiceDetailDto> LinkProductToLineAsync(
        int invoiceId,
        int lineId,
        LinkInvoiceProductRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var response = await _httpClient.PostAsJsonAsync(
            $"api/supplier-invoices/{invoiceId}/lines/{lineId}/link-product",
            request,
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadRequiredResponseAsync<SupplierInvoiceDetailDto>(response, cancellationToken);
    }

    public async Task<IReadOnlyList<ProductDto>> SearchCatalogProductsAsync(
        string? filter,
        CancellationToken cancellationToken = default)
    {
        var queryFilter = Uri.EscapeDataString((filter ?? string.Empty).Trim());
        var url = $"api/products?filter={queryFilter}&page=1&pageSize=20&statusFilter=active";
        using var response = await _httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        var paged = await response.Content.ReadFromJsonAsync<PagedResultDto<ProductDto>>(
            cancellationToken: cancellationToken);
        return paged?.Items?.ToList() ?? [];
    }

    // 8.175-S6: hidratación del modal de actualización. Deduplica ids (> 0) preservando el orden de
    // primera aparición; un 404 se salta (producto eliminado) y el resto de estados propaga el error.
    public async Task<IReadOnlyList<ProductDto>> GetCatalogProductsByIdsAsync(
        IReadOnlyList<int> productIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(productIds);

        var orderedIds = new List<int>(productIds.Count);
        var seenIds = new HashSet<int>();
        foreach (var productId in productIds)
        {
            if (productId > 0 && seenIds.Add(productId))
            {
                orderedIds.Add(productId);
            }
        }

        var found = new List<ProductDto>(orderedIds.Count);
        foreach (var productId in orderedIds)
        {
            using var response = await _httpClient.GetAsync($"api/products/{productId}", cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                continue;
            }

            response.EnsureSuccessStatusCode();
            var product = await response.Content.ReadFromJsonAsync<ProductDto>(
                cancellationToken: cancellationToken);
            if (product is not null)
            {
                found.Add(product);
            }
        }

        return found;
    }


    private static async Task<TResponse> ReadRequiredResponseAsync<TResponse>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
        where TResponse : class =>
        await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken: cancellationToken)
        ?? throw new InvalidOperationException("The supplier invoice API returned an empty response.");
}
