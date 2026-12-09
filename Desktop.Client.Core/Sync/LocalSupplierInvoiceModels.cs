using Core.DTOs;

namespace Desktop.Client.Sync;

/// <summary>04-C: línea capturada para el staging local de una factura de proveedor.</summary>
public sealed record LocalSupplierInvoiceLineDraft(
    string? SupplierCode,
    string? Barcode,
    string? Name,
    decimal Quantity,
    decimal UnitCostDocument,
    decimal ConversionFactor = 1m,
    decimal? OcrNameConfidence = null,
    decimal? OcrQuantityConfidence = null,
    decimal? OcrUnitCostConfidence = null);

/// <summary>04-C: cabecera + líneas de un staging local. SupplierId &lt;= 0 se envía al hub como
/// proveedor libre (RIF + nombre) porque no tiene identidad global.</summary>
public sealed record LocalSupplierInvoiceDraft(
    int? SupplierId,
    string? SupplierRifOrNit,
    string? SupplierCommercialName,
    string? InvoiceNumber,
    string Currency,
    decimal AppliedRate,
    string StageIdempotencyKey,
    IReadOnlyList<LocalSupplierInvoiceLineDraft> Lines);

/// <summary>04-C: factura pendiente de replay contra el hub (stage → link → confirm diferido).</summary>
public sealed record LocalPendingSupplierInvoice(
    int LocalId,
    Guid SyncId,
    int? HubInvoiceId,
    int? SupplierId,
    string? SupplierRifOrNit,
    string? SupplierCommercialName,
    string Currency,
    decimal AppliedRate,
    string StageIdempotencyKey,
    string? ConfirmCurrency,
    decimal? ConfirmRate,
    RoundingRuleType? ConfirmRoundingRule,
    IReadOnlyList<LocalPendingSupplierInvoiceLine> Lines);

public sealed record LocalPendingSupplierInvoiceLine(
    int LocalLineId,
    Guid SyncId,
    int? HubLineId,
    string? SupplierCode,
    string? Barcode,
    string? Name,
    decimal Quantity,
    decimal UnitCostDocument,
    decimal ConversionFactor,
    int? ResolvedProductLocalId,
    Guid? ResolvedProductSyncId,
    string? ResolvedProductSku,
    string MatchMethod,
    decimal? MarginRetailOverride,
    decimal? MarginWholesaleOverride,
    bool IsApproved,
    RoundingRuleType? RoundingRule,
    string? ConfirmName,
    decimal? ConfirmQuantity,
    decimal? ConfirmUnitCostDocument);

/// <summary>04-C: ids de línea devueltos por el stage remoto, para mapear el confirm diferido.</summary>
public sealed record HubLineMapping(int LocalLineId, int HubLineId);
