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
export type SupplierInvoiceDetailDto = components['schemas']['SupplierInvoiceDetailDto'];
export type SupplierInvoiceLineDto = components['schemas']['SupplierInvoiceLineDto'];
export type OcrExtractedLineDto = components['schemas']['OcrExtractedLineDto'];
export type OcrExtractionResultDto = components['schemas']['OcrExtractionResultDto'];
export type ConfirmSupplierInvoiceRequestDto = components['schemas']['ConfirmSupplierInvoiceRequestDto'];
export type ConfirmLineDto = components['schemas']['ConfirmLineDto'];
export type CreateInvoiceProductRequestDto = components['schemas']['CreateInvoiceProductRequestDto'];
export type LinkInvoiceProductRequestDto = components['schemas']['LinkInvoiceProductRequestDto'];
export type CreateSupplierRequestDto = components['schemas']['CreateSupplierRequestDto'];

// The checked-in OpenAPI schema predates these additive hub contracts (8.241-8.252 + supplier
// prices); they mirror Core/DTOs until `npm run api:types` is regenerated against a live hub.
export type StageLineDto = components['schemas']['StageLineDto'] & {
  /** 8.241: explicit product link chosen in the preview; staging skips auto-match. */
  linkedProductId?: number | string | null;
  /** 8.241: line will create a new product; staging leaves it unresolved. */
  createNewProduct?: boolean;
  /** 8.249: explicit C/U (conversion factor) prevails over the remembered factor. */
  explicitConversionFactor?: boolean;
};

export type CreateInvoiceProductRequestDtoExtra = {
  /** 8.251: profit margins entered on the line are stored on the created product. */
  profitMarginRetail?: number | string | null;
  profitMarginWholesale?: number | string | null;
};

export type CreateInvoiceProductPayload = CreateInvoiceProductRequestDto & CreateInvoiceProductRequestDtoExtra;

/** 8.252: current open business day (last closure + 1, or Venezuela local date). */
export interface CurrentBusinessDayDto {
  businessDay: string;
}

/** Hub sales history row (GET /api/sales/history). Tolerant to legacy key casing. */
export interface HubSaleHistoryDto {
  id?: number | string | null;
  invoiceNumber?: number | string | null;
  date?: string | null;
  dateLocal?: string | null;
  syncId?: string | null;
  businessDay?: string | null;
  totalUSD?: number | string | null;
  totalUsd?: number | string | null;
  effectiveTotalUSD?: number | string | null;
  effectiveTotalUsd?: number | string | null;
  appliedRate?: number | string | null;
  totalBsS?: number | string | null;
  status?: string | null;
  finalPaidAmountBsS?: number | string | null;
  cashierName?: string | null;
  customerName?: string | null;
  customerCedula?: string | null;
  conflictReason?: string | null;
  items?: HubSaleHistoryItemDto[] | null;
  payments?: HubSaleHistoryPaymentDto[] | null;
}

export interface HubSaleHistoryItemDto {
  id?: number | string | null;
  productName?: string | null;
  quantity?: number | string | null;
  unitPrice?: number | string | null;
  unitPriceBsS?: number | string | null;
  subtotalBsS?: number | string | null;
  isCustomPrice?: boolean | null;
}

export interface HubSaleHistoryPaymentDto {
  methodName?: string | null;
  amountBsS?: number | string | null;
  reference?: string | null;
}

/** 8.253: Auditoría de ventas por medio de pago (GET /api/audit/sales). */
export interface SalesAuditClosureDto {
  id?: number | string | null;
  businessDay?: string | null;
  closedAtUtc?: string | null;
  cashierName?: string | null;
}

export interface SalesAuditPaymentRowDto {
  saleId?: number | string | null;
  invoiceNumber?: number | string | null;
  paymentDateUtc?: string | null;
  customerName?: string | null;
  paymentMethodName?: string | null;
  referenceNumber?: string | null;
  amountUsd?: number | string | null;
  amountBsS?: number | string | null;
  currencyCode?: string | null;
  isCashAdvance?: boolean | null;
}

export interface SalesAuditGroupDto {
  key?: string | null;
  label?: string | null;
  count?: number | string | null;
  totalAmountUsd?: number | string | null;
  totalAmountBsS?: number | string | null;
  items?: SalesAuditPaymentRowDto[] | null;
}

export interface SalesAuditResponseDto {
  closures?: SalesAuditClosureDto[] | null;
  selectedClosure?: SalesAuditClosureDto | null;
  groups?: SalesAuditGroupDto[] | null;
}

/** 8.244: pricing policy defaults returned by GET api/settings/pricing-policies. */
export interface PricingPoliciesDto {
  usdRoundingRule?: number | string | null;
  cashBsRoundingRule?: number | string | null;
  enforceMinimumMarginFloor?: boolean;
  defaultProfitMarginPercent?: number | string | null;
}

/** 8.241: preview of catalog matches for OCR/manual invoice lines (read-only). */
export interface SupplierInvoiceMatchPreviewRequestDto {
  supplierId: number | null;
  lines: StageLineDto[];
}

export interface SupplierInvoiceLineMatchPreviewDto {
  lineIndex: number | string;
  productId: number | string | null;
  productName: string | null;
  productSku: string | null;
  oldCostPriceUSD: number | string | null;
  oldStockQuantity: number | string | null;
  matchMethod: string;
  oldProfitMarginRetail?: number | string | null;
  oldProfitMarginWholesale?: number | string | null;
  conversionFactor?: number | string | null;
}

/** Distributor price for a product (GET api/supplier-prices/{productId}). */
export interface SupplierProductPriceDto {
  supplierId: number | string;
  supplierName: string;
  priceUsd: number | string;
  updatedAtUtc: string;
  fileName?: string | null;
}

/** Last uploaded price list per supplier (GET api/supplier-prices/last-uploads). */
export interface SupplierLastUploadDto {
  supplierId: number | string;
  supplierName: string;
  fileName?: string | null;
  lastUploadedAtUtc?: string | null;
}

/** Minimal hub product hit used to resolve a local SKU to its hub id. */
export interface HubProductHitDto {
  id: number | string;
  sku?: string | null;
  name?: string | null;
  costPriceUSD?: number | string | null;
  profitMarginRetail?: number | string | null;
  profitMarginWholesale?: number | string | null;
  hasWholesale?: boolean;
  unitsPerPackage?: number | string | null;
}

export interface PagedResultDto<T> {
  items?: T[] | null;
  totalCount?: number | string | null;
  hasMore?: boolean | null;
}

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

export interface CreditFrequentDebtorDto {
  customerId?: number | string | null;
  customerName?: string | null;
  customerCedulaOrRif?: string | null;
  openCount?: number | string | null;
  totalBalanceUSD?: number | string | null;
  totalBalanceTodayBsS?: number | string | null;
  hasOverdue?: boolean | null;
}

export interface CreditReceivableItemDto {
  receivableId?: number | string | null;
  customerId?: number | string | null;
  customerName?: string | null;
  customerCedulaOrRif?: string | null;
  saleId?: number | string | null;
  invoiceNumber?: number | string | null;
  originalUSD?: number | string | null;
  balanceUSD?: number | string | null;
  originalBsS?: number | string | null;
  historicalRate?: number | string | null;
  balanceTodayBsS?: number | string | null;
  issuedAtUtc?: string | null;
  dueDateUtc?: string | null;
  status?: string | null;
  isOverdue?: boolean | null;
  origin?: string | null;
  concept?: string | null;
}

export interface CreditReceivablesListDto {
  items?: CreditReceivableItemDto[] | null;
  totalOpenUSD?: number | string | null;
  totalOverdueUSD?: number | string | null;
  openCount?: number | string | null;
  todayRate?: number | string | null;
  totalCount?: number | string | null;
  page?: number | string | null;
  pageSize?: number | string | null;
  hasMore?: boolean | null;
  frequentDebtors?: CreditFrequentDebtorDto[] | null;
}

export interface CustomerSummaryDto {
  id: number | string;
  name?: string | null;
  cedulaOrRif?: string | null;
  isDefault?: boolean | null;
}

export interface CreateCreditDebtRequestDto {
  customerId: number;
  newCustomerName?: string | null;
  exchangeRate: number;
  concept?: string | null;
  items?: Array<{ productId: number; quantity: number }>;
  amountUSD?: number | null;
  amountBsS?: number | null;
  idempotencyKey?: string | null;
}

export interface CreateCreditDebtResultDto {
  receivableId?: number | string | null;
  saleId?: number | string | null;
  customerId?: number | string | null;
  customerName?: string | null;
  concept?: string | null;
  origin?: string | null;
  originalUSD?: number | string | null;
  balanceUSD?: number | string | null;
  originalBsS?: number | string | null;
  historicalRate?: number | string | null;
  issuedAtUtc?: string | null;
  dueDateUtc?: string | null;
  status?: string | null;
  totalOpenDebtUSD?: number | string | null;
}

export interface CreditPaymentRegisterRequestDto {
  customerId: number;
  amountUSD: number;
  paymentMethodId: number;
  referenceNumber?: string | null;
  receivableIds?: number[] | null;
  idempotencyKey?: string | null;
}

export interface CreditPaymentResultDto {
  paymentId?: number | string | null;
  customerId?: number | string | null;
  amountUSD?: number | string | null;
  amountBsS?: number | string | null;
  paymentRate?: number | string | null;
  fxDifferenceBsS?: number | string | null;
  receivedAtUtc?: string | null;
  paymentMethodId?: number | string | null;
  referenceNumber?: string | null;
  isReplay?: boolean | null;
}

export interface CreditStatementDto {
  profile?: {
    customerId?: number | string | null;
    customerName?: string | null;
    creditLimitUSD?: number | string | null;
    currentDebtUSD?: number | string | null;
    availableCreditUSD?: number | string | null;
    utilizationPercent?: number | string | null;
    paymentTermDays?: number | string | null;
    creditGraceDays?: number | string | null;
    overdueUSD?: number | string | null;
    overdueCount?: number | string | null;
  } | null;
  todayRate?: number | string | null;
  currentDebtTodayBsS?: number | string | null;
  receivables?: Array<CreditReceivableItemDto> | null;
  payments?: Array<{
    paymentId?: number | string | null;
    amountUSD?: number | string | null;
    amountBsS?: number | string | null;
    paymentRate?: number | string | null;
    fxDifferenceBsS?: number | string | null;
    receivedAtUtc?: string | null;
    paymentMethodName?: string | null;
    referenceNumber?: string | null;
  }> | null;
}

export interface OnlineSaleSummaryDto {
  id: number | string;
  status?: string | null;
  totalUSD?: number | string | null;
}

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
  supplierPrices: '/api/supplier-prices',
  products: '/api/products',
  salesHistory: '/api/sales/history',
  salesAudit: '/api/audit/sales',
  pricingPolicies: '/api/settings/pricing-policies',
  currentBusinessDay: '/api/shifts/current-business-day',
  supplierInvoiceMatchPreview: '/api/supplier-invoices/match-preview',
  customers: '/api/sales/customers',
  creditReceivables: '/api/sales/credit-receivables',
  creditDebts: '/api/sales/credit-debts',
  creditPayments: '/api/sales/credit-payments',
  salesStart: '/api/sales/start',
} as const;
