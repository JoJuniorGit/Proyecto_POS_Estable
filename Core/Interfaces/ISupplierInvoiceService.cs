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

    Task<SupplierInvoiceDetailDto?> GetInvoiceAsync(
        int invoiceId,
        CancellationToken cancellationToken = default);

    Task<SupplierInvoiceDetailDto> ConfirmAsync(
        int invoiceId,
        ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default);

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
