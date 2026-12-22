using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public interface IProductImportService
{
    Task<string> GenerateTemplateAsync(string destinationPath);
    Task<List<string>> ReadHeadersAsync(string filePath);
    Task<List<Core.DTOs.ProductImportDto>> ParseFileWithMappingAsync(string filePath, Dictionary<string, string> columnMapping, decimal currentExchangeRate);
    Task<(int added, int updated)> CommitImportAsync(IEnumerable<Core.DTOs.ProductImportDto> products, bool overwriteMerge);
    Task<string> ExportProductsToFileAsync(string destinationPath, bool activeOnly = true, string? filter = null);

    // Handoff 2026-12-22: listas de precio de proveedor. La implementación por defecto preserva los
    // dobles de prueba existentes que solo ejercitan la importación de plantilla.
    Task<Core.DTOs.PriceListPreviewDto> PreviewPriceListAsync(
        string filePath,
        bool createMissingProducts,
        int? supplierId = null) =>
        throw new NotSupportedException("La importación de listas de precios no está disponible en este cliente.");

    Task<Core.DTOs.PriceListApplyResultDto> ApplyPriceListAsync(Core.DTOs.PriceListApplyRequestDto request) =>
        throw new NotSupportedException("La aplicación de listas de precios no está disponible en este cliente.");
}
