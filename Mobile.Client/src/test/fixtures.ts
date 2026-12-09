import type { SyncSnapshotCategoryDto, SyncSnapshotDto, SyncSnapshotProductDto } from '../api/types';
import type { RandomBytes } from '../domain/uuid';

export function deterministicRandom(seed = 1): RandomBytes {
  let counter = seed;
  return (length: number) => {
    const bytes = new Uint8Array(length);
    for (let index = 0; index < length; index += 1) {
      counter = (counter * 1103515245 + 12345) & 0x7fffffff;
      bytes[index] = counter & 0xff;
    }
    return bytes;
  };
}

export function fixedClock(iso: string): { now: () => Date; set: (next: string) => void } {
  let current = new Date(iso);
  return {
    now: () => current,
    set: (next: string) => {
      current = new Date(next);
    },
  };
}

export const RATE_SYNC_ID = '01932d8e-7a10-7cc4-9d2f-1c1a44f2d001';
export const CATEGORY_BEVERAGES = '01932d8e-7a10-7cc4-9d2f-1c1a44f2c001';
export const CATEGORY_JUICES = '01932d8e-7a10-7cc4-9d2f-1c1a44f2c002';
export const PRODUCT_A_SYNC_ID = '01932d8e-7a10-7cc4-9d2f-1c1a44f2b001';
export const PRODUCT_B_SYNC_ID = '01932d8e-7a10-7cc4-9d2f-1c1a44f2b002';
export const PRODUCT_A_VERSION = '01932d8e-7a10-7cc4-9d2f-1c1a44f2b101';
export const PRODUCT_B_VERSION = '01932d8e-7a10-7cc4-9d2f-1c1a44f2b102';

export function snapshotFixture(): SyncSnapshotDto {
  const categories: SyncSnapshotCategoryDto[] = [
    { syncId: CATEGORY_BEVERAGES, name: 'Bebidas', normalizedName: 'BEBIDAS' },
    {
      syncId: CATEGORY_JUICES,
      name: 'Jugos',
      normalizedName: 'JUGOS',
      parentCategorySyncId: CATEGORY_BEVERAGES,
    },
  ];
  const products: SyncSnapshotProductDto[] = [
    {
      syncId: PRODUCT_A_SYNC_ID,
      sku: 'A-001',
      name: 'Harina',
      description: 'Harina de maíz',
      isActive: true,
      isFractional: false,
      hasWholesale: true,
      isCashAdvance: false,
      isGroupHeader: false,
      isStockShared: false,
      hasIndependentPricing: false,
      unitOfMeasure: 'Und',
      minWholesaleQuantity: 6,
      conversionFactor: 1,
      stockQuantity: 10,
      reservedQuantity: 0,
      lowStockThreshold: 2,
      priceUsd: 10,
      priceRetailUsd: 10,
      priceWholesaleUsd: 8.5,
      priceBsS: 365,
      roundingRuleUsd: 0,
      roundingRuleCashBs: 0,
      categorySyncIds: [CATEGORY_BEVERAGES],
      activePriceVersion: {
        syncId: PRODUCT_A_VERSION,
        versionNumber: 1,
        priceUsd: 10,
        priceRetailUsd: 10,
        priceWholesaleUsd: 8.5,
        profitMarginRetail: 30,
        profitMarginWholesale: 25,
        roundingRuleUsd: 0,
        roundingRuleCashBs: 0,
        source: 'Manual',
        effectiveAtUtc: '2026-12-01T00:00:00Z',
        createdAtUtc: '2026-12-01T00:00:00Z',
      },
      createdAtUtc: '2026-12-01T00:00:00Z',
      updatedAtUtc: '2026-12-01T00:00:00Z',
    },
    {
      syncId: PRODUCT_B_SYNC_ID,
      sku: 'B-002',
      name: 'Azúcar',
      description: '',
      isActive: true,
      isFractional: true,
      hasWholesale: false,
      isCashAdvance: false,
      isGroupHeader: false,
      isStockShared: false,
      hasIndependentPricing: false,
      unitOfMeasure: 'Kg',
      minWholesaleQuantity: 6,
      conversionFactor: 1,
      stockQuantity: 5,
      reservedQuantity: 0,
      lowStockThreshold: 1,
      priceUsd: 2.5,
      priceRetailUsd: 2.5,
      priceWholesaleUsd: 2.5,
      priceBsS: 91.25,
      roundingRuleUsd: 0,
      roundingRuleCashBs: 0,
      categorySyncIds: [CATEGORY_JUICES],
      activePriceVersion: {
        syncId: PRODUCT_B_VERSION,
        versionNumber: 2,
        priceUsd: 2.5,
        priceRetailUsd: 2.5,
        priceWholesaleUsd: 2.5,
        profitMarginRetail: 20,
        profitMarginWholesale: 20,
        roundingRuleUsd: 0,
        roundingRuleCashBs: 0,
        source: 'Manual',
        effectiveAtUtc: '2026-12-02T00:00:00Z',
        createdAtUtc: '2026-12-02T00:00:00Z',
      },
      createdAtUtc: '2026-12-02T00:00:00Z',
      updatedAtUtc: '2026-12-02T00:00:00Z',
    },
  ];
  return {
    snapshotVersion: '1',
    serverSequence: 42,
    page: 1,
    pageSize: 500,
    totalProducts: products.length,
    totalCategories: categories.length,
    hasMore: false,
    checksum: '',
    settings: {
      'Inventory.AllowNegativeStock': 'true',
      'Invoicing.Enabled': 'false',
      'Pricing.DefaultCashBsRoundingRule': '0',
      'Pricing.DefaultEnforceMinimumMarginFloor': 'true',
    },
    exchangeRate: {
      syncId: RATE_SYNC_ID,
      rate: 36.5,
      date: '2026-12-09',
      effectiveAtUtc: '2026-12-09T00:00:00Z',
      createdAtUtc: '2026-12-09T00:00:00Z',
      source: 'Bcv',
    },
    products,
    categories,
  };
}

export function snapshotData() {
  const fixture = snapshotFixture();
  return {
    products: fixture.products ?? [],
    categories: fixture.categories ?? [],
    settings: fixture.settings ?? {},
    exchangeRate: fixture.exchangeRate ?? null,
    serverSequence: Number(fixture.serverSequence ?? 0),
    snapshotVersion: fixture.snapshotVersion ?? '1',
    checksum: fixture.checksum ?? 'fixture',
  };
}
