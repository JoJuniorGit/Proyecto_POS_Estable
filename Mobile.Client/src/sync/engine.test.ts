import assert from 'node:assert/strict';
import { beforeEach, test } from 'node:test';
import { HubApi, HubUnavailableError } from '../api/client';
import { rawSnapshotArrays, snapshotChecksumFromRaw } from '../domain/checksum';
import { LocalStore, type OfflineSaleRecord } from '../db/store';
import { openNodeSqliteDriver } from '../db/nodeDriver';
import { deterministicRandom, fixedClock, snapshotData, snapshotFixture } from '../test/fixtures';
import { SyncEngine, SnapshotIntegrityError, backoffDelayMs } from './engine';

const NOW = '2026-12-09T12:00:00.000Z';
const DEVICE = '01932d8e-7a10-7cc4-9d2f-1c1a44f2a001';

let store: LocalStore;

beforeEach(async () => {
  const driver = openNodeSqliteDriver();
  store = new LocalStore(driver, deterministicRandom(9), () => new Date(NOW));
  await store.initialize();
});

function snapshotPage(products: typeof snapshotFixture extends never ? never : any[], hasMore = false) {
  const full = snapshotFixture();
  const text = JSON.stringify({ ...full, products, hasMore });
  const raw = rawSnapshotArrays(text);
  const checksum = snapshotChecksumFromRaw(raw.products, raw.categories);
  return {
    data: { ...full, products, hasMore, checksum },
    text,
  };
}

class FakeHub {
  calls: string[] = [];
  pushRequests: Array<{ changes: Array<{ entityType?: string; entitySyncId?: string; payload?: unknown }> }> = [];
  pages: Array<{ data: Record<string, unknown>; text: string }> = [];
  pullPages: Array<Record<string, unknown>> = [];
  pushHandler: (request: any) => Array<Record<string, unknown>> = (request) =>
    (request.changes ?? []).map((change: any) => ({
      clientChangeId: change.clientChangeId,
      status: 'applied',
      result: null,
    }));

  async getSnapshotPage(_deviceId: string, page: number) {
    this.calls.push(`snapshot:${page}`);
    return this.pages[Math.min(page - 1, this.pages.length - 1)];
  }

  async push(request: any) {
    this.calls.push('push');
    this.pushRequests.push(request);
    return { items: this.pushHandler(request) };
  }

  async pull(_deviceId: string, _after: number, _limit: number) {
    this.calls.push('pull');
    const next = this.pullPages.shift();
    return next ?? { changes: [], nextSequence: 42, hasMore: false };
  }

  async getActivePaymentMethods() {
    this.calls.push('payments');
    return [{ id: 1, name: 'Cash USD', isCash: true, isActive: true, requiresReference: false, currency: 'USD', displayOrder: 1 }];
  }

  asApi(): HubApi {
    return this as unknown as HubApi;
  }
}

test('first sync bootstraps the snapshot with checksum and then pulls deltas', async () => {
  const fixture = snapshotFixture();
  const hub = new FakeHub();
  hub.pages = [snapshotPage(fixture.products ?? [], false)];
  hub.pullPages = [
    {
      changes: [
        {
          clientChangeId: '01932d8e-7a10-7cc4-9d2f-1c1a44f3a001',
          entityType: 'Category',
          entitySyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2c009',
          operation: 'Upsert',
          payload: { name: 'Lácteos', normalizedName: 'LACTEOS' },
        },
      ],
      nextSequence: 43,
      hasMore: false,
    },
  ];

  const engine = new SyncEngine(store, () => new Date(NOW));
  const result = await engine.sync(hub.asApi(), DEVICE);

  assert.equal(result.snapshotCompleted, true);
  assert.equal(result.pulled, 1);
  assert.equal(result.cursor, 43);
  assert.equal((await store.getSnapshotState()).hasSnapshot, true);
  assert.ok((await store.getCategories()).some((category) => category.name === 'Lácteos'));
  assert.ok((await store.getPaymentMethods()).length === 1);
  assert.deepEqual(hub.calls, ['snapshot:1', 'payments', 'pull']);
});

test('snapshot pagination accumulates products before verifying the checksum', async () => {
  const fixture = snapshotFixture();
  const products = fixture.products ?? [];
  const pageOne = snapshotPage([products[0]], true);
  const pageTwo = snapshotPage([products[1]], false);
  const fullText = JSON.stringify({ ...fixture, products });
  const raw = rawSnapshotArrays(fullText);
  const checksum = snapshotChecksumFromRaw(raw.products, raw.categories);
  pageOne.data.checksum = checksum;
  pageTwo.data.checksum = checksum;
  const hub = new FakeHub();
  hub.pages = [pageOne, pageTwo];

  const engine = new SyncEngine(store, () => new Date(NOW));
  await engine.sync(hub.asApi(), DEVICE);
  assert.equal((await store.searchProducts({ includeInactive: true })).length, 2);
});

test('push runs Product first, then the sale phase; sale result confirms history', async () => {
  await store.applySnapshot(snapshotData());
  const product = await store.createProduct(
    {
      sku: 'S-1',
      name: 'Vendible',
      description: '',
      isActive: true,
      isFractional: false,
      unitOfMeasure: 'Und',
      hasWholesale: false,
      minWholesaleQuantity: '6',
      conversionFactor: '1',
      groupKey: null,
      parentSyncId: null,
      lowStockThreshold: '0',
      priceRetailUsd: '1',
      priceWholesaleUsd: '1',
      profitMarginRetail: '0',
      profitMarginWholesale: '0',
      roundingRuleUsd: 0,
      roundingRuleCashBs: 0,
    },
    [],
  );
  const sale: OfflineSaleRecord = {
    syncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2e001',
    occurredAtUtc: NOW,
    businessDay: '2026-12-09',
    priceListType: 'Retail',
    saleType: 'Merchandise',
    appliedRate: '36.5',
    subtotal: '1',
    totalUsd: '1',
    totalBsS: '36.5',
    subtotalBsS: '36.5',
    roundingAdjustment: '0',
    finalPaidAmountBsS: '36.5',
    primaryCurrencyCode: 'USD',
    secondaryCurrencyCode: 'VES',
    monetaryMode: 'Dual',
    appliedRateSource: 'Bcv',
    cashierId: 1,
    customerName: null,
    customerCedula: null,
    customerSyncId: null,
    items: [
      {
        productLocalId: product.localId,
        productSyncId: product.syncId,
        productName: product.name,
        quantity: '1',
        unitPrice: '1',
        subtotal: '1',
        unitPriceBsS: '36.5',
        subtotalBsS: '36.5',
        unitCostUsd: null,
        unitCostLocal: null,
        roundingRuleCashBs: 0,
        isCustomPrice: false,
      },
    ],
    payments: [
      {
        paymentMethodName: 'Cash USD',
        amount: '1',
        amountBsS: '36.5',
        exchangeRate: '36.5',
        referenceNumber: null,
        currencyCode: 'USD',
        originalAmount: '1',
      },
    ],
    movements: [
      {
        syncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2e002',
        productSyncId: product.syncId,
        quantityChange: '-1',
        reason: 'Venta sync',
        movementDateUtc: NOW,
      },
    ],
    outbox: {
      clientChangeId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2e003',
      payloadJson: JSON.stringify({ saleSyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2e001' }),
    },
  };
  await store.saveOfflineSale(sale);

  const hub = new FakeHub();
  hub.pushHandler = (request) =>
    (request.changes ?? []).map((change: any) => ({
      clientChangeId: change.clientChangeId,
      status: 'applied',
      result:
        change.entityType === 'Sale'
          ? { saleId: 9, invoiceNumber: 55, businessDay: '2026-12-10', status: 'applied' }
          : null,
    }));

  const engine = new SyncEngine(store, () => new Date(NOW));
  await engine.sync(hub.asApi(), DEVICE);

  assert.equal(hub.pushRequests.length, 2);
  assert.deepEqual(
    hub.pushRequests[0].changes.map((change) => change.entityType),
    ['Product'],
  );
  assert.deepEqual(
    hub.pushRequests[1].changes.map((change) => change.entityType),
    ['Sale'],
  );
  const history = await store.getLocalSales({});
  assert.equal(history[0].status, 'confirmed');
  assert.equal(history[0].invoiceNumber, 55);
  assert.equal(history[0].businessDay, '2026-12-10');
});

test('a SKU merge retargets the local product and pending price before phase two', async () => {
  await store.applySnapshot(snapshotData());
  const created = await store.createProduct(
    {
      sku: 'M-1',
      name: 'Merge',
      description: '',
      isActive: true,
      isFractional: false,
      unitOfMeasure: 'Und',
      hasWholesale: false,
      minWholesaleQuantity: '6',
      conversionFactor: '1',
      groupKey: null,
      parentSyncId: null,
      lowStockThreshold: '0',
      priceRetailUsd: '1',
      priceWholesaleUsd: '1',
      profitMarginRetail: '0',
      profitMarginWholesale: '0',
      roundingRuleUsd: 0,
      roundingRuleCashBs: 0,
    },
    [],
  );
  await store.updateProduct(
    created.localId,
    {
      sku: 'M-1',
      name: 'Merge',
      description: '',
      isActive: true,
      isFractional: false,
      unitOfMeasure: 'Und',
      hasWholesale: false,
      minWholesaleQuantity: '6',
      conversionFactor: '1',
      groupKey: null,
      parentSyncId: null,
      lowStockThreshold: '0',
      priceRetailUsd: '2',
      priceWholesaleUsd: '2',
      profitMarginRetail: '0',
      profitMarginWholesale: '0',
      roundingRuleUsd: 0,
      roundingRuleCashBs: 0,
    },
    [],
  );
  const globalId = '01932d8e-7a10-7cc4-9d2f-1c1a44f2ff00';
  const hub = new FakeHub();
  hub.pushHandler = (request) =>
    (request.changes ?? []).map((change: any) => ({
      clientChangeId: change.clientChangeId,
      status: 'applied',
      result:
        change.entityType === 'Product'
          ? { merged: true, globalSyncId: globalId, sku: 'M-1', productSyncId: globalId }
          : null,
    }));

  const engine = new SyncEngine(store, () => new Date(NOW));
  await engine.sync(hub.asApi(), DEVICE);

  assert.equal(await store.getProductBySyncId(created.syncId), null);
  assert.ok(await store.getProductBySyncId(globalId));
  const priceRequest = hub.pushRequests[1].changes.find((change) => change.entityType === 'ProductPriceVersion');
  assert.equal((priceRequest?.payload as Record<string, unknown>).productSyncId, globalId);
});

test('checksum mismatch aborts the snapshot without applying it', async () => {
  const hub = new FakeHub();
  const page = snapshotPage(snapshotFixture().products ?? []);
  page.data.checksum = 'deadbeef';
  hub.pages = [page];

  const engine = new SyncEngine(store, () => new Date(NOW));
  await assert.rejects(() => engine.sync(hub.asApi(), DEVICE), SnapshotIntegrityError);
  assert.equal((await store.getSnapshotState()).hasSnapshot, false);
});

test('transport failure keeps pending work and records the sync error', async () => {
  await store.applySnapshot(snapshotData());
  const hub = new FakeHub();
  hub.getActivePaymentMethods = async () => {
    throw new HubUnavailableError('sin red');
  };

  const engine = new SyncEngine(store, () => new Date(NOW));
  await assert.rejects(() => engine.sync(hub.asApi(), DEVICE), HubUnavailableError);
  assert.equal((await store.getSnapshotState()).lastError, 'sin red');
});

test('backoff doubles up to five minutes', () => {
  assert.equal(backoffDelayMs(0), 0);
  assert.equal(backoffDelayMs(1), 30_000);
  assert.equal(backoffDelayMs(2), 60_000);
  assert.equal(backoffDelayMs(5), 300_000);
  assert.equal(backoffDelayMs(10), 300_000);
});
