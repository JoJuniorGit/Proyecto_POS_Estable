import type { components } from './schema';

export type LoginRequest = components['schemas']['LoginRequest'];
export type LoginResultDto = components['schemas']['LoginResultDto'];
export type UserDto = components['schemas']['UserDto'];
export type ClaimPairingRequest = components['schemas']['ClaimPairingRequest'];
export type PairingClaimResponse = components['schemas']['PairingClaimResponse'];
export type ServerPairingInfo = components['schemas']['ServerPairingInfo'];
export type PaymentMethodDto = components['schemas']['PaymentMethodDto'];
export type SyncPushRequest = components['schemas']['SyncPushRequest'];
export type SyncPushItem = components['schemas']['SyncPushItem'];
export type SyncPushItemResult = components['schemas']['SyncPushItemResult'];
export type SyncPushResponse = components['schemas']['SyncPushResponse'];
export type SyncPullResponse = components['schemas']['SyncPullResponse'];
export type SyncChangeDto = components['schemas']['SyncChangeDto'];
export type SyncSnapshotDto = components['schemas']['SyncSnapshotDto'];
export type SyncSnapshotProductDto = components['schemas']['SyncSnapshotProductDto'];
export type SyncSnapshotCategoryDto = components['schemas']['SyncSnapshotCategoryDto'];
export type SyncSnapshotExchangeRateDto = components['schemas']['SyncSnapshotExchangeRateDto'];
export type SyncSnapshotPriceVersionDto = components['schemas']['SyncSnapshotPriceVersionDto'];
export type SupplierSummaryDto = components['schemas']['SupplierSummaryDto'];
export type StageSupplierInvoiceRequestDto = components['schemas']['StageSupplierInvoiceRequestDto'];
export type StageLineDto = components['schemas']['StageLineDto'];
export type SupplierInvoiceDetailDto = components['schemas']['SupplierInvoiceDetailDto'];
export type SupplierInvoiceLineDto = components['schemas']['SupplierInvoiceLineDto'];
export type OcrExtractedLineDto = components['schemas']['OcrExtractedLineDto'];
export type OcrExtractionResultDto = components['schemas']['OcrExtractionResultDto'];
export type ConfirmSupplierInvoiceRequestDto = components['schemas']['ConfirmSupplierInvoiceRequestDto'];
export type ConfirmLineDto = components['schemas']['ConfirmLineDto'];
export type CreateInvoiceProductRequestDto = components['schemas']['CreateInvoiceProductRequestDto'];
export type LinkInvoiceProductRequestDto = components['schemas']['LinkInvoiceProductRequestDto'];
export type CreateSupplierRequestDto = components['schemas']['CreateSupplierRequestDto'];

// 06-E: contrato de listas de precio del hub (endpoints nuevos; se regenera el schema con
// `npm run api:types` cuando el hub actualizado esté disponible).
export interface PriceListRowDto {
  rowNumber: number;
  code: string | null;
  barcode: string | null;
  name: string | null;
  sourcePrice: number | string;
  sourceCurrency: string;
  priceUsd: number | string;
  productId: number | string | null;
  productSku: string | null;
  productName: string | null;
  matchMethod: string;
  currentPriceUsd: number | string | null;
  selectedPriceUsd: number | string | null;
  marginPct: number | string | null;
  skipReason: string | null;
  /** Handoff 2026-12-22: alta automática opt-in del producto faltante. */
  willCreateProduct?: boolean;
}

export interface PriceListPreviewDto {
  fileName: string;
  fileHash: string;
  sheetName: string;
  headerRowNumber: number;
  headers: string[];
  codeColumn: string;
  nameColumn: string | null;
  barcodeColumn: string | null;
  priceColumn: string;
  sourceCurrency: string;
  appliedRate: number | string;
  totalRows: number | string;
  validRows: number | string;
  matchedRows: number | string;
  unmatchedRows: number | string;
  rows: PriceListRowDto[];
  warnings: string[];
  willCreateRows?: number | string;
}

export interface PriceListApplyItemDto {
  productId: number;
  priceUsd: number;
  barcode?: string | null;
  code?: string | null;
  name?: string | null;
  createIfMissing?: boolean;
}

export interface PriceListApplyRequestDto {
  batchId: string;
  items: PriceListApplyItemDto[];
  fileName?: string | null;
  fileHash?: string | null;
  supplierId?: number | null;
  appliedRate?: number | null;
  sourceCurrency?: string | null;
}

export interface PriceListAppliedRowDto {
  productId: number | string;
  sku: string;
  name: string;
  previousPriceUsd: number | string;
  appliedPriceUsd: number | string;
  versionSyncId: string | null;
  versionNumber: number | string | null;
  skipReason: string | null;
  created?: boolean;
}

export interface PriceListApplyResultDto {
  batchId: string;
  replayed: boolean;
  appliedCount: number | string;
  skippedCount: number | string;
  rows: PriceListAppliedRowDto[];
  createdCount?: number | string;
}

/** The C# DTOs have no [Required] metadata, so generated properties are optional. These aliases
 * only require the fields the sync protocol itself guarantees. */
type RequireFields<T, K extends keyof T> = T & Required<Pick<T, K>>;

export type SyncPushResult = RequireFields<SyncPushItemResult, 'clientChangeId' | 'status'>;
export type SyncChange = RequireFields<
  SyncChangeDto,
  'clientChangeId' | 'entityType' | 'entitySyncId' | 'operation'
> & { payload?: unknown };
export type SyncPull = {
  changes: SyncChange[];
  nextSequence: number;
  hasMore: boolean;
};
export type SyncPushResultResponse = { items: SyncPushResult[] };

export const API_PATHS = {
  login: '/api/Auth/login',
  pairingInfo: '/api/Pairing/info',
  pairingClaim: '/api/Pairing/claim',
  paymentMethodsActive: '/api/PaymentMethods/active',
  syncPush: '/api/sync/push',
  syncPull: '/api/sync/pull',
  syncSnapshot: '/api/sync/snapshot',
  suppliers: '/api/suppliers',
  supplierInvoices: '/api/supplier-invoices',
  ocrExtract: '/api/supplier-invoices/ocr-extract',
  priceListPreview: '/api/price-lists/preview',
  priceListApply: '/api/price-lists/apply',
} as const;
