using System.Collections.Generic;

namespace Core.DTOs;

/// <summary>
/// 06-E (D2=A): contrato del parser/importador de listas de precio del hub. El preview es de
/// solo lectura; el apply solo puede subir precios (el activo actual es piso) y crea versiones.
/// </summary>
public sealed record PriceListRowDto(
    int RowNumber,
    string? Code,
    string? Barcode,
    string? Name,
    decimal SourcePrice,
    string SourceCurrency,
    decimal PriceUsd,
    int? ProductId,
    string? ProductSku,
    string? ProductName,
    string MatchMethod,
    decimal? CurrentPriceUsd,
    decimal? SelectedPriceUsd,
    decimal? MarginPct,
    string? SkipReason);

public sealed record PriceListPreviewDto(
    string FileName,
    string FileHash,
    string SheetName,
    int HeaderRowNumber,
    IReadOnlyList<string> Headers,
    string CodeColumn,
    string? NameColumn,
    string? BarcodeColumn,
    string PriceColumn,
    string SourceCurrency,
    decimal AppliedRate,
    int TotalRows,
    int ValidRows,
    int MatchedRows,
    int UnmatchedRows,
    IReadOnlyList<PriceListRowDto> Rows,
    IReadOnlyList<string> Warnings);

public sealed record PriceListApplyItemDto(int ProductId, decimal PriceUsd);

public sealed record PriceListApplyRequestDto(
    Guid BatchId,
    IReadOnlyList<PriceListApplyItemDto> Items,
    string? FileName = null,
    string? FileHash = null,
    int? SupplierId = null,
    decimal? AppliedRate = null,
    string? SourceCurrency = null);

public sealed record PriceListAppliedRowDto(
    int ProductId,
    string Sku,
    string Name,
    decimal PreviousPriceUsd,
    decimal AppliedPriceUsd,
    Guid? VersionSyncId,
    int? VersionNumber,
    string? SkipReason);

public sealed record PriceListApplyResultDto(
    Guid BatchId,
    bool Replayed,
    int AppliedCount,
    int SkippedCount,
    IReadOnlyList<PriceListAppliedRowDto> Rows);
