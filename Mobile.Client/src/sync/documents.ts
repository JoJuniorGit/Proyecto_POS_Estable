import { HubUnavailableError, SessionExpiredError, type HubApi } from '../api/client';
import type {
  ConfirmLineDto,
  OcrExtractionResultDto,
  PriceListApplyItemDto,
  PriceListPreviewDto,
  StageLineDto,
  SupplierInvoiceDetailDto,
  SupplierSummaryDto,
} from '../api/types';
import type { DocumentKind, LocalStore } from '../db/store';

/** 06-E: mismos límites que el hub, validados también en el dispositivo. */
export const INVOICE_MAX_BYTES = 20 * 1024 * 1024;
export const PRICE_LIST_MAX_BYTES = 10 * 1024 * 1024;
export const INVOICE_EXTENSIONS = ['.pdf', '.png', '.jpg', '.jpeg', '.webp', '.bmp', '.tif', '.tiff'];
export const PRICE_LIST_EXTENSIONS = ['.xlsx', '.csv'];

export function validateDocumentFile(
  kind: DocumentKind,
  fileName: string,
  sizeBytes: number,
): string | null {
  const extension = extensionOf(fileName);
  const allowed = kind === 'invoice' ? INVOICE_EXTENSIONS : PRICE_LIST_EXTENSIONS;
  if (!allowed.includes(extension)) {
    return kind === 'invoice'
      ? 'Formato no soportado: use PDF, PNG, JPG, WEBP, BMP, TIF o TIFF.'
      : 'Formato no soportado: use XLSX o CSV. El .xls antiguo no se acepta.';
  }

  const max = kind === 'invoice' ? INVOICE_MAX_BYTES : PRICE_LIST_MAX_BYTES;
  if (sizeBytes <= 0) return 'El archivo está vacío.';
  if (sizeBytes > max) {
    return `El archivo supera el tamaño máximo de ${Math.round(max / (1024 * 1024))} MB.`;
  }

  return null;
}

export function extensionOf(fileName: string): string {
  const index = fileName.lastIndexOf('.');
  return index >= 0 ? fileName.slice(index).toLowerCase() : '';
}

export interface DocumentProcessingResult {
  processed: number;
  failed: number;
}

/**
 * Sube los documentos pendientes al hub y guarda su preview. No confirma ni aplica nada:
 * OCR/staging/confirmación y el apply de precios exigen una acción explícita del operador.
 */
export async function processPendingDocuments(
  api: HubApi,
  store: LocalStore,
): Promise<DocumentProcessingResult> {
  const documents = await store.getPendingDocuments();
  let processed = 0;
  let failed = 0;

  for (const document of documents) {
    await store.markDocumentUploading(document.id);
    try {
      const file = {
        uri: document.localUri,
        name: document.fileName,
        mimeType: document.mimeType || 'application/octet-stream',
      };
      const preview =
        document.kind === 'invoice'
          ? await api.ocrExtract(file, document.supplierId ?? undefined)
          : await api.priceListPreview(file, document.supplierId ?? undefined);
      await store.markDocumentPreview(document.id, JSON.stringify(preview));
      processed += 1;
    } catch (error) {
      const message = error instanceof Error ? error.message : 'No se pudo procesar el documento.';
      // Un corte de red no invalida el archivo: queda pendiente y se reintenta en el próximo
      // sync (S5). Solo los rechazos de validación del hub pasan a error definitivo.
      if (error instanceof HubUnavailableError || error instanceof SessionExpiredError) {
        await store.markDocumentPending(document.id, message);
      } else {
        await store.markDocumentError(document.id, message);
      }
      failed += 1;
    }
  }

  return { processed, failed };
}

/** Filas que el operador ve como "subir": producto enlazado, precio válido y mayor al actual. */
export function buildPriceListApplyItems(preview: PriceListPreviewDto): PriceListApplyItemDto[] {
  return preview.rows
    .filter(
      (row) =>
        row.productId != null
        && !row.skipReason
        && Number(row.priceUsd) > Number(row.currentPriceUsd ?? 0),
    )
    .map((row) => ({ productId: Number(row.productId), priceUsd: Number(row.priceUsd) }));
}

/** Líneas OCR al contrato de staging; las confianzas ausentes viajan como null. */
export function buildStageLines(ocr: OcrExtractionResultDto): StageLineDto[] {
  return ocr.lines.map((line) => ({
    supplierCode: line.supplierCode ?? null,
    barcode: line.barcode ?? null,
    name: line.name ?? null,
    quantity: Number(line.quantity ?? 0),
    unitCostDocument: Number(line.unitCost ?? 0),
    ocrNameConfidence: line.nameConfidence == null ? null : Number(line.nameConfidence),
    ocrQuantityConfidence: line.quantityConfidence == null ? null : Number(line.quantityConfidence),
    ocrUnitCostConfidence: line.unitCostConfidence == null ? null : Number(line.unitCostConfidence),
    conversionFactor: line.extractedConversionFactor == null ? null : Number(line.extractedConversionFactor),
  }));
}

/**
 * 8.212 (S3/S4): línea editable de la vista previa OCR/manual. Los campos numéricos se guardan
 * como texto para respetar coma o punto mientras el operador escribe.
 */
export interface EditableInvoiceLine {
  supplierCode: string;
  barcode: string;
  name: string;
  quantity: string;
  unitCost: string;
  ocrNameConfidence: number | null;
  ocrQuantityConfidence: number | null;
  ocrUnitCostConfidence: number | null;
  conversionFactor: number | null;
}

export function emptyDraftLine(): EditableInvoiceLine {
  return {
    supplierCode: '',
    barcode: '',
    name: '',
    quantity: '',
    unitCost: '',
    ocrNameConfidence: null,
    ocrQuantityConfidence: null,
    ocrUnitCostConfidence: null,
    conversionFactor: null,
  };
}

export function ocrLinesToDraft(ocr: OcrExtractionResultDto): EditableInvoiceLine[] {
  return (ocr.lines ?? []).map((line) => ({
    supplierCode: line.supplierCode ?? '',
    barcode: line.barcode ?? '',
    name: line.name ?? '',
    quantity: line.quantity == null ? '' : String(line.quantity),
    unitCost: line.unitCost == null ? '' : String(line.unitCost),
    ocrNameConfidence: line.nameConfidence == null ? null : Number(line.nameConfidence),
    ocrQuantityConfidence: line.quantityConfidence == null ? null : Number(line.quantityConfidence),
    ocrUnitCostConfidence: line.unitCostConfidence == null ? null : Number(line.unitCostConfidence),
    conversionFactor: line.extractedConversionFactor == null ? null : Number(line.extractedConversionFactor),
  }));
}

export function hasReadableIdentifier(line: {
  supplierCode?: string | null;
  barcode?: string | null;
  name?: string | null;
}): boolean {
  return Boolean(line.supplierCode?.trim() || line.barcode?.trim() || line.name?.trim());
}

function parseDraftNumber(value: string): number {
  const normalized = value.trim().replace(',', '.');
  if (!normalized) return 0;
  const parsed = Number(normalized);
  return Number.isFinite(parsed) ? parsed : 0;
}

/** Líneas editadas de la vista previa al contrato de staging (solo filas legibles). */
export function buildStageLinesFromDraft(lines: EditableInvoiceLine[]): StageLineDto[] {
  return lines.filter(hasReadableIdentifier).map((line) => ({
    supplierCode: line.supplierCode.trim() || null,
    barcode: line.barcode.trim() || null,
    name: line.name.trim() || null,
    quantity: parseDraftNumber(line.quantity),
    unitCostDocument: parseDraftNumber(line.unitCost),
    ocrNameConfidence: line.ocrNameConfidence == null ? null : Number(line.ocrNameConfidence),
    ocrQuantityConfidence: line.ocrQuantityConfidence == null ? null : Number(line.ocrQuantityConfidence),
    ocrUnitCostConfidence: line.ocrUnitCostConfidence == null ? null : Number(line.ocrUnitCostConfidence),
    conversionFactor: line.conversionFactor == null ? null : Number(line.conversionFactor),
  }));
}

/** 8.212 (S2): EAN/UPC opcional; si viene informado debe tener entre 8 y 14 dígitos. */
export function isValidEanUpc(value: string | null | undefined): boolean {
  return /^\d{8,14}$/.test((value ?? '').trim());
}

export function normalizeSupplierRif(value?: string | null): string {
  return (value ?? '').replace(/[^A-Za-z0-9]/g, '').toUpperCase();
}

export function normalizeSupplierName(value?: string | null): string {
  if (!value || !value.trim()) return '';
  const decomposed = value.trim().normalize('NFD');
  let builder = '';
  let pendingSeparator = false;
  for (const character of decomposed) {
    if (/\p{M}/u.test(character)) continue;
    if (/[\p{L}\p{N}]/u.test(character)) {
      if (pendingSeparator && builder.length > 0) builder += ' ';
      builder += character.toUpperCase();
      pendingSeparator = false;
    } else if (builder.length > 0) {
      pendingSeparator = true;
    }
  }
  return builder;
}

/** 8.212 (S3): proveedor existente por RIF normalizado primero, luego por nombre normalizado. */
export function matchDetectedSupplier(
  suppliers: SupplierSummaryDto[],
  detectedRif?: string | null,
  detectedSupplierName?: string | null,
): SupplierSummaryDto | null {
  const rif = normalizeSupplierRif(detectedRif);
  const name = normalizeSupplierName(detectedSupplierName);
  if (rif) {
    const byRif = suppliers.find((supplier) => normalizeSupplierRif(supplier.rifOrNit) === rif);
    if (byRif) return byRif;
  }
  if (name) {
    const byName = suppliers.find((supplier) => normalizeSupplierName(supplier.commercialName) === name);
    if (byName) return byName;
  }
  return null;
}

/** Solo las líneas resueltas se confirman; las que no tienen producto quedan fuera. */
export function buildConfirmLines(invoice: SupplierInvoiceDetailDto): ConfirmLineDto[] {
  return invoice.lines
    .filter((line) => line.resolvedProductId != null)
    .map((line) => ({
      lineId: Number(line.id),
      isApproved: true,
      marginRetailOverride: null,
      marginWholesaleOverride: null,
    }));
}
