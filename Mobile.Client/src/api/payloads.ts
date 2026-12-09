/**
 * Payload contracts of the sync protocol. They travel inside JsonElement (SyncPushItem.Payload),
 * so OpenAPI cannot describe them; this file mirrors the backend readers:
 * - Backend.API/Services/Sync/CatalogSyncPayload.cs (Product / ProductPriceVersion)
 * - Backend.API/Services/Sync/SaleSyncPayload.cs (Sale)
 * Field names follow the server's case-insensitive reader; the mobile client emits camelCase.
 */

export interface ProductPricePayload {
  versionSyncId: string;
  versionNumber: number;
  priceUsd: number;
  priceRetailUsd: number;
  priceWholesaleUsd: number;
  profitMarginRetail: number;
  profitMarginWholesale: number;
  roundingRuleUsd: number | null;
  roundingRuleCashBs: number | null;
  source: 'Manual' | 'SupplierInvoice' | 'BulkImport' | 'PriceList';
  sourceRefSyncId: string | null;
  batchSyncId: string | null;
  effectiveAtUtc: string;
  createdAtUtc: string;
}

export interface ProductPayload {
  localId: number;
  sku: string;
  name: string;
  description: string;
  isActive: boolean;
  isDeleted: boolean;
  isFractional: boolean;
  unitOfMeasure: string;
  hasWholesale: boolean;
  minWholesaleQuantity: number;
  isCashAdvance: false;
  isGroupHeader: boolean;
  isStockShared: boolean;
  hasIndependentPricing: boolean;
  parentProductSyncId: string | null;
  conversionFactor: number;
  groupKey: string | null;
  lowStockThreshold: number;
  categorySyncIds: string[] | null;
  updatedAtUtc: string;
  prices: ProductPricePayload | null;
}

export interface ProductPriceVersionPayload extends ProductPricePayload {
  productSyncId: string;
  hasWholesale: boolean;
  minWholesaleQuantity: number;
}

export interface SaleItemPayload {
  productSyncId: string;
  productName: string;
  quantity: number;
  unitPrice: number;
  subtotal: number;
  unitPriceBsS: number;
  subtotalBsS: number;
  unitCostUsd: null;
  unitCostLocal: null;
  /** Enum name, not the numeric value: SaleSyncPayload reads a string. */
  roundingRuleCashBs: string | null;
  isCustomPrice: boolean;
  /** 06-B (A): obligatorio si isCustomPrice=false; null en precio manual. */
  priceVersionSyncId: string | null;
}

export interface SalePaymentPayload {
  paymentMethodName: string;
  amount: number;
  amountBsS: number;
  exchangeRate: number;
  referenceNumber: string | null;
  currencyCode: string;
  originalAmount: number;
}

export interface SaleMovementPayload {
  syncId: string;
  productSyncId: string;
  quantityChange: number;
  reason: string;
  movementDate: string;
}

export interface SalePayload {
  saleSyncId: string;
  occurredAt: string;
  businessDay: string;
  customerSyncId: null;
  customerName: null;
  customerCedula: null;
  priceListType: 'Retail' | 'Wholesale';
  saleType: 'Merchandise';
  appliedRate: number;
  subtotal: number;
  totalUsd: number;
  totalBsS: number;
  subtotalBsS: number;
  roundingAdjustment: number;
  finalPaidAmountBsS: number;
  primaryCurrencyCode: 'USD';
  secondaryCurrencyCode: 'VES';
  monetaryMode: 'Dual';
  appliedRateSource: 'Bcv';
  items: SaleItemPayload[];
  payments: SalePaymentPayload[];
  movements: SaleMovementPayload[];
}

/** Pull-side product journal (ProductSyncHandler.BuildProductJournalPayload). */
export interface ProductJournalPayload {
  sku: string;
  name: string;
  description: string;
  isActive: boolean;
  isDeleted: boolean;
  isFractional: boolean;
  unitOfMeasure: string;
  hasWholesale: boolean;
  minWholesaleQuantity: number;
  isCashAdvance: boolean;
  isGroupHeader: boolean;
  isStockShared: boolean;
  hasIndependentPricing: boolean;
  parentProductSyncId: string | null;
  conversionFactor: number;
  groupKey: string | null;
  lowStockThreshold: number;
  categorySyncIds: string[] | null;
  updatedAtUtc: string;
  prices: ProductPricePayload | null;
}

export interface ProductMergePayload {
  localSyncId: string;
  globalSyncId: string;
  sku: string | null;
  localId: number | null;
}

export interface PriceVersionJournalPayload extends ProductPricePayload {
  productSyncId: string;
  hasWholesale: boolean;
  minWholesaleQuantity: number;
}

export interface SettingJournalPayload {
  key: string;
  value: string;
}

export interface ExchangeRateJournalPayload {
  rate: number;
  date: string;
  effectiveAtUtc: string;
  createdAtUtc: string;
  source: string;
}

export interface SaleBusinessDayCorrectedPayload {
  saleSyncId: string;
  declaredBusinessDay?: string | null;
  businessDay: string;
}

export const SYNC_ENTITY_TYPES = {
  product: 'Product',
  productMerge: 'ProductMerge',
  productPriceVersion: 'ProductPriceVersion',
  category: 'Category',
  systemSetting: 'SystemSetting',
  exchangeRate: 'ExchangeRate',
  sale: 'Sale',
  saleBusinessDayCorrected: 'SaleBusinessDayCorrected',
} as const;

export const SYNC_OPERATIONS = {
  upsert: 'Upsert',
  append: 'Append',
  delete: 'Delete',
} as const;
