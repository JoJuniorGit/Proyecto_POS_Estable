import type {
  SyncChange,
  SyncSnapshotCategoryDto,
  SyncSnapshotExchangeRateDto,
  SyncSnapshotProductDto,
  SyncSnapshotPriceVersionDto,
} from '../api/types';
import {
  SYNC_ENTITY_TYPES,
  type ExchangeRateJournalPayload,
  type PriceVersionJournalPayload,
  type ProductJournalPayload,
  type ProductMergePayload,
  type SaleBusinessDayCorrectedPayload,
  type SettingJournalPayload,
} from '../api/payloads';
import { D, decimalText, effectivePriceBsS, formatUsd, toBsS, toBsSCeiling } from '../domain/money';
import { normalizeSku } from '../domain/uuid';
import type { RandomBytes } from '../domain/uuid';
import { uuidV7 } from '../domain/uuid';
import { Mutex, type SqliteDriver } from './driver';
import { SCHEMA_SQL } from './schema';

export interface Product {
  localId: number;
  syncId: string;
  sku: string;
  name: string;
  description: string;
  isActive: boolean;
  isDeleted: boolean;
  isFractional: boolean;
  hasWholesale: boolean;
  isCashAdvance: boolean;
  isGroupHeader: boolean;
  isStockShared: boolean;
  hasIndependentPricing: boolean;
  unitOfMeasure: string;
  minWholesaleQuantity: string;
  conversionFactor: string;
  groupKey: string | null;
  parentSyncId: string | null;
  stockQuantity: string;
  reservedQuantity: string;
  lowStockThreshold: string;
  priceUsd: string;
  priceRetailUsd: string;
  priceWholesaleUsd: string;
  priceBsS: string;
  profitMarginRetail: string;
  profitMarginWholesale: string;
  roundingRuleUsd: number | null;
  roundingRuleCashBs: number | null;
  activePriceVersionSyncId: string | null;
  activePriceVersionNumber: number | null;
  activeEffectiveAtUtc: string | null;
  activeCreatedAtUtc: string | null;
  createdAtUtc: string;
  updatedAtUtc: string | null;
  categoryIds: number[];
  categoryNames: string[];
}

export interface Category {
  id: number;
  syncId: string;
  name: string;
  normalizedName: string;
  parentSyncId: string | null;
}

export interface PaymentMethod {
  id: number;
  name: string;
  isCash: boolean;
  isActive: boolean;
  requiresReference: boolean;
  currency: string | null;
  displayOrder: number;
}

export interface OutboxItem {
  clientChangeId: string;
  entityType: string;
  entitySyncId: string;
  operation: string;
  payloadJson: string;
  baseSequence: number | null;
  createdAtUtc: string;
  status: string;
  attempts: number;
  lastError: string | null;
  nextAttemptAtUtc: string | null;
  acknowledgedAtUtc: string | null;
}

export interface SnapshotState {
  hasSnapshot: boolean;
  cursor: number;
  snapshotVersion: string | null;
  checksum: string | null;
  lastSyncedAtUtc: string | null;
  lastError: string | null;
}

export interface SnapshotData {
  products: SyncSnapshotProductDto[];
  categories: SyncSnapshotCategoryDto[];
  settings: Record<string, string>;
  exchangeRate: SyncSnapshotExchangeRateDto | null;
  serverSequence: number;
  snapshotVersion: string;
  checksum: string;
}

export interface LocalProductInput {
  sku: string;
  name: string;
  description: string;
  isActive: boolean;
  isFractional: boolean;
  unitOfMeasure: string;
  hasWholesale: boolean;
  minWholesaleQuantity: string;
  conversionFactor: string;
  groupKey: string | null;
  parentSyncId: string | null;
  lowStockThreshold: string;
  priceRetailUsd: string;
  priceWholesaleUsd: string;
  profitMarginRetail: string;
  profitMarginWholesale: string;
  roundingRuleUsd: number | null;
  roundingRuleCashBs: number | null;
}

export interface OfflineSaleItemRecord {
  productLocalId: number;
  productSyncId: string;
  productName: string;
  quantity: string;
  unitPrice: string;
  subtotal: string;
  unitPriceBsS: string;
  subtotalBsS: string;
  unitCostUsd: string | null;
  unitCostLocal: string | null;
  roundingRuleCashBs: number | null;
  isCustomPrice: boolean;
}

export interface OfflineSalePaymentRecord {
  paymentMethodName: string;
  amount: string;
  amountBsS: string;
  exchangeRate: string;
  referenceNumber: string | null;
  currencyCode: string;
  originalAmount: string | null;
}

export interface OfflineStockMovementRecord {
  syncId: string;
  productSyncId: string;
  quantityChange: string;
  reason: string;
  movementDateUtc: string;
}

export interface OfflineSaleRecord {
  syncId: string;
  occurredAtUtc: string;
  businessDay: string;
  priceListType: string;
  saleType: string;
  appliedRate: string;
  subtotal: string;
  totalUsd: string;
  totalBsS: string;
  subtotalBsS: string;
  roundingAdjustment: string;
  finalPaidAmountBsS: string;
  primaryCurrencyCode: string;
  secondaryCurrencyCode: string;
  monetaryMode: string;
  appliedRateSource: string;
  cashierId: number | null;
  customerName: string | null;
  customerCedula: string | null;
  customerSyncId: string | null;
  items: OfflineSaleItemRecord[];
  payments: OfflineSalePaymentRecord[];
  movements: OfflineStockMovementRecord[];
  outbox: { clientChangeId: string; payloadJson: string };
}

export interface LocalSaleSummary {
  localId: number;
  syncId: string;
  status: string;
  occurredAtUtc: string;
  businessDay: string;
  priceListType: string;
  appliedRate: string;
  subtotal: string;
  totalUsd: string;
  totalBsS: string;
  subtotalBsS: string;
  finalPaidAmountBsS: string;
  invoiceNumber: number | null;
  conflictReason: string | null;
  cashierId: number | null;
  customerName: string | null;
  customerCedula: string | null;
  confirmedAtUtc: string | null;
}

export interface LocalSaleDetail extends LocalSaleSummary {
  items: OfflineSaleItemRecord[];
  payments: OfflineSalePaymentRecord[];
}

export interface SyncStatus {
  hasSnapshot: boolean;
  cursor: number;
  lastSyncedAtUtc: string | null;
  lastError: string | null;
  pendingChanges: number;
  failedChanges: number;
  pendingSales: number;
  quarantinedSales: number;
  mergeNotices: number;
}

export interface MergeNotice {
  id: number;
  localSyncId: string;
  globalSyncId: string;
  sku: string | null;
  createdAtUtc: string;
}

export type DocumentKind = 'invoice' | 'price_list';
export type DocumentStatus = 'pending' | 'uploading' | 'preview' | 'staged' | 'confirmed' | 'applied' | 'error';

export interface DocumentUpload {
  id: number;
  syncId: string;
  kind: DocumentKind;
  fileName: string;
  mimeType: string;
  sizeBytes: number;
  localUri: string;
  status: DocumentStatus;
  supplierId: number | null;
  supplierName: string | null;
  batchId: string | null;
  previewJson: string | null;
  hubRef: string | null;
  error: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
}

export interface DocumentUploadInput {
  kind: DocumentKind;
  fileName: string;
  mimeType: string;
  sizeBytes: number;
  localUri: string;
  supplierId?: number | null;
  supplierName?: string | null;
}

type Row = Record<string, unknown>;

interface PriceVersionInput {
  syncId?: string;
  versionSyncId?: string;
  versionNumber?: number | string;
  priceUsd?: number | string;
  priceRetailUsd?: number | string;
  priceWholesaleUsd?: number | string;
  profitMarginRetail?: number | string;
  profitMarginWholesale?: number | string;
  roundingRuleUsd?: number | null;
  roundingRuleCashBs?: number | null;
  source?: string;
  sourceRefSyncId?: string | null;
  batchSyncId?: string | null;
  effectiveAtUtc?: string;
  createdAtUtc?: string;
  createdBy?: number | string | null;
  productSyncId?: string;
  hasWholesale?: boolean;
  minWholesaleQuantity?: number;
}

type PriceValuesInput = PriceVersionInput & {
  hasWholesale?: boolean;
  minWholesaleQuantity?: number;
};

const PLACEHOLDERS_34 = Array.from({ length: 34 }, () => '?').join(',');

const nowIso = (): string => new Date().toISOString();
const text = (value: unknown): string => (value === null || value === undefined ? '' : String(value));
const nullableText = (value: unknown): string | null =>
  value === null || value === undefined || value === '' ? null : String(value);
const numOrNull = (value: unknown): number | null =>
  value === null || value === undefined || value === '' ? null : Number(value);
const bool = (value: unknown): boolean => Number(value) === 1;
const toInt = (value: unknown): number => Number(value);

export class LocalStore {
  private readonly gate = new Mutex();

  constructor(
    private readonly driver: SqliteDriver,
    private readonly random: RandomBytes,
    private readonly clock: () => Date = () => new Date(),
  ) {}

  async initialize(): Promise<void> {
    await this.driver.exec(SCHEMA_SQL);
    // 06-E: un upload interrumpido por un cierre de la app vuelve a la cola; no queda
    // atascado en 'uploading' sin acción de reintento.
    await this.driver.run("UPDATE document_uploads SET status = 'pending' WHERE status = 'uploading'");
  }

  // ── Meta / sync state ───────────────────────────────────────────────────────────────────────

  async getMeta(key: string): Promise<string | null> {
    const row = await this.driver.first<{ value: string }>('SELECT value FROM meta WHERE key = ?', [key]);
    return row?.value ?? null;
  }

  async setMeta(key: string, value: string | null): Promise<void> {
    await this.gate.run(async () => {
      if (value === null) {
        await this.driver.run('DELETE FROM meta WHERE key = ?', [key]);
        return;
      }
      await this.driver.run(
        'INSERT INTO meta (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value',
        [key, value],
      );
    });
  }

  async getSnapshotState(): Promise<SnapshotState> {
    const rows = await this.driver.all<{ key: string; value: string }>('SELECT key, value FROM meta');
    const values = new Map(rows.map((row) => [row.key, row.value]));
    return {
      hasSnapshot: values.get('snapshot_complete') === '1',
      cursor: Number(values.get('last_pulled_sequence') ?? 0),
      snapshotVersion: values.get('snapshot_version') ?? null,
      checksum: values.get('snapshot_checksum') ?? null,
      lastSyncedAtUtc: values.get('last_sync_utc') ?? null,
      lastError: values.get('last_sync_error') ?? null,
    };
  }

  async setPullCursor(sequence: number, syncedAtUtc: string): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run(
        'INSERT INTO meta (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value',
        ['last_pulled_sequence', String(sequence)],
      );
      await this.driver.run(
        'INSERT INTO meta (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value',
        ['last_sync_utc', syncedAtUtc],
      );
    });
  }

  async setSyncError(error: string | null): Promise<void> {
    await this.setMeta('last_sync_error', error);
  }

  async requestSnapshotRefresh(): Promise<void> {
    await this.setMeta('snapshot_complete', '0');
  }

  async getLastKnownBusinessDay(): Promise<string | null> {
    return this.getMeta('last_business_day');
  }

  async setLastKnownBusinessDay(businessDay: string): Promise<void> {
    const current = await this.getLastKnownBusinessDay();
    if (current && current >= businessDay) return;
    await this.setMeta('last_business_day', businessDay);
  }

  async getSetting(key: string): Promise<string | null> {
    const row = await this.driver.first<{ value: string }>('SELECT value FROM settings WHERE key = ?', [key]);
    return row?.value ?? null;
  }

  async getCurrentRate(): Promise<string> {
    const row = await this.driver.first<{ rate: string }>(
      'SELECT rate FROM exchange_rates ORDER BY effective_at_utc DESC, created_at_utc DESC LIMIT 1',
    );
    return row?.rate ?? '0';
  }

  async getSyncStatus(): Promise<SyncStatus> {
    const state = await this.getSnapshotState();
    const pending = await this.driver.first<{ count: number }>(
      "SELECT COUNT(*) AS count FROM outbox WHERE status = 'pending'",
    );
    const failed = await this.driver.first<{ count: number }>(
      "SELECT COUNT(*) AS count FROM outbox WHERE status IN ('conflict','rejected')",
    );
    const pendingSales = await this.driver.first<{ count: number }>(
      "SELECT COUNT(*) AS count FROM local_sales WHERE status = 'pending'",
    );
    const quarantined = await this.driver.first<{ count: number }>(
      "SELECT COUNT(*) AS count FROM local_sales WHERE status = 'quarantined'",
    );
    const notices = await this.driver.first<{ count: number }>(
      'SELECT COUNT(*) AS count FROM merge_notices WHERE acknowledged = 0',
    );
    return {
      hasSnapshot: state.hasSnapshot,
      cursor: state.cursor,
      lastSyncedAtUtc: state.lastSyncedAtUtc,
      lastError: state.lastError,
      pendingChanges: Number(pending?.count ?? 0),
      failedChanges: Number(failed?.count ?? 0),
      pendingSales: Number(pendingSales?.count ?? 0),
      quarantinedSales: Number(quarantined?.count ?? 0),
      mergeNotices: Number(notices?.count ?? 0),
    };
  }

  // ── Snapshot ────────────────────────────────────────────────────────────────────────────────

  async applySnapshot(snapshot: SnapshotData): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.exec('BEGIN IMMEDIATE');
      try {
        await this.driver.exec(
          'DELETE FROM product_categories; DELETE FROM products; DELETE FROM price_versions; DELETE FROM categories; DELETE FROM settings; DELETE FROM exchange_rates;',
        );

        const categoryIds = new Map<string, number>();
        for (const category of snapshot.categories) {
          if (!category.syncId) continue;
          await this.driver.run(
            'INSERT INTO categories (sync_id, name, normalized_name, parent_sync_id) VALUES (?, ?, ?, ?)',
            [category.syncId, category.name ?? '', category.normalizedName ?? '', category.parentCategorySyncId ?? null],
          );
          const id = await this.lastInsertId();
          categoryIds.set(category.syncId, id);
        }

        const productIds = new Map<string, number>();
        for (const product of snapshot.products) {
          const id = await this.insertSnapshotProduct(product);
          if (product.syncId) productIds.set(product.syncId, id);
        }

        for (const product of snapshot.products) {
          if (!product.syncId) continue;
          const productId = productIds.get(product.syncId);
          if (!productId) continue;
          for (const categorySyncId of product.categorySyncIds ?? []) {
            const categoryId = categoryIds.get(categorySyncId);
            if (categoryId) {
              await this.driver.run(
                'INSERT OR IGNORE INTO product_categories (product_id, category_id) VALUES (?, ?)',
                [productId, categoryId],
              );
            }
          }
        }

        for (const [key, value] of Object.entries(snapshot.settings ?? {})) {
          await this.driver.run(
            'INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value',
            [key, value],
          );
        }

        if (snapshot.exchangeRate) {
          await this.insertExchangeRate(snapshot.exchangeRate);
        }

        const meta: Array<[string, string]> = [
          ['snapshot_complete', '1'],
          ['snapshot_version', snapshot.snapshotVersion],
          ['snapshot_checksum', snapshot.checksum],
          ['last_pulled_sequence', String(snapshot.serverSequence)],
          ['last_sync_utc', this.clock().toISOString()],
        ];
        for (const [key, value] of meta) {
          await this.driver.run(
            'INSERT INTO meta (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value',
            [key, value],
          );
        }
        await this.driver.run("DELETE FROM meta WHERE key = 'last_sync_error'");

        await this.driver.exec('COMMIT');
      } catch (error) {
        await this.driver.exec('ROLLBACK');
        throw error;
      }
    });
  }

  private async insertSnapshotProduct(product: SyncSnapshotProductDto): Promise<number> {
    const active = product.activePriceVersion ?? null;
    await this.driver.run(
      `INSERT INTO products (
        sync_id, sku, name, description, is_active, is_deleted, is_fractional, has_wholesale,
        is_cash_advance, is_group_header, is_stock_shared, has_independent_pricing,
        unit_of_measure, min_wholesale_quantity, conversion_factor, group_key, parent_sync_id,
        stock_quantity, reserved_quantity, low_stock_threshold, price_usd, price_retail_usd,
        price_wholesale_usd, price_bs_s, profit_margin_retail, profit_margin_wholesale,
        rounding_rule_usd, rounding_rule_cash_bs, active_price_version_sync_id,
        active_price_version_number, active_effective_at_utc, active_created_at_utc,
        created_at_utc, updated_at_utc
      ) VALUES (${PLACEHOLDERS_34})`,
      [
        product.syncId ?? '',
        product.sku ?? '',
        product.name ?? '',
        product.description ?? '',
        product.isActive ? 1 : 0,
        0,
        product.isFractional ? 1 : 0,
        product.hasWholesale ? 1 : 0,
        product.isCashAdvance ? 1 : 0,
        product.isGroupHeader ? 1 : 0,
        product.isStockShared ? 1 : 0,
        product.hasIndependentPricing ? 1 : 0,
        product.unitOfMeasure ?? 'Und',
        text(product.minWholesaleQuantity),
        text(product.conversionFactor),
        product.groupKey ?? null,
        product.parentProductSyncId ?? null,
        text(product.stockQuantity),
        text(product.reservedQuantity),
        text(product.lowStockThreshold),
        text(product.priceUsd),
        text(product.priceRetailUsd),
        text(product.priceWholesaleUsd),
        text(product.priceBsS),
        text(active?.profitMarginRetail ?? 0),
        text(active?.profitMarginWholesale ?? 0),
        product.roundingRuleUsd ?? null,
        product.roundingRuleCashBs ?? null,
        active?.syncId ?? null,
        active?.versionNumber ?? null,
        active?.effectiveAtUtc ?? null,
        active?.createdAtUtc ?? null,
        product.createdAtUtc ?? '',
        product.updatedAtUtc ?? null,
      ],
    );
    const id = await this.lastInsertId();
    if (active) {
      await this.insertPriceVersionRow(product.syncId ?? '', active, true);
    }
    return id;
  }

  private async insertPriceVersionRow(
    productSyncId: string,
    version: PriceVersionInput,
    isActive: boolean,
  ): Promise<void> {
    const syncId = version.versionSyncId ?? version.syncId;
    if (!syncId) return;
    await this.driver.run(
      `INSERT INTO price_versions (
        sync_id, product_sync_id, version_number, price_usd, price_retail_usd, price_wholesale_usd,
        profit_margin_retail, profit_margin_wholesale, rounding_rule_usd, rounding_rule_cash_bs,
        source, source_ref_sync_id, batch_sync_id, effective_at_utc, created_at_utc, created_by, is_active
      ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
      ON CONFLICT(sync_id) DO NOTHING`,
      [
        syncId,
        productSyncId,
        version.versionNumber ?? 0,
        text(version.priceUsd),
        text(version.priceRetailUsd),
        text(version.priceWholesaleUsd),
        text(version.profitMarginRetail),
        text(version.profitMarginWholesale),
        version.roundingRuleUsd ?? null,
        version.roundingRuleCashBs ?? null,
        version.source ?? 'Manual',
        version.sourceRefSyncId ?? null,
        version.batchSyncId ?? null,
        version.effectiveAtUtc ?? nowIso(),
        version.createdAtUtc ?? nowIso(),
        version.createdBy ?? null,
        isActive ? 1 : 0,
      ],
    );
  }

  private async insertExchangeRate(rate: SyncSnapshotExchangeRateDto): Promise<void> {
    await this.driver.run(
      `INSERT INTO exchange_rates (sync_id, rate, date, effective_at_utc, created_at_utc, source)
       VALUES (?,?,?,?,?,?) ON CONFLICT(sync_id) DO NOTHING`,
      [
        rate.syncId ?? '',
        text(rate.rate),
        rate.date ?? '',
        rate.effectiveAtUtc ?? '',
        rate.createdAtUtc ?? '',
        rate.source ?? '',
      ],
    );
  }

  // ── Catalog reads ───────────────────────────────────────────────────────────────────────────

  async getCategories(): Promise<Category[]> {
    const rows = await this.driver.all<Row>('SELECT * FROM categories ORDER BY name COLLATE NOCASE');
    return rows.map((row) => ({
      id: toInt(row.id),
      syncId: text(row.sync_id),
      name: text(row.name),
      normalizedName: text(row.normalized_name),
      parentSyncId: nullableText(row.parent_sync_id),
    }));
  }

  async searchProducts(options: {
    search?: string;
    categoryId?: number | null;
    includeInactive?: boolean;
    limit?: number;
  } = {}): Promise<Product[]> {
    const clauses = ['p.is_deleted = 0'];
    const params: Array<string | number> = [];
    if (!options.includeInactive) clauses.push('p.is_active = 1');
    if (options.search?.trim()) {
      const term = `%${options.search.trim()}%`;
      clauses.push('(p.name LIKE ? COLLATE NOCASE OR p.sku LIKE ? COLLATE NOCASE OR p.description LIKE ? COLLATE NOCASE)');
      params.push(term, term, term);
    }
    if (options.categoryId) {
      clauses.push('EXISTS (SELECT 1 FROM product_categories pc WHERE pc.product_id = p.id AND pc.category_id = ?)');
      params.push(options.categoryId);
    }
    const limit = Math.min(Math.max(options.limit ?? 200, 1), 1000);
    const rows = await this.driver.all<Row>(
      `SELECT p.* FROM products p WHERE ${clauses.join(' AND ')} ORDER BY p.name COLLATE NOCASE LIMIT ${limit}`,
      params,
    );
    return this.mapProducts(rows);
  }

  async getProduct(localId: number): Promise<Product | null> {
    const rows = await this.driver.all<Row>('SELECT p.* FROM products p WHERE p.id = ?', [localId]);
    const products = await this.mapProducts(rows);
    return products[0] ?? null;
  }

  async getProductBySyncId(syncId: string): Promise<Product | null> {
    const rows = await this.driver.all<Row>('SELECT p.* FROM products p WHERE p.sync_id = ?', [syncId]);
    const products = await this.mapProducts(rows);
    return products[0] ?? null;
  }

  async getVariants(parentSyncId: string): Promise<Product[]> {
    const rows = await this.driver.all<Row>(
      'SELECT p.* FROM products p WHERE p.parent_sync_id = ? AND p.is_deleted = 0 ORDER BY p.name COLLATE NOCASE',
      [parentSyncId],
    );
    return this.mapProducts(rows);
  }

  private async mapProducts(rows: Row[]): Promise<Product[]> {
    if (rows.length === 0) return [];
    const ids = rows.map((row) => toInt(row.id));
    const links = await this.driver.all<Row>(
      `SELECT pc.product_id, c.id, c.name FROM product_categories pc
       JOIN categories c ON c.id = pc.category_id
       WHERE pc.product_id IN (${ids.map(() => '?').join(',')})`,
      ids,
    );
    const byProduct = new Map<number, { ids: number[]; names: string[] }>();
    for (const link of links) {
      const productId = toInt(link.product_id);
      const entry = byProduct.get(productId) ?? { ids: [], names: [] };
      entry.ids.push(toInt(link.id));
      entry.names.push(text(link.name));
      byProduct.set(productId, entry);
    }

    return rows.map((row) => {
      const id = toInt(row.id);
      const categories = byProduct.get(id) ?? { ids: [], names: [] };
      return {
        localId: id,
        syncId: text(row.sync_id),
        sku: text(row.sku),
        name: text(row.name),
        description: text(row.description),
        isActive: bool(row.is_active),
        isDeleted: bool(row.is_deleted),
        isFractional: bool(row.is_fractional),
        hasWholesale: bool(row.has_wholesale),
        isCashAdvance: bool(row.is_cash_advance),
        isGroupHeader: bool(row.is_group_header),
        isStockShared: bool(row.is_stock_shared),
        hasIndependentPricing: bool(row.has_independent_pricing),
        unitOfMeasure: text(row.unit_of_measure),
        minWholesaleQuantity: text(row.min_wholesale_quantity),
        conversionFactor: text(row.conversion_factor),
        groupKey: nullableText(row.group_key),
        parentSyncId: nullableText(row.parent_sync_id),
        stockQuantity: text(row.stock_quantity),
        reservedQuantity: text(row.reserved_quantity),
        lowStockThreshold: text(row.low_stock_threshold),
        priceUsd: text(row.price_usd),
        priceRetailUsd: text(row.price_retail_usd),
        priceWholesaleUsd: text(row.price_wholesale_usd),
        priceBsS: text(row.price_bs_s),
        profitMarginRetail: text(row.profit_margin_retail),
        profitMarginWholesale: text(row.profit_margin_wholesale),
        roundingRuleUsd: numOrNull(row.rounding_rule_usd),
        roundingRuleCashBs: numOrNull(row.rounding_rule_cash_bs),
        activePriceVersionSyncId: nullableText(row.active_price_version_sync_id),
        activePriceVersionNumber: numOrNull(row.active_price_version_number),
        activeEffectiveAtUtc: nullableText(row.active_effective_at_utc),
        activeCreatedAtUtc: nullableText(row.active_created_at_utc),
        createdAtUtc: text(row.created_at_utc),
        updatedAtUtc: nullableText(row.updated_at_utc),
        categoryIds: categories.ids,
        categoryNames: categories.names,
      };
    });
  }

  async getDefaultCashRule(): Promise<number> {
    const value = await this.getSetting('Pricing.DefaultCashBsRoundingRule');
    const parsed = value ? Number(value) : Number.NaN;
    return Number.isInteger(parsed) ? parsed : 0;
  }

  async getNeverRoundDown(): Promise<boolean> {
    const value = await this.getSetting('Pricing.DefaultEnforceMinimumMarginFloor');
    return value === null ? true : value.toLowerCase() !== 'false';
  }

  async getAllowNegativeStock(): Promise<boolean> {
    const value = await this.getSetting('Inventory.AllowNegativeStock');
    return value !== null && value.toLowerCase() === 'true';
  }

  // ── Outbox ─────────────────────────────────────────────────────────────────────────────────

  async getDueOutbox(limit: number, entityType?: string): Promise<OutboxItem[]> {
    const now = this.clock().toISOString();
    const params: Array<string | number> = [now];
    let sql =
      "SELECT * FROM outbox WHERE status = 'pending' AND (next_attempt_at_utc IS NULL OR next_attempt_at_utc <= ?)";
    if (entityType) {
      sql += ' AND entity_type = ?';
      params.push(entityType);
    }
    sql += ' ORDER BY created_at_utc LIMIT ?';
    params.push(limit);
    const rows = await this.driver.all<Row>(sql, params);
    return rows.map((row) => ({
      clientChangeId: text(row.client_change_id),
      entityType: text(row.entity_type),
      entitySyncId: text(row.entity_sync_id),
      operation: text(row.operation),
      payloadJson: text(row.payload_json),
      baseSequence: numOrNull(row.base_sequence),
      createdAtUtc: text(row.created_at_utc),
      status: text(row.status),
      attempts: toInt(row.attempts),
      lastError: nullableText(row.last_error),
      nextAttemptAtUtc: nullableText(row.next_attempt_at_utc),
      acknowledgedAtUtc: nullableText(row.acknowledged_at_utc),
    }));
  }

  async markOutboxResult(
    clientChangeId: string,
    status: string,
    error: string | null,
    nextAttemptAtUtc: string | null,
    acknowledgedAtUtc: string | null,
  ): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run(
        `UPDATE outbox SET status = ?, last_error = ?, next_attempt_at_utc = ?, acknowledged_at_utc = ?,
         attempts = attempts + 1 WHERE client_change_id = ?`,
        [status, error, nextAttemptAtUtc, acknowledgedAtUtc, clientChangeId],
      );
    });
  }

  private async isOwnChange(clientChangeId: string): Promise<boolean> {
    if (!clientChangeId) return false;
    const row = await this.driver.first<{ found: number }>(
      'SELECT 1 AS found FROM outbox WHERE client_change_id = ? LIMIT 1',
      [clientChangeId],
    );
    return Boolean(row);
  }

  // ── Product writes ─────────────────────────────────────────────────────────────────────────

  async createProduct(input: LocalProductInput, categoryLocalIds: number[]): Promise<Product> {
    const syncId = uuidV7(this.random, this.clock().getTime());
    const versionSyncId = uuidV7(this.random, this.clock().getTime());
    const now = this.clock().toISOString();
    const sku = normalizeSku(input.sku);
    const categorySyncIds = await this.readCategorySyncIds(categoryLocalIds);
    const rate = await this.getCurrentRate();
    const bsS = toBsSCeiling(input.priceRetailUsd, rate).toFixed();

    await this.gate.run(async () => {
      await this.driver.exec('BEGIN IMMEDIATE');
      try {
        const duplicate = await this.driver.first<{ id: number }>(
          'SELECT id FROM products WHERE is_deleted = 0 AND UPPER(REPLACE(sku, \' \', \'\')) = ? LIMIT 1',
          [sku],
        );
        if (duplicate) throw new Error(`El SKU '${sku}' ya existe en el catálogo local.`);

        await this.driver.run(
          `INSERT INTO products (
            sync_id, sku, name, description, is_active, is_deleted, is_fractional, has_wholesale,
            is_cash_advance, is_group_header, is_stock_shared, has_independent_pricing,
            unit_of_measure, min_wholesale_quantity, conversion_factor, group_key, parent_sync_id,
            stock_quantity, reserved_quantity, low_stock_threshold, price_usd, price_retail_usd,
            price_wholesale_usd, price_bs_s, profit_margin_retail, profit_margin_wholesale,
            rounding_rule_usd, rounding_rule_cash_bs, active_price_version_sync_id,
            active_price_version_number, active_effective_at_utc, active_created_at_utc,
            created_at_utc, updated_at_utc
          ) VALUES (${PLACEHOLDERS_34})`,
          [
            syncId,
            sku,
            input.name.trim(),
            input.description.trim(),
            input.isActive ? 1 : 0,
            0,
            input.isFractional ? 1 : 0,
            input.hasWholesale ? 1 : 0,
            0,
            0,
            0,
            0,
            input.unitOfMeasure,
            input.minWholesaleQuantity,
            input.conversionFactor,
            input.groupKey,
            input.parentSyncId,
            0,
            0,
            input.lowStockThreshold,
            input.priceRetailUsd,
            input.priceRetailUsd,
            input.hasWholesale ? input.priceWholesaleUsd : input.priceRetailUsd,
            bsS,
            input.profitMarginRetail,
            input.hasWholesale ? input.profitMarginWholesale : input.profitMarginRetail,
            input.roundingRuleUsd,
            input.roundingRuleCashBs,
            versionSyncId,
            1,
            now,
            now,
            now,
            now,
          ],
        );
        const localId = await this.lastInsertId();
        await this.insertPriceVersionRow(
          syncId,
          {
            syncId: versionSyncId,
            versionSyncId,
            productSyncId: syncId,
            versionNumber: 1,
            priceUsd: Number(input.priceRetailUsd),
            priceRetailUsd: Number(input.priceRetailUsd),
            priceWholesaleUsd: Number(input.hasWholesale ? input.priceWholesaleUsd : input.priceRetailUsd),
            profitMarginRetail: Number(input.profitMarginRetail),
            profitMarginWholesale: Number(
              input.hasWholesale ? input.profitMarginWholesale : input.profitMarginRetail,
            ),
            roundingRuleUsd: input.roundingRuleUsd,
            roundingRuleCashBs: input.roundingRuleCashBs,
            source: 'Manual',
            sourceRefSyncId: null,
            batchSyncId: null,
            effectiveAtUtc: now,
            createdAtUtc: now,
            hasWholesale: input.hasWholesale,
            minWholesaleQuantity: Number(input.minWholesaleQuantity),
          },
          true,
        );
        await this.replaceProductCategories(localId, categorySyncIds);
        await this.enqueueOutbox({
          entityType: SYNC_ENTITY_TYPES.product,
          entitySyncId: syncId,
          operation: 'Upsert',
          payload: {
            localId,
            sku,
            name: input.name.trim(),
            description: input.description.trim(),
            isActive: input.isActive,
            isDeleted: false,
            isFractional: input.isFractional,
            unitOfMeasure: input.unitOfMeasure,
            hasWholesale: input.hasWholesale,
            minWholesaleQuantity: Number(input.minWholesaleQuantity),
            isCashAdvance: false,
            isGroupHeader: false,
            isStockShared: false,
            hasIndependentPricing: false,
            parentProductSyncId: input.parentSyncId,
            conversionFactor: Number(input.conversionFactor),
            groupKey: input.groupKey,
            lowStockThreshold: Number(input.lowStockThreshold),
            categorySyncIds,
            updatedAtUtc: now,
            prices: this.pricePayload(versionSyncId, 1, input, now),
          },
          createdAtUtc: now,
        });
        await this.driver.exec('COMMIT');
      } catch (error) {
        await this.driver.exec('ROLLBACK');
        throw error;
      }
    });

    const created = await this.getProductBySyncId(syncId);
    if (!created) throw new Error('No se pudo leer el producto recién creado.');
    return created;
  }

  async updateProduct(localId: number, input: LocalProductInput, categoryLocalIds: number[]): Promise<Product> {
    const now = this.clock().toISOString();
    const sku = normalizeSku(input.sku);
    const categorySyncIds = await this.readCategorySyncIds(categoryLocalIds);

    await this.gate.run(async () => {
      await this.driver.exec('BEGIN IMMEDIATE');
      try {
        const product = await this.driver.first<Row>('SELECT * FROM products WHERE id = ?', [localId]);
        if (!product) throw new Error(`El producto local #${localId} no existe.`);
        const duplicate = await this.driver.first<{ id: number }>(
          'SELECT id FROM products WHERE id <> ? AND is_deleted = 0 AND UPPER(REPLACE(sku, \' \', \'\')) = ? LIMIT 1',
          [localId, sku],
        );
        if (duplicate) throw new Error(`El SKU '${sku}' ya pertenece a otro producto local.`);

        const wholesale = input.hasWholesale ? input.priceWholesaleUsd : input.priceRetailUsd;
        const wholesaleMargin = input.hasWholesale ? input.profitMarginWholesale : input.profitMarginRetail;
        const active = await this.driver.first<Row>(
          'SELECT * FROM price_versions WHERE product_sync_id = ? AND is_active = 1 LIMIT 1',
          [text(product.sync_id)],
        );
        const priceChanged =
          !active ||
          !D(text(active.price_retail_usd)).eq(input.priceRetailUsd) ||
          !D(text(active.price_wholesale_usd)).eq(wholesale) ||
          !D(text(active.profit_margin_retail)).eq(input.profitMarginRetail) ||
          !D(text(active.profit_margin_wholesale)).eq(wholesaleMargin) ||
          numOrNull(active.rounding_rule_usd) !== input.roundingRuleUsd ||
          numOrNull(active.rounding_rule_cash_bs) !== input.roundingRuleCashBs ||
          bool(product.has_wholesale) !== input.hasWholesale;

        await this.driver.run(
          `UPDATE products SET sku = ?, name = ?, description = ?, is_active = ?, is_fractional = ?,
           has_wholesale = ?, unit_of_measure = ?, min_wholesale_quantity = ?, conversion_factor = ?,
           group_key = ?, parent_sync_id = ?, low_stock_threshold = ?, profit_margin_retail = ?,
           profit_margin_wholesale = ?, rounding_rule_usd = ?, rounding_rule_cash_bs = ?, updated_at_utc = ?
           WHERE id = ?`,
          [
            sku,
            input.name.trim(),
            input.description.trim(),
            input.isActive ? 1 : 0,
            input.isFractional ? 1 : 0,
            input.hasWholesale ? 1 : 0,
            input.unitOfMeasure,
            input.minWholesaleQuantity,
            input.conversionFactor,
            input.groupKey,
            input.parentSyncId,
            input.lowStockThreshold,
            input.profitMarginRetail,
            wholesaleMargin,
            input.roundingRuleUsd,
            input.roundingRuleCashBs,
            now,
            localId,
          ],
        );

        let pricePayload: unknown = null;
        if (priceChanged) {
          const nextNumber = Number(active?.version_number ?? 0) + 1;
          const versionSyncId = uuidV7(this.random, this.clock().getTime());
          await this.driver.run('UPDATE price_versions SET is_active = 0 WHERE product_sync_id = ?', [text(product.sync_id)]);
          await this.insertPriceVersionRow(
            text(product.sync_id),
            {
              syncId: versionSyncId,
              versionSyncId,
              productSyncId: text(product.sync_id),
              versionNumber: nextNumber,
              priceUsd: Number(input.priceRetailUsd),
              priceRetailUsd: Number(input.priceRetailUsd),
              priceWholesaleUsd: Number(wholesale),
              profitMarginRetail: Number(input.profitMarginRetail),
              profitMarginWholesale: Number(wholesaleMargin),
              roundingRuleUsd: input.roundingRuleUsd,
              roundingRuleCashBs: input.roundingRuleCashBs,
              source: 'Manual',
              sourceRefSyncId: null,
              batchSyncId: null,
              effectiveAtUtc: now,
              createdAtUtc: now,
              hasWholesale: input.hasWholesale,
              minWholesaleQuantity: Number(input.minWholesaleQuantity),
            },
            true,
          );
          await this.driver.run(
            `UPDATE products SET price_usd = ?, price_retail_usd = ?, price_wholesale_usd = ?,
             rounding_rule_usd = ?, rounding_rule_cash_bs = ?, active_price_version_sync_id = ?,
             active_price_version_number = ?, active_effective_at_utc = ?, active_created_at_utc = ?
             WHERE id = ?`,
            [
              input.priceRetailUsd,
              input.priceRetailUsd,
              wholesale,
              input.roundingRuleUsd,
              input.roundingRuleCashBs,
              versionSyncId,
              nextNumber,
              now,
              now,
              localId,
            ],
          );
          pricePayload = {
            productSyncId: text(product.sync_id),
            versionSyncId,
            versionNumber: nextNumber,
            priceUsd: Number(input.priceRetailUsd),
            priceRetailUsd: Number(input.priceRetailUsd),
            priceWholesaleUsd: Number(wholesale),
            profitMarginRetail: Number(input.profitMarginRetail),
            profitMarginWholesale: Number(wholesaleMargin),
            roundingRuleUsd: input.roundingRuleUsd,
            roundingRuleCashBs: input.roundingRuleCashBs,
            source: 'Manual',
            sourceRefSyncId: null,
            batchSyncId: null,
            effectiveAtUtc: now,
            createdAtUtc: now,
            hasWholesale: input.hasWholesale,
            minWholesaleQuantity: Number(input.minWholesaleQuantity),
          };
          await this.enqueueOutbox({
            entityType: SYNC_ENTITY_TYPES.productPriceVersion,
            entitySyncId: versionSyncId,
            operation: 'Append',
            payload: pricePayload,
            createdAtUtc: new Date(Date.parse(now) + 1).toISOString(),
          });
        }

        await this.replaceProductCategories(localId, categorySyncIds);
        await this.enqueueOutbox({
          entityType: SYNC_ENTITY_TYPES.product,
          entitySyncId: text(product.sync_id),
          operation: 'Upsert',
          payload: {
            localId,
            sku,
            name: input.name.trim(),
            description: input.description.trim(),
            isActive: input.isActive,
            isDeleted: false,
            isFractional: input.isFractional,
            unitOfMeasure: input.unitOfMeasure,
            hasWholesale: input.hasWholesale,
            minWholesaleQuantity: Number(input.minWholesaleQuantity),
            isCashAdvance: false,
            isGroupHeader: false,
            isStockShared: false,
            hasIndependentPricing: false,
            parentProductSyncId: input.parentSyncId,
            conversionFactor: Number(input.conversionFactor),
            groupKey: input.groupKey,
            lowStockThreshold: Number(input.lowStockThreshold),
            categorySyncIds,
            updatedAtUtc: now,
            prices: null,
          },
          createdAtUtc: now,
        });

        await this.driver.exec('COMMIT');
      } catch (error) {
        await this.driver.exec('ROLLBACK');
        throw error;
      }
    });

    const updated = await this.getProduct(localId);
    if (!updated) throw new Error('No se pudo leer el producto actualizado.');
    return updated;
  }

  private pricePayload(versionSyncId: string, versionNumber: number, input: LocalProductInput, now: string) {
    const wholesale = input.hasWholesale ? input.priceWholesaleUsd : input.priceRetailUsd;
    const wholesaleMargin = input.hasWholesale ? input.profitMarginWholesale : input.profitMarginRetail;
    return {
      versionSyncId,
      versionNumber,
      priceUsd: Number(input.priceRetailUsd),
      priceRetailUsd: Number(input.priceRetailUsd),
      priceWholesaleUsd: Number(wholesale),
      profitMarginRetail: Number(input.profitMarginRetail),
      profitMarginWholesale: Number(wholesaleMargin),
      roundingRuleUsd: input.roundingRuleUsd,
      roundingRuleCashBs: input.roundingRuleCashBs,
      source: 'Manual',
      sourceRefSyncId: null,
      batchSyncId: null,
      effectiveAtUtc: now,
      createdAtUtc: now,
    };
  }

  private async readCategorySyncIds(categoryLocalIds: number[]): Promise<string[]> {
    if (categoryLocalIds.length === 0) return [];
    const rows = await this.driver.all<{ sync_id: string }>(
      `SELECT sync_id FROM categories WHERE id IN (${categoryLocalIds.map(() => '?').join(',')})`,
      categoryLocalIds,
    );
    return rows.map((row) => row.sync_id);
  }

  private async replaceProductCategories(productLocalId: number, categorySyncIds: string[]): Promise<void> {
    await this.driver.run('DELETE FROM product_categories WHERE product_id = ?', [productLocalId]);
    if (categorySyncIds.length === 0) return;
    const rows = await this.driver.all<{ id: number }>(
      `SELECT id FROM categories WHERE sync_id IN (${categorySyncIds.map(() => '?').join(',')})`,
      categorySyncIds,
    );
    for (const row of rows) {
      await this.driver.run(
        'INSERT OR IGNORE INTO product_categories (product_id, category_id) VALUES (?, ?)',
        [productLocalId, row.id],
      );
    }
  }

  // ── Sales ──────────────────────────────────────────────────────────────────────────────────

  async saveOfflineSale(sale: OfflineSaleRecord): Promise<number> {
    const createdAt = this.clock().toISOString();
    await this.gate.run(async () => {
      await this.driver.exec('BEGIN IMMEDIATE');
      try {
        await this.driver.run(
          `INSERT INTO local_sales (
            sync_id, status, occurred_at_utc, business_day, price_list_type, sale_type, applied_rate,
            subtotal, total_usd, total_bs_s, subtotal_bs_s, rounding_adjustment, final_paid_amount_bs_s,
            primary_currency_code, secondary_currency_code, monetary_mode, applied_rate_source,
            cashier_id, customer_sync_id, customer_name, customer_cedula, created_at_utc
          ) VALUES (?, 'pending', ?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)`,
          [
            sale.syncId,
            sale.occurredAtUtc,
            sale.businessDay,
            sale.priceListType,
            sale.saleType,
            sale.appliedRate,
            sale.subtotal,
            sale.totalUsd,
            sale.totalBsS,
            sale.subtotalBsS,
            sale.roundingAdjustment,
            sale.finalPaidAmountBsS,
            sale.primaryCurrencyCode,
            sale.secondaryCurrencyCode,
            sale.monetaryMode,
            sale.appliedRateSource,
            sale.cashierId,
            sale.customerSyncId,
            sale.customerName,
            sale.customerCedula,
            createdAt,
          ],
        );
        const saleId = await this.lastInsertId();

        for (const item of sale.items) {
          await this.driver.run(
            `INSERT INTO local_sale_items (
              sale_id, product_local_id, product_sync_id, product_name, quantity, unit_price, subtotal,
              unit_price_bs_s, subtotal_bs_s, unit_cost_usd, unit_cost_local, rounding_rule_cash_bs, is_custom_price
            ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)`,
            [
              saleId,
              item.productLocalId,
              item.productSyncId,
              item.productName,
              item.quantity,
              item.unitPrice,
              item.subtotal,
              item.unitPriceBsS,
              item.subtotalBsS,
              item.unitCostUsd,
              item.unitCostLocal,
              item.roundingRuleCashBs,
              item.isCustomPrice ? 1 : 0,
            ],
          );
          const stock = await this.driver.first<{ stock_quantity: string }>(
            'SELECT stock_quantity FROM products WHERE id = ?',
            [item.productLocalId],
          );
          if (stock) {
            await this.driver.run('UPDATE products SET stock_quantity = ? WHERE id = ?', [
              D(stock.stock_quantity).minus(item.quantity).toFixed(),
              item.productLocalId,
            ]);
          }
        }

        for (const payment of sale.payments) {
          await this.driver.run(
            `INSERT INTO local_sale_payments (
              sale_id, payment_method_name, amount, amount_bs_s, exchange_rate, reference_number,
              currency_code, original_amount
            ) VALUES (?,?,?,?,?,?,?,?)`,
            [
              saleId,
              payment.paymentMethodName,
              payment.amount,
              payment.amountBsS,
              payment.exchangeRate,
              payment.referenceNumber,
              payment.currencyCode,
              payment.originalAmount,
            ],
          );
        }

        for (const movement of sale.movements) {
          await this.driver.run(
            `INSERT INTO local_stock_movements (sync_id, sale_sync_id, product_sync_id, quantity_change, reason, movement_date_utc)
             VALUES (?,?,?,?,?,?)`,
            [
              movement.syncId,
              sale.syncId,
              movement.productSyncId,
              movement.quantityChange,
              movement.reason,
              movement.movementDateUtc,
            ],
          );
        }

        await this.enqueueOutbox({
          clientChangeId: sale.outbox.clientChangeId,
          entityType: SYNC_ENTITY_TYPES.sale,
          entitySyncId: sale.syncId,
          operation: 'Append',
          payload: JSON.parse(sale.outbox.payloadJson),
          createdAtUtc: sale.occurredAtUtc,
        });

        await this.driver.exec('COMMIT');
      } catch (error) {
        await this.driver.exec('ROLLBACK');
        throw error;
      }
    });
    return this.lastSaleId(sale.syncId);
  }

  async getLocalSales(options: {
    businessDay?: string | null;
    search?: string;
    limit?: number;
  } = {}): Promise<LocalSaleSummary[]> {
    const clauses: string[] = ['1=1'];
    const params: Array<string | number> = [];
    if (options.businessDay) {
      clauses.push('s.business_day = ?');
      params.push(options.businessDay);
    }
    if (options.search?.trim()) {
      const term = `%${options.search.trim()}%`;
      clauses.push(
        `(s.customer_name LIKE ? COLLATE NOCASE OR s.customer_cedula LIKE ? COLLATE NOCASE
          OR EXISTS (SELECT 1 FROM local_sale_items i WHERE i.sale_id = s.id AND i.product_name LIKE ? COLLATE NOCASE))`,
      );
      params.push(term, term, term);
    }
    const limit = Math.min(Math.max(options.limit ?? 100, 1), 500);
    const rows = await this.driver.all<Row>(
      `SELECT s.* FROM local_sales s WHERE ${clauses.join(' AND ')}
       ORDER BY s.business_day DESC, s.occurred_at_utc DESC LIMIT ${limit}`,
      params,
    );
    return rows.map((row) => this.mapSaleSummary(row));
  }

  async getLocalSale(localId: number): Promise<LocalSaleDetail | null> {
    const row = await this.driver.first<Row>('SELECT * FROM local_sales WHERE id = ?', [localId]);
    if (!row) return null;
    const items = await this.driver.all<Row>('SELECT * FROM local_sale_items WHERE sale_id = ? ORDER BY id', [localId]);
    const payments = await this.driver.all<Row>(
      'SELECT * FROM local_sale_payments WHERE sale_id = ? ORDER BY id',
      [localId],
    );
    return {
      ...this.mapSaleSummary(row),
      items: items.map((item) => ({
        productLocalId: toInt(item.product_local_id),
        productSyncId: text(item.product_sync_id),
        productName: text(item.product_name),
        quantity: text(item.quantity),
        unitPrice: text(item.unit_price),
        subtotal: text(item.subtotal),
        unitPriceBsS: text(item.unit_price_bs_s),
        subtotalBsS: text(item.subtotal_bs_s),
        unitCostUsd: nullableText(item.unit_cost_usd),
        unitCostLocal: nullableText(item.unit_cost_local),
        roundingRuleCashBs: numOrNull(item.rounding_rule_cash_bs),
        isCustomPrice: bool(item.is_custom_price),
      })),
      payments: payments.map((payment) => ({
        paymentMethodName: text(payment.payment_method_name),
        amount: text(payment.amount),
        amountBsS: text(payment.amount_bs_s),
        exchangeRate: text(payment.exchange_rate),
        referenceNumber: nullableText(payment.reference_number),
        currencyCode: text(payment.currency_code),
        originalAmount: nullableText(payment.original_amount),
      })),
    };
  }

  async markSaleSyncResult(
    saleSyncId: string,
    status: string,
    hubSaleId: number | null,
    invoiceNumber: number | null,
    businessDay: string | null,
    conflictReason: string | null,
    confirmedAtUtc: string | null,
  ): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run(
        `UPDATE local_sales SET status = ?, hub_sale_id = ?, invoice_number = ?, conflict_reason = ?,
         confirmed_at_utc = ?, business_day = COALESCE(?, business_day) WHERE sync_id = ?`,
        [status, hubSaleId, invoiceNumber, conflictReason, confirmedAtUtc, businessDay, saleSyncId],
      );
    });
    if (businessDay) await this.setLastKnownBusinessDay(businessDay);
  }

  async correctSaleBusinessDay(saleSyncId: string, businessDay: string): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run('UPDATE local_sales SET business_day = ? WHERE sync_id = ?', [businessDay, saleSyncId]);
    });
  }

  private mapSaleSummary(row: Row): LocalSaleSummary {
    return {
      localId: toInt(row.id),
      syncId: text(row.sync_id),
      status: text(row.status),
      occurredAtUtc: text(row.occurred_at_utc),
      businessDay: text(row.business_day),
      priceListType: text(row.price_list_type),
      appliedRate: text(row.applied_rate),
      subtotal: text(row.subtotal),
      totalUsd: text(row.total_usd),
      totalBsS: text(row.total_bs_s),
      subtotalBsS: text(row.subtotal_bs_s),
      finalPaidAmountBsS: text(row.final_paid_amount_bs_s),
      invoiceNumber: numOrNull(row.invoice_number),
      conflictReason: nullableText(row.conflict_reason),
      cashierId: numOrNull(row.cashier_id),
      customerName: nullableText(row.customer_name),
      customerCedula: nullableText(row.customer_cedula),
      confirmedAtUtc: nullableText(row.confirmed_at_utc),
    };
  }

  private async lastSaleId(syncId: string): Promise<number> {
    const row = await this.driver.first<{ id: number }>('SELECT id FROM local_sales WHERE sync_id = ?', [syncId]);
    return Number(row?.id ?? 0);
  }

  // ── Payment methods ────────────────────────────────────────────────────────────────────────

  async replacePaymentMethods(methods: Array<{
    id?: number | string;
    name?: string;
    isCash?: boolean;
    isActive?: boolean;
    requiresReference?: boolean;
    currency?: string | null;
    displayOrder?: number | string;
  }>): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.exec('BEGIN IMMEDIATE');
      try {
        await this.driver.exec('DELETE FROM payment_methods');
        for (const method of methods) {
          if (!method.id || !method.name) continue;
          await this.driver.run(
            `INSERT INTO payment_methods (id, name, is_cash, is_active, requires_reference, currency, display_order)
             VALUES (?,?,?,?,?,?,?)`,
            [
              Number(method.id),
              method.name,
              method.isCash ? 1 : 0,
              method.isActive ? 1 : 0,
              method.requiresReference ? 1 : 0,
              method.currency ?? '',
              Number(method.displayOrder ?? 0),
            ],
          );
        }
        await this.driver.exec('COMMIT');
      } catch (error) {
        await this.driver.exec('ROLLBACK');
        throw error;
      }
    });
  }

  async getPaymentMethods(): Promise<PaymentMethod[]> {
    const rows = await this.driver.all<Row>(
      'SELECT * FROM payment_methods WHERE is_active = 1 ORDER BY display_order, name COLLATE NOCASE',
    );
    return rows.map((row) => ({
      id: toInt(row.id),
      name: text(row.name),
      isCash: bool(row.is_cash),
      isActive: bool(row.is_active),
      requiresReference: bool(row.requires_reference),
      currency: nullableText(row.currency),
      displayOrder: toInt(row.display_order),
    }));
  }

  // ── Pull changes ──────────────────────────────────────────────────────────────────────────

  async applyChange(change: SyncChange): Promise<void> {
    if (await this.isOwnChange(change.clientChangeId)) return;
    await this.gate.run(async () => {
      await this.driver.exec('BEGIN IMMEDIATE');
      try {
        switch (change.entityType) {
          case SYNC_ENTITY_TYPES.product:
            await this.applyProductJournal(change);
            break;
          case SYNC_ENTITY_TYPES.category:
            await this.applyCategory(change);
            break;
          case SYNC_ENTITY_TYPES.productPriceVersion:
            await this.applyPriceVersionPull(change);
            break;
          case SYNC_ENTITY_TYPES.systemSetting:
            await this.applySetting(change);
            break;
          case SYNC_ENTITY_TYPES.exchangeRate:
            await this.applyExchangeRate(change);
            break;
          case SYNC_ENTITY_TYPES.productMerge:
            await this.applyMergeNotice(change);
            break;
          case SYNC_ENTITY_TYPES.saleBusinessDayCorrected:
            await this.applyBusinessDayCorrection(change);
            break;
          default:
            break;
        }
        await this.driver.exec('COMMIT');
      } catch (error) {
        await this.driver.exec('ROLLBACK');
        throw error;
      }
    });
  }

  private async applyProductJournal(change: SyncChange): Promise<void> {
    const payload = asRecord(change.payload);
    if (!payload || bool(payload.merged)) return;
    const journal = payload as unknown as ProductJournalPayload;
    const existing = await this.driver.first<Row>('SELECT * FROM products WHERE sync_id = ?', [change.entitySyncId]);
    const now = this.clock().toISOString();
    const deleted = change.operation === 'Delete' || Boolean(journal.isDeleted);
    const updatedAt = journal.updatedAtUtc ?? now;
    const master: Array<string | number | null> = [
      journal.sku ?? '',
      journal.name ?? '',
      journal.description ?? '',
      journal.isActive ? 1 : 0,
      deleted ? 1 : 0,
      journal.isFractional ? 1 : 0,
      journal.hasWholesale ? 1 : 0,
      journal.isCashAdvance ? 1 : 0,
      journal.isGroupHeader ? 1 : 0,
      journal.isStockShared ? 1 : 0,
      journal.hasIndependentPricing ? 1 : 0,
      journal.unitOfMeasure ?? 'Und',
      text(journal.minWholesaleQuantity ?? 6),
      text(journal.conversionFactor ?? 1),
      journal.groupKey ?? null,
      journal.parentProductSyncId ?? null,
      text(journal.lowStockThreshold ?? 0),
    ];

    if (!existing) {
      await this.driver.run(
        `INSERT INTO products (
          sync_id, sku, name, description, is_active, is_deleted, is_fractional, has_wholesale,
          is_cash_advance, is_group_header, is_stock_shared, has_independent_pricing, unit_of_measure,
          min_wholesale_quantity, conversion_factor, group_key, parent_sync_id, stock_quantity,
          reserved_quantity, low_stock_threshold, created_at_utc, updated_at_utc
        ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,0,0,?,?,?)`,
        [change.entitySyncId, ...master, now, updatedAt],
      );
    } else {
      await this.driver.run(
        `UPDATE products SET sku = ?, name = ?, description = ?, is_active = ?, is_deleted = ?,
         is_fractional = ?, has_wholesale = ?, is_cash_advance = ?, is_group_header = ?, is_stock_shared = ?,
         has_independent_pricing = ?, unit_of_measure = ?, min_wholesale_quantity = ?, conversion_factor = ?,
         group_key = ?, parent_sync_id = ?, low_stock_threshold = ?, updated_at_utc = ? WHERE id = ?`,
        [...master, updatedAt, toInt(existing.id)],
      );
    }

    if (journal.prices) {
      await this.applyPriceValues(change.entitySyncId, journal.prices, true);
    }

    if (Array.isArray(journal.categorySyncIds)) {
      const product = await this.driver.first<{ id: number }>('SELECT id FROM products WHERE sync_id = ?', [
        change.entitySyncId,
      ]);
      if (product) await this.replaceProductCategories(toInt(product.id), journal.categorySyncIds);
    }
  }

  private async applyPriceVersionPull(change: SyncChange): Promise<void> {
    const payload = asRecord(change.payload) as PriceVersionJournalPayload | null;
    if (!payload) return;
    const productSyncId = payload.productSyncId ?? '';
    if (!productSyncId) return;
    await this.applyPriceValues(productSyncId, payload, false);
  }

  private async applyPriceValues(
    productSyncId: string,
    payload: PriceValuesInput,
    fromProductJournal: boolean,
  ): Promise<void> {
    const versionSyncId = payload.versionSyncId ?? payload.syncId;
    if (!versionSyncId) return;
    const product = await this.driver.first<Row>('SELECT * FROM products WHERE sync_id = ?', [productSyncId]);
    if (!product) return;

    await this.insertPriceVersionRow(productSyncId, payload, false);
    const exists = await this.driver.first<{ id: number }>('SELECT id FROM price_versions WHERE sync_id = ?', [
      versionSyncId,
    ]);
    if (!exists) return;

    if (!isNewerPriceVersion(payload, product)) return;

    await this.driver.run('UPDATE price_versions SET is_active = 0 WHERE product_sync_id = ?', [productSyncId]);
    await this.driver.run('UPDATE price_versions SET is_active = 1 WHERE sync_id = ?', [versionSyncId]);

    const wholesale = payload.hasWholesale ? payload.priceWholesaleUsd : payload.priceRetailUsd;
    const rate = await this.getCurrentRate();
    await this.driver.run(
      `UPDATE products SET price_usd = ?, price_retail_usd = ?, price_wholesale_usd = ?, price_bs_s = ?,
       profit_margin_retail = ?, profit_margin_wholesale = ?, rounding_rule_usd = ?,
       rounding_rule_cash_bs = ?, has_wholesale = COALESCE(?, has_wholesale),
       min_wholesale_quantity = COALESCE(?, min_wholesale_quantity),
       active_price_version_sync_id = ?, active_price_version_number = ?, active_effective_at_utc = ?,
       active_created_at_utc = ? WHERE sync_id = ?`,
      [
        text(payload.priceUsd ?? payload.priceRetailUsd),
        text(payload.priceRetailUsd),
        text(wholesale),
        toBsSCeiling(text(payload.priceRetailUsd), rate).toFixed(),
        text(payload.profitMarginRetail),
        text(payload.profitMarginWholesale),
        payload.roundingRuleUsd ?? null,
        payload.roundingRuleCashBs ?? null,
        fromProductJournal ? null : payload.hasWholesale ? 1 : 0,
        fromProductJournal ? null : Number(payload.minWholesaleQuantity ?? 0),
        versionSyncId,
        payload.versionNumber ?? 0,
        payload.effectiveAtUtc ?? this.clock().toISOString(),
        payload.createdAtUtc ?? this.clock().toISOString(),
        productSyncId,
      ],
    );
  }

  private async applyCategory(change: SyncChange): Promise<void> {
    const payload = asRecord(change.payload);
    if (!payload) return;
    const name = text(payload.name).trim();
    if (!name) return;
    const normalized = text(payload.normalizedName) || name.toUpperCase();
    await this.driver.run(
      `INSERT INTO categories (sync_id, name, normalized_name, parent_sync_id) VALUES (?,?,?,?)
       ON CONFLICT(sync_id) DO UPDATE SET name = excluded.name, normalized_name = excluded.normalized_name,
       parent_sync_id = excluded.parent_sync_id`,
      [change.entitySyncId, name, normalized, nullableText(payload.parentCategorySyncId)],
    );
  }

  private async applySetting(change: SyncChange): Promise<void> {
    const payload = asRecord(change.payload) as SettingJournalPayload | null;
    if (!payload?.key || payload.value === undefined) return;
    await this.driver.run(
      'INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value',
      [payload.key, String(payload.value)],
    );
  }

  private async applyExchangeRate(change: SyncChange): Promise<void> {
    const payload = asRecord(change.payload) as ExchangeRateJournalPayload | null;
    if (!payload || !(Number(payload.rate) > 0)) return;
    await this.driver.run(
      `INSERT INTO exchange_rates (sync_id, rate, date, effective_at_utc, created_at_utc, source)
       VALUES (?,?,?,?,?,?) ON CONFLICT(sync_id) DO NOTHING`,
      [
        change.entitySyncId,
        text(payload.rate),
        payload.date ?? '',
        payload.effectiveAtUtc ?? this.clock().toISOString(),
        payload.createdAtUtc ?? this.clock().toISOString(),
        payload.source ?? '',
      ],
    );
  }

  private async applyMergeNotice(change: SyncChange): Promise<void> {
    const payload = asRecord(change.payload) as ProductMergePayload | null;
    if (!payload?.localSyncId || !payload.globalSyncId) return;
    await this.mergeLocalProductCore(payload.localSyncId, payload.globalSyncId);
  }

  private async applyBusinessDayCorrection(change: SyncChange): Promise<void> {
    const payload = asRecord(change.payload) as SaleBusinessDayCorrectedPayload | null;
    if (!payload?.businessDay) return;
    const saleSyncId = payload.saleSyncId ?? change.entitySyncId;
    await this.driver.run('UPDATE local_sales SET business_day = ? WHERE sync_id = ?', [
      payload.businessDay,
      saleSyncId,
    ]);
    const current = await this.driver.first<{ value: string }>("SELECT value FROM meta WHERE key = 'last_business_day'");
    if (!current || current.value < payload.businessDay) {
      await this.driver.run(
        "INSERT INTO meta (key, value) VALUES ('last_business_day', ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
        [payload.businessDay],
      );
    }
  }

  // ── Merge ──────────────────────────────────────────────────────────────────────────────────

  async mergeLocalProduct(localSyncId: string, globalSyncId: string): Promise<void> {
    if (!localSyncId || !globalSyncId || localSyncId === globalSyncId) return;
    await this.gate.run(async () => {
      await this.driver.exec('BEGIN IMMEDIATE');
      try {
        await this.mergeLocalProductCore(localSyncId, globalSyncId);
        await this.driver.exec('COMMIT');
      } catch (error) {
        await this.driver.exec('ROLLBACK');
        throw error;
      }
    });
  }

  private async mergeLocalProductCore(localSyncId: string, globalSyncId: string): Promise<void> {
    const local = await this.driver.first<Row>('SELECT * FROM products WHERE sync_id = ?', [localSyncId]);
    if (!local) return;
        const global = await this.driver.first<Row>('SELECT * FROM products WHERE sync_id = ?', [globalSyncId]);

        if (global) {
          const globalId = toInt(global.id);
          const localId = toInt(local.id);
          await this.driver.run(
            'UPDATE local_sale_items SET product_sync_id = ?, product_local_id = ? WHERE product_sync_id = ?',
            [globalSyncId, globalId, localSyncId],
          );
          await this.driver.run('UPDATE local_stock_movements SET product_sync_id = ? WHERE product_sync_id = ?', [
            globalSyncId,
            localSyncId,
          ]);
          await this.driver.run('UPDATE products SET parent_sync_id = ? WHERE parent_sync_id = ?', [
            globalSyncId,
            localSyncId,
          ]);
          await this.driver.run('DELETE FROM product_categories WHERE product_id = ?', [localId]);
          await this.driver.run('DELETE FROM products WHERE id = ?', [localId]);
          await this.driver.run('UPDATE price_versions SET product_sync_id = ? WHERE product_sync_id = ?', [
            globalSyncId,
            localSyncId,
          ]);
        } else {
          await this.driver.run('UPDATE products SET sync_id = ?, updated_at_utc = ? WHERE id = ?', [
            globalSyncId,
            this.clock().toISOString(),
            toInt(local.id),
          ]);
          await this.driver.run('UPDATE price_versions SET product_sync_id = ? WHERE product_sync_id = ?', [
            globalSyncId,
            localSyncId,
          ]);
          await this.driver.run('UPDATE local_sale_items SET product_sync_id = ? WHERE product_sync_id = ?', [
            globalSyncId,
            localSyncId,
          ]);
          await this.driver.run('UPDATE local_stock_movements SET product_sync_id = ? WHERE product_sync_id = ?', [
            globalSyncId,
            localSyncId,
          ]);
          await this.driver.run('UPDATE products SET parent_sync_id = ? WHERE parent_sync_id = ?', [
            globalSyncId,
            localSyncId,
          ]);
        }

        await this.driver.run(
          `UPDATE outbox SET payload_json = REPLACE(payload_json, ?, ?),
           entity_sync_id = CASE WHEN entity_type = 'Product' AND entity_sync_id = ? THEN ? ELSE entity_sync_id END
           WHERE status = 'pending'`,
          [localSyncId, globalSyncId, localSyncId, globalSyncId],
        );

    await this.driver.run(
      `INSERT INTO merge_notices (local_sync_id, global_sync_id, sku, created_at_utc, acknowledged)
       VALUES (?,?,?,?,0)`,
      [localSyncId, globalSyncId, nullableText(local.sku), this.clock().toISOString()],
    );
  }

  async getMergeNotices(): Promise<MergeNotice[]> {
    const rows = await this.driver.all<Row>(
      'SELECT * FROM merge_notices WHERE acknowledged = 0 ORDER BY id DESC',
    );
    return rows.map((row) => ({
      id: toInt(row.id),
      localSyncId: text(row.local_sync_id),
      globalSyncId: text(row.global_sync_id),
      sku: nullableText(row.sku),
      createdAtUtc: text(row.created_at_utc),
    }));
  }

  async acknowledgeMergeNotices(): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run('UPDATE merge_notices SET acknowledged = 1 WHERE acknowledged = 0');
    });
  }

  async retryFailedOutbox(): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.exec('BEGIN IMMEDIATE');
      try {
        await this.driver.run(
          `UPDATE outbox SET status = 'pending', next_attempt_at_utc = NULL, last_error = NULL,
           acknowledged_at_utc = NULL WHERE status IN ('conflict','rejected')`,
        );
        await this.driver.run(
          "UPDATE local_sales SET status = 'pending', conflict_reason = NULL WHERE status = 'quarantined'",
        );
        await this.driver.exec('COMMIT');
      } catch (error) {
        await this.driver.exec('ROLLBACK');
        throw error;
      }
    });
  }

  // ── Document uploads (06-E) ────────────────────────────────────────────────────────────────

  async enqueueDocument(input: DocumentUploadInput): Promise<DocumentUpload> {
    if (!input.fileName.trim()) throw new Error('El archivo no tiene nombre.');
    if (input.sizeBytes <= 0) throw new Error('El archivo está vacío.');
    if (!input.localUri.trim()) throw new Error('El archivo no se guardó en el teléfono.');
    const now = this.clock().toISOString();
    const syncId = uuidV7(this.random, this.clock().getTime());
    let id = 0;
    await this.gate.run(async () => {
      await this.driver.run(
        `INSERT INTO document_uploads (
          sync_id, kind, file_name, mime_type, size_bytes, local_uri, status,
          supplier_id, supplier_name, batch_id, preview_json, hub_ref, error,
          created_at_utc, updated_at_utc
        ) VALUES (?,?,?,?,?,?,'pending',?,?,NULL,NULL,NULL,NULL,?,?)`,
        [
          syncId,
          input.kind,
          input.fileName,
          input.mimeType,
          input.sizeBytes,
          input.localUri,
          input.supplierId ?? null,
          input.supplierName ?? null,
          now,
          now,
        ],
      );
      id = await this.lastInsertId();
    });
    const created = await this.getDocument(id);
    if (!created) throw new Error('No se pudo encolar el documento.');
    return created;
  }

  async getDocuments(limit = 100): Promise<DocumentUpload[]> {
    const rows = await this.driver.all<Row>(
      'SELECT * FROM document_uploads ORDER BY created_at_utc DESC, id DESC LIMIT ?',
      [limit],
    );
    return rows.map(mapDocument);
  }

  async getPendingDocuments(limit = 20): Promise<DocumentUpload[]> {
    const rows = await this.driver.all<Row>(
      "SELECT * FROM document_uploads WHERE status = 'pending' ORDER BY created_at_utc ASC, id ASC LIMIT ?",
      [limit],
    );
    return rows.map(mapDocument);
  }

  async getDocument(id: number): Promise<DocumentUpload | null> {
    const row = await this.driver.first<Row>('SELECT * FROM document_uploads WHERE id = ?', [id]);
    return row ? mapDocument(row) : null;
  }

  async markDocumentUploading(id: number): Promise<void> {
    await this.updateDocumentStatus(id, 'uploading', null, null);
  }

  async markDocumentPreview(id: number, previewJson: string): Promise<void> {
    await this.updateDocumentStatus(id, 'preview', null, null, previewJson);
  }

  async markDocumentError(id: number, error: string): Promise<void> {
    await this.updateDocumentStatus(id, 'error', null, error.slice(0, 500));
  }

  async markDocumentPending(id: number, error: string | null = null): Promise<void> {
    await this.updateDocumentStatus(id, 'pending', null, error?.slice(0, 500) ?? null);
  }

  async markDocumentStatus(
    id: number,
    status: DocumentStatus,
    hubRef: string | null = null,
    error: string | null = null,
  ): Promise<void> {
    await this.updateDocumentStatus(id, status, hubRef, error);
  }

  async setDocumentSupplier(id: number, supplierId: number | null, supplierName: string | null): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run(
        'UPDATE document_uploads SET supplier_id = ?, supplier_name = ?, updated_at_utc = ? WHERE id = ?',
        [supplierId, supplierName, this.clock().toISOString(), id],
      );
    });
  }

  async setDocumentBatchId(id: number, batchId: string): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run(
        'UPDATE document_uploads SET batch_id = ?, updated_at_utc = ? WHERE id = ?',
        [batchId, this.clock().toISOString(), id],
      );
    });
  }

  async setDocumentPreview(id: number, previewJson: string): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run(
        'UPDATE document_uploads SET preview_json = ?, updated_at_utc = ? WHERE id = ?',
        [previewJson, this.clock().toISOString(), id],
      );
    });
  }

  async retryDocument(id: number): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run(
        "UPDATE document_uploads SET status = 'pending', error = NULL, updated_at_utc = ? WHERE id = ?",
        [this.clock().toISOString(), id],
      );
    });
  }

  async discardDocument(id: number): Promise<void> {
    await this.gate.run(async () => {
      await this.driver.run('DELETE FROM document_uploads WHERE id = ?', [id]);
    });
  }

  private async updateDocumentStatus(
    id: number,
    status: DocumentStatus,
    hubRef: string | null,
    error: string | null,
    previewJson?: string,
  ): Promise<void> {
    await this.gate.run(async () => {
      if (previewJson === undefined) {
        await this.driver.run(
          'UPDATE document_uploads SET status = ?, hub_ref = COALESCE(?, hub_ref), error = ?, updated_at_utc = ? WHERE id = ?',
          [status, hubRef, error, this.clock().toISOString(), id],
        );
        return;
      }

      await this.driver.run(
        'UPDATE document_uploads SET status = ?, hub_ref = COALESCE(?, hub_ref), error = ?, preview_json = ?, updated_at_utc = ? WHERE id = ?',
        [status, hubRef, error, previewJson, this.clock().toISOString(), id],
      );
    });
  }

  // ── Helpers ───────────────────────────────────────────────────────────────────────────────

  private async enqueueOutbox(item: {
    clientChangeId?: string;
    entityType: string;
    entitySyncId: string;
    operation: string;
    payload: unknown;
    createdAtUtc: string;
  }): Promise<void> {
    const clientChangeId = item.clientChangeId ?? uuidV7(this.random, this.clock().getTime());
    await this.driver.run(
      `INSERT INTO outbox (
        client_change_id, entity_type, entity_sync_id, operation, payload_json, base_sequence,
        created_at_utc, status, attempts
      ) VALUES (?,?,?,?,?,NULL,?,'pending',0)`,
      [
        clientChangeId,
        item.entityType,
        item.entitySyncId,
        item.operation,
        JSON.stringify(item.payload),
        item.createdAtUtc,
      ],
    );
  }

  private async lastInsertId(): Promise<number> {
    const row = await this.driver.first<{ id: number }>('SELECT last_insert_rowid() AS id');
    return Number(row?.id ?? 0);
  }
}

function asRecord(value: unknown): Record<string, unknown> | null {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

function mapDocument(row: Row): DocumentUpload {
  return {
    id: toInt(row.id),
    syncId: text(row.sync_id),
    kind: text(row.kind) as DocumentKind,
    fileName: text(row.file_name),
    mimeType: text(row.mime_type),
    sizeBytes: toInt(row.size_bytes),
    localUri: text(row.local_uri),
    status: text(row.status) as DocumentStatus,
    supplierId: numOrNull(row.supplier_id),
    supplierName: nullableText(row.supplier_name),
    batchId: nullableText(row.batch_id),
    previewJson: nullableText(row.preview_json),
    hubRef: nullableText(row.hub_ref),
    error: nullableText(row.error),
    createdAtUtc: text(row.created_at_utc),
    updatedAtUtc: text(row.updated_at_utc),
  };
}

function isNewerPriceVersion(payload: PriceVersionInput, product: Row): boolean {
  const effective = Date.parse(payload.effectiveAtUtc ?? '');
  const created = Date.parse(payload.createdAtUtc ?? '');
  const activeEffective = Date.parse(nullableText(product.active_effective_at_utc) ?? '');
  const activeCreated = Date.parse(nullableText(product.active_created_at_utc) ?? '');
  if (!Number.isFinite(activeEffective) || !Number.isFinite(activeCreated)) return true;
  if (Number.isFinite(effective) && effective !== activeEffective) return effective > activeEffective;
  if (Number.isFinite(created)) return created > activeCreated;
  return true;
}

/** Convenience for UI: local display price in Bs.S with the effective cash rule. */
export function productBsS(product: Product, rate: string, defaultCashRule: number, neverRoundDown: boolean): string {
  const rule = product.roundingRuleCashBs ?? defaultCashRule;
  return effectivePriceBsS(product.priceRetailUsd, rate, rule, neverRoundDown).toFixed();
}

/** Convenience for UI: sale totals presentation. */
export const saleTotalLabel = (sale: LocalSaleSummary): string => formatUsd(sale.totalUsd);

export const bsSFromUsd = (usd: string, rate: string): string => toBsS(usd, rate).toFixed();

export const qty = (value: string): string => decimalText(value);
