using Core.DTOs;

namespace Core.Interfaces;

/// <summary>
/// 06-E: parser y aplicador de listas de precio de proveedor. El preview parsea el archivo
/// (xlsx/csv) y compara contra el catálogo; el apply revalida el piso actual y crea versiones
/// append-only con origen <c>PriceList</c>.
/// </summary>
public interface IPriceListService
{
    Task<PriceListPreviewDto> PreviewAsync(
        byte[] content,
        string fileName,
        int? supplierId,
        bool autoCreateMissing = false,
        CancellationToken cancellationToken = default);

    Task<PriceListApplyResultDto> ApplyAsync(
        PriceListApplyRequestDto request,
        CancellationToken cancellationToken = default);
}
