import { HubUnavailableError, SessionExpiredError, type HubApi } from '../api/client';
import type {
  ConfirmLineDto,
  OcrExtractionResultDto,
  PriceListApplyItemDto,
  PriceListPreviewDto,
  StageLineDto,
  SupplierInvoiceDetailDto,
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
