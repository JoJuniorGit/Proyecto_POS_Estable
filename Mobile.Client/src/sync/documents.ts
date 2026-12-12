import type { HubApi } from '../api/client';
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
      await store.markDocumentError(
        document.id,
        error instanceof Error ? error.message : 'No se pudo procesar el documento.',
      );
      failed += 1;
    }
  }

  return { processed, failed };
}
