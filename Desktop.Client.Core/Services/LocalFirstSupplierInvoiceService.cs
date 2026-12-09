using Core.Interfaces;
using Core.DTOs;
using Core.Logging;
using Desktop.Client.Sync;

namespace Desktop.Client.Services;

/// <summary>
/// 04-C: fachada offline-first de facturas de proveedor. El staging se captura en SQLite con ids
/// locales cuando el hub no responde; el confirm queda pendiente y se reejecuta contra el hub con
/// sus validaciones intactas. OCR y los re-vínculos de una factura ya staged en el hub requieren
/// conexión; el parser tabular es local.
/// </summary>
public sealed class LocalFirstSupplierInvoiceService : ISupplierInvoiceService
{
    private readonly SupplierInvoiceService _inner;
    private readonly ILocalStore _store;

    public LocalFirstSupplierInvoiceService(SupplierInvoiceService inner, ILocalStore store)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(store);
        _inner = inner;
        _store = store;
    }

    public Task<List<string>> ReadHeadersAsync(string filePath, CancellationToken cancellationToken = default)
        => _inner.ReadHeadersAsync(filePath, cancellationToken);

    public Task<List<StageLineDto>> ParseFileWithMappingAsync(
        string filePath,
        SupplierColumnMappingDto columnMapping,
        CancellationToken cancellationToken = default)
        => _inner.ParseFileWithMappingAsync(filePath, columnMapping, cancellationToken);

    public async Task<OcrExtractionResultDto> ExtractOcrAsync(
        string filePath,
        int? supplierId,
        SupplierColumnMappingDto? columnMapping,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _inner.ExtractOcrAsync(filePath, supplierId, columnMapping, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            throw new InvalidOperationException(
                "El OCR requiere conexión con el hub. Use un archivo tabular (xlsx/csv/xml) o cargue la factura cuando el hub esté disponible.",
                exception);
        }
    }

    public Task<OcrExtractionResultDto> ExtractOcrAsync(
        string filePath,
        int? supplierId,
        SupplierColumnMappingDto? columnMapping,
        SupplierOcrTemplateDto? ocrTemplate,
        CancellationToken cancellationToken = default)
        => _inner.ExtractOcrAsync(filePath, supplierId, columnMapping, ocrTemplate, cancellationToken);

    public Task<SupplierOcrTemplateDto?> GetSupplierOcrTemplateAsync(
        int supplierId,
        CancellationToken cancellationToken = default)
        => _inner.GetSupplierOcrTemplateAsync(supplierId, cancellationToken);

    public Task<SupplierOcrTemplateDto> SaveSupplierOcrTemplateAsync(
        int supplierId,
        SupplierOcrTemplateDto template,
        CancellationToken cancellationToken = default)
        => _inner.SaveSupplierOcrTemplateAsync(supplierId, template, cancellationToken);

    public async Task<IReadOnlyList<SupplierSummaryDto>> GetSuppliersAsync(
        string? rifOrNit,
        string? commercialName,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var suppliers = await _inner.GetSuppliersAsync(rifOrNit, commercialName, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(rifOrNit) && string.IsNullOrWhiteSpace(commercialName))
            {
                try
                {
                    await _store.SaveSuppliersAsync(suppliers, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception cacheException)
                {
                    ClientStateLogger.LogWarning(
                        $"[OFFLINE] No se pudo cachear proveedores: {cacheException.Message}",
                        nameof(LocalFirstSupplierInvoiceService));
                }
            }

            return suppliers;
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            await RequireSnapshotAsync(exception, cancellationToken).ConfigureAwait(false);
            return await _store.GetCachedSuppliersAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SupplierSummaryDto> CreateSupplierAsync(
        CreateSupplierRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return await _inner.CreateSupplierAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            await RequireSnapshotAsync(exception, cancellationToken).ConfigureAwait(false);
            // Alta local transitoria: el hub recibe el proveedor como datos libres (RIF + nombre)
            // al reejecutar el staging; no hay identidad global que inventar.
            return new SupplierSummaryDto(0, request.RifOrNit, request.CommercialName);
        }
    }

    public async Task<SupplierInvoiceDetailDto> StageAsync(
        StageSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var staged = await _inner.StageAsync(request, cancellationToken).ConfigureAwait(false);
            try
            {
                await _store.SaveSupplierInvoiceMirrorAsync(staged, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception mirrorException)
            {
                ClientStateLogger.LogWarning(
                    $"[OFFLINE] No se pudo espejar la factura #{staged.Id}: {mirrorException.Message}",
                    nameof(LocalFirstSupplierInvoiceService));
            }

            return staged;
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            await RequireSnapshotAsync(exception, cancellationToken).ConfigureAwait(false);
            var draft = new LocalSupplierInvoiceDraft(
                request.SupplierId,
                request.SupplierRifOrNit,
                request.SupplierCommercialName,
                null,
                request.Currency,
                request.AppliedRate,
                Guid.NewGuid().ToString("N"),
                request.Lines
                    .Select(line => new LocalSupplierInvoiceLineDraft(
                        line.SupplierCode,
                        line.Barcode,
                        line.Name,
                        line.Quantity,
                        line.UnitCostDocument,
                        line.ConversionFactor is > 0m ? line.ConversionFactor.Value : 1m,
                        line.OcrNameConfidence,
                        line.OcrQuantityConfidence,
                        line.OcrUnitCostConfidence))
                    .ToList());
            return await _store.StageLocalSupplierInvoiceAsync(draft, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SupplierInvoiceDetailDto?> GetInvoiceAsync(
        int invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId >= SqliteLocalStore.LocalSupplierInvoiceIdFloor)
        {
            return await _store.GetLocalSupplierInvoiceAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await _inner.GetInvoiceAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            await RequireSnapshotAsync(exception, cancellationToken).ConfigureAwait(false);
            return await _store.GetLocalSupplierInvoiceByHubIdAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SupplierInvoiceDetailDto> ConfirmAsync(
        int invoiceId,
        ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (invoiceId >= SqliteLocalStore.LocalSupplierInvoiceIdFloor)
        {
            return await _store.ConfirmLocalSupplierInvoiceAsync(invoiceId, request, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var result = await _inner.ConfirmAsync(invoiceId, request, cancellationToken).ConfigureAwait(false);
            var mirror = await _store.GetLocalSupplierInvoiceByHubIdAsync(invoiceId, cancellationToken).ConfigureAwait(false);
            if (mirror is not null)
            {
                await _store.MarkSupplierInvoiceConfirmedAsync(mirror.Id, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            await RequireSnapshotAsync(exception, cancellationToken).ConfigureAwait(false);
            var mirror = await _store.GetLocalSupplierInvoiceByHubIdAsync(invoiceId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    "La factura se preparó en el hub y no tiene copia local; reconecte para confirmarla.");
            return await _store.ConfirmLocalSupplierInvoiceAsync(mirror.Id, request, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<SupplierInvoiceDetailDto> CreateProductFromLineAsync(
        int invoiceId,
        int lineId,
        CreateInvoiceProductRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (invoiceId >= SqliteLocalStore.LocalSupplierInvoiceIdFloor)
        {
            await _store.CreateLocalProductFromInvoiceLineAsync(
                invoiceId,
                lineId,
                request.Barcode,
                request.Name,
                cancellationToken).ConfigureAwait(false);
            return (await _store.GetLocalSupplierInvoiceAsync(invoiceId, cancellationToken).ConfigureAwait(false))!;
        }

        return await RequireOnlineAsync(
            () => _inner.CreateProductFromLineAsync(invoiceId, lineId, request, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SupplierInvoiceDetailDto> LinkProductToLineAsync(
        int invoiceId,
        int lineId,
        LinkInvoiceProductRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (invoiceId >= SqliteLocalStore.LocalSupplierInvoiceIdFloor)
        {
            var marginRetail = request.MarginOverrides?.FirstOrDefault()?.MarginRetail;
            var marginWholesale = request.MarginOverrides?.FirstOrDefault()?.MarginWholesale;
            return await _store.LinkLocalInvoiceLineAsync(
                invoiceId,
                lineId,
                request.ProductId,
                marginRetail,
                marginWholesale,
                request.RoundingRule,
                cancellationToken).ConfigureAwait(false);
        }

        return await RequireOnlineAsync(
            () => _inner.LinkProductToLineAsync(invoiceId, lineId, request, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ProductDto>> SearchCatalogProductsAsync(
        string? filter,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _inner.SearchCatalogProductsAsync(filter, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            await RequireSnapshotAsync(exception, cancellationToken).ConfigureAwait(false);
            var paged = await _store.GetProductsPagedAsync(
                filter,
                page: 1,
                pageSize: 20,
                statusFilter: "active",
                sortBy: "name",
                isDescending: false,
                categoryLocalId: null,
                cancellationToken).ConfigureAwait(false);
            return paged.Items.ToList();
        }
    }

    public async Task<IReadOnlyList<ProductDto>> GetCatalogProductsByIdsAsync(
        IReadOnlyList<int> productIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(productIds);
        try
        {
            return await _inner.GetCatalogProductsByIdsAsync(productIds, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            await RequireSnapshotAsync(exception, cancellationToken).ConfigureAwait(false);
            var result = new List<ProductDto>();
            foreach (var productId in productIds.Distinct())
            {
                var product = await _store.GetProductByLocalIdAsync(productId, cancellationToken).ConfigureAwait(false);
                if (product is not null)
                {
                    result.Add(product);
                }
            }

            return result;
        }
    }

    private async Task RequireSnapshotAsync(Exception original, CancellationToken cancellationToken)
    {
        var state = await _store.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
        if (!state.HasSnapshot)
        {
            throw original;
        }
    }

    private static async Task<T> RequireOnlineAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            throw new InvalidOperationException(
                "Esta operación sobre una factura ya staged en el hub requiere conexión. Reintente cuando el hub esté disponible.",
                exception);
        }
    }
}
