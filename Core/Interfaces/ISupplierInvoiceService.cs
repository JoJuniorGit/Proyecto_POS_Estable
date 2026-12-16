using System;
using Core.DTOs;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Interfaces;

public interface ISupplierInvoiceService
{
    Task<SupplierInvoiceDetailDto> StageAsync(
        StageSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default);

    Task<SupplierInvoiceDetailDto> StageAsync(
        StageSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken,
        SupplierInvoiceStageIdempotency? idempotency);

    Task<SupplierInvoiceDetailDto?> GetInvoiceAsync(
        int invoiceId,
        CancellationToken cancellationToken = default);

    Task<SupplierInvoiceDetailDto> ConfirmAsync(
        int invoiceId,
        ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default);

    Task<SupplierInvoiceDetailDto> ConfirmAsync(
        int invoiceId,
        ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken,
        SupplierInvoiceStageIdempotency? idempotency) =>
        ConfirmAsync(invoiceId, request, cancellationToken);

    Task<SupplierInvoiceDetailDto> CreateProductFromLineAsync(
        int invoiceId,
        int lineId,
        CreateInvoiceProductRequestDto request,
        CancellationToken cancellationToken = default);

    Task<SupplierInvoiceDetailDto> LinkProductToLineAsync(
        int invoiceId,
        int lineId,
        LinkInvoiceProductRequestDto request,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SupplierSummaryDto>> GetSuppliersAsync(
        string? rifOrNit,
        string? commercialName,
        CancellationToken cancellationToken = default);

    Task<SupplierSummaryDto> CreateSupplierAsync(
        CreateSupplierRequestDto request,
        CancellationToken cancellationToken = default);

    Task<SupplierOcrTemplateDto?> GetSupplierOcrTemplateAsync(
        int supplierId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<SupplierOcrTemplateDto?>(null);

    Task<SupplierOcrTemplateDto> SaveSupplierOcrTemplateAsync(
        int supplierId,
        SupplierOcrTemplateDto template,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(template);

    Task<IReadOnlyList<ProductDto>> GetCatalogProductsByIdsAsync(
        IReadOnlyList<int> productIds,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProductDto>>(Array.Empty<ProductDto>());
}

/// <summary>
/// Wave 1 S4: contexto de idempotencia atomica del staging y confirmacion de factura de proveedor.
/// La reserva y la respuesta viven en la misma transaccion de InventoryDbContext que la operacion.
/// </summary>
public sealed class SupplierInvoiceStageIdempotency
{
    public const string PayloadMismatchMessage =
        "La clave de idempotencia ya fue utilizada para una transacción diferente con otro contenido.";

    public const string InProgressMessage =
        "Operación de factura de proveedor en progreso para esta clave de idempotencia.";

    public SupplierInvoiceStageIdempotency(
        string key,
        string requestPath,
        byte[] payloadHash,
        int? userId,
        TimeSpan ttl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestPath);
        ArgumentNullException.ThrowIfNull(payloadHash);

        Key = key;
        RequestPath = requestPath;
        PayloadHash = payloadHash;
        UserId = userId;
        Ttl = ttl > TimeSpan.Zero ? ttl : TimeSpan.FromHours(24);
    }

    public string Key { get; }
    public string RequestPath { get; }
    public byte[] PayloadHash { get; }
    public int? UserId { get; }
    public TimeSpan Ttl { get; }
    public bool PersistedInTransaction { get; set; }
    public bool WasReplay { get; set; }
    public bool IsMismatch { get; set; }
}

public sealed record SupplierSummaryDto(
    int Id,
    string? RifOrNit,
    string CommercialName,
    SupplierColumnMappingDto? ColumnMapping = null,
    // 8.167: moneda de facturación recordada del proveedor (null = sin preferencia).
    string? InvoiceCurrency = null,
    SupplierOcrTemplateDto? OcrTemplate = null);

public sealed record CreateSupplierRequestDto(string? RifOrNit, string CommercialName);

public sealed record BatchCatalogProductsRequestDto(IReadOnlyList<int> ProductIds);
