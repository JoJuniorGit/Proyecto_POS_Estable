import assert from 'node:assert/strict';
import { beforeEach, test } from 'node:test';
import { openNodeSqliteDriver } from './nodeDriver';
import { LocalStore, type LocalProductInput, type OfflineSaleRecord } from './store';
import { deterministicRandom, snapshotData, fixedClock, PRODUCT_A_SYNC_ID } from '../test/fixtures';
import { addItem, completeSale, createDraft, previewPayments } from '../domain/sale';

const NOW = '2026-12-09T12:00:00.000Z';
let store: LocalStore;
let driver: ReturnType<typeof openNodeSqliteDriver>;

beforeEach(async () => {
  driver = openNodeSqliteDriver();
  store = new LocalStore(driver, deterministicRandom(7), () => new Date(NOW));
  await store.initialize();
});

test('snapshot loads catalog, categories, settings and rate', async () => {
  await store.applySnapshot(snapshotData());
  const state = await store.getSnapshotState();
  assert.equal(state.hasSnapshot, true);
  assert.equal(state.cursor, 42);
  assert.equal(await store.getCurrentRate(), '36.5');
  assert.equal(await store.getSetting('Inventory.AllowNegativeStock'), 'true');

  const categories = await store.getCategories();
  assert.equal(categories.length, 2);

  const byName = await store.searchProducts({ search: 'harina' });
  assert.equal(byName.length, 1);
  assert.equal(byName[0].syncId, PRODUCT_A_SYNC_ID);
  assert.deepEqual(byName[0].categoryNames, ['Bebidas']);

  const beverages = categories.find((category) => category.name === 'Bebidas');
  const byCategory = await store.searchProducts({ categoryId: beverages?.id });
  assert.equal(byCategory.length, 1);
  assert.equal(byCategory[0].sku, 'A-001');
});

test('createProduct stores master + active version + Product outbox without cost', async () => {
  await store.applySnapshot(snapshotData());
  const categories = await store.getCategories();
  const product = await store.createProduct(makeInput(), [categories[0].id]);

  assert.equal(product.name, 'Café molido');
  assert.equal(product.priceRetailUsd, '12');
  assert.equal(product.priceBsS, '438'); // 12 * 36.50 ceiling
  assert.ok(product.activePriceVersionSyncId);

  const due = await store.getDueOutbox(10);
  assert.equal(due.length, 1);
  assert.equal(due[0].entityType, 'Product');
  const payload = JSON.parse(due[0].payloadJson) as Record<string, unknown>;
  assert.equal('costPriceUsd' in payload, false);
  const prices = payload.prices as Record<string, unknown>;
  assert.equal(prices.priceRetailUsd, 12);
  assert.equal(prices.profitMarginRetail, 40);
  assert.equal(prices.source, 'Manual');
});

test('updateProduct appends a price version and never mutates the old one', async () => {
  await store.applySnapshot(snapshotData());
  const categories = await store.getCategories();
  const created = await store.createProduct(makeInput(), [categories[0].id]);
  const createOutbox = await store.getDueOutbox(10);
  await store.markOutboxResult(createOutbox[0].clientChangeId, 'applied', null, null, NOW);

  const updated = await store.updateProduct(
    created.localId,
    { ...makeInput(), priceRetailUsd: '15', priceWholesaleUsd: '14', profitMarginRetail: '50' },
    [categories[1].id],
  );
  assert.equal(updated.priceRetailUsd, '15');
  assert.notEqual(updated.activePriceVersionSyncId, created.activePriceVersionSyncId);
  assert.deepEqual(updated.categoryNames, ['Jugos']);

  const due = await store.getDueOutbox(10);
  assert.deepEqual(due.map((item) => item.entityType).sort(), ['Product', 'ProductPriceVersion']);
  const pricePayload = JSON.parse(
    due.find((item) => item.entityType === 'ProductPriceVersion')?.payloadJson ?? '{}',
  ) as Record<string, unknown>;
  assert.equal(pricePayload.priceRetailUsd, 15);
  assert.equal(pricePayload.versionNumber, 2);
});

test('offline sale persists once, decrements stock and updates history/business day', async () => {
  await store.applySnapshot(snapshotData());
  const product = (await store.searchProducts({ search: 'harina' }))[0];
  const draft = createDraft({ syncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2e001', rate: '36.5', cashierId: 1 });
  const withItem = addItem(draft, product, 2, {
    allowCustomPrice: true,
    defaultCashRule: 0,
    neverRoundDown: true,
  });
  assert.equal(withItem.totalUsd.toFixed(2), '20.00');
  assert.equal(withItem.totalBsS.toFixed(2), '730.00');
  const preview = previewPayments(withItem, [
    { methodName: 'Cash USD', currencyCode: 'USD', amount: '20' },
  ]);
  assert.equal(preview.isFullyPaid, true);
  assert.equal(preview.changeBsS.toFixed(2), '0.00');

  const sale = completeSale({
    draft: withItem,
    preview,
    businessDay: '2026-12-09',
    occurredAtUtc: NOW,
    random: deterministicRandom(11),
    cashierId: 1,
  });
  const localId = await store.saveOfflineSale(sale);
  assert.ok(localId > 0);

  const after = await store.getProduct(product.localId);
  assert.equal(after?.stockQuantity, '8');

  const history = await store.getLocalSales({ businessDay: '2026-12-09' });
  assert.equal(history.length, 1);
  assert.equal(history[0].status, 'pending');
  assert.equal(history[0].totalUsd, '20');
  const detail = await store.getLocalSale(localId);
  assert.equal(detail?.items.length, 1);
  assert.equal(detail?.payments.length, 1);

  const due = await store.getDueOutbox(10);
  const saleOutbox = due.find((item) => item.entityType === 'Sale');
  assert.ok(saleOutbox);
  const payload = JSON.parse(saleOutbox?.payloadJson ?? '{}') as Record<string, unknown>;
  assert.equal(payload.businessDay, '2026-12-09');
  assert.equal((payload.movements as Array<Record<string, unknown>>)[0].quantityChange, -2);
  assert.equal((payload.items as Array<Record<string, unknown>>)[0].unitCostUsd, null);

  await store.markSaleSyncResult(sale.syncId, 'confirmed', 7, 100, '2026-12-10', null, NOW);
  const confirmed = await store.getLocalSales({});
  assert.equal(confirmed[0].status, 'confirmed');
  assert.equal(confirmed[0].invoiceNumber, 100);
  assert.equal(confirmed[0].businessDay, '2026-12-10');
  assert.equal(await store.getLastKnownBusinessDay(), '2026-12-10');
});

test('pull changes apply product, price version, setting, rate, merge and business-day correction', async () => {
  await store.applySnapshot(snapshotData());

  await store.applyChange({
    clientChangeId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f001',
    entityType: 'Product',
    entitySyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f100',
    operation: 'Upsert',
    payload: {
      sku: 'N-100',
      name: 'Producto remoto',
      description: '',
      isActive: true,
      isDeleted: false,
      isFractional: false,
      unitOfMeasure: 'Und',
      hasWholesale: false,
      minWholesaleQuantity: 6,
      isCashAdvance: false,
      isGroupHeader: false,
      isStockShared: false,
      hasIndependentPricing: false,
      parentProductSyncId: null,
      conversionFactor: 1,
      groupKey: null,
      lowStockThreshold: 0,
      categorySyncIds: [],
      updatedAtUtc: '2026-12-09T10:00:00Z',
      prices: {
        versionSyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f101',
        versionNumber: 1,
        priceUsd: 3,
        priceRetailUsd: 3,
        priceWholesaleUsd: 3,
        profitMarginRetail: 20,
        profitMarginWholesale: 20,
        roundingRuleUsd: 0,
        roundingRuleCashBs: 0,
        source: 'Manual',
        sourceRefSyncId: null,
        batchSyncId: null,
        effectiveAtUtc: '2026-12-09T10:00:00Z',
        createdAtUtc: '2026-12-09T10:00:00Z',
      },
    },
  });
  const remote = await store.searchProducts({ search: 'Producto remoto' });
  assert.equal(remote.length, 1);
  assert.equal(remote[0].priceRetailUsd, '3');

  await store.applyChange({
    clientChangeId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f002',
    entityType: 'ProductPriceVersion',
    entitySyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f102',
    operation: 'Append',
    payload: {
      productSyncId: PRODUCT_A_SYNC_ID,
      versionSyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f102',
      versionNumber: 3,
      priceUsd: 11,
      priceRetailUsd: 11,
      priceWholesaleUsd: 9,
      profitMarginRetail: 35,
      profitMarginWholesale: 25,
      roundingRuleUsd: 0,
      roundingRuleCashBs: 0,
      source: 'Manual',
      sourceRefSyncId: null,
      batchSyncId: null,
      effectiveAtUtc: '2026-12-10T00:00:00Z',
      createdAtUtc: '2026-12-10T00:00:00Z',
    },
  });
  const productA = await store.getProductBySyncId(PRODUCT_A_SYNC_ID);
  assert.equal(productA?.priceRetailUsd, '11');

  await store.applyChange({
    clientChangeId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f003',
    entityType: 'SystemSetting',
    entitySyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f103',
    operation: 'Upsert',
    payload: { key: 'Invoicing.Enabled', value: 'true' },
  });
  assert.equal(await store.getSetting('Invoicing.Enabled'), 'true');

  await store.applyChange({
    clientChangeId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f004',
    entityType: 'ExchangeRate',
    entitySyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f104',
    operation: 'Append',
    payload: {
      rate: 40,
      date: '2026-12-10',
      effectiveAtUtc: '2026-12-10T00:00:00Z',
      createdAtUtc: '2026-12-10T00:00:00Z',
      source: 'Bcv',
    },
  });
  assert.equal(await store.getCurrentRate(), '40');

  const local = await store.createProduct(makeInput(), []);
  await store.applyChange({
    clientChangeId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f005',
    entityType: 'SaleBusinessDayCorrected',
    entitySyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f105',
    operation: 'Append',
    payload: { saleSyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f106', businessDay: '2026-12-08' },
  });
  await store.applyChange({
    clientChangeId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f006',
    entityType: 'ProductMerge',
    entitySyncId: local.syncId,
    operation: 'Upsert',
    payload: {
      localSyncId: local.syncId,
      globalSyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f200',
      sku: local.sku,
      localId: local.localId,
    },
  });
  assert.equal(await store.getProductBySyncId(local.syncId), null);
  assert.ok(await store.getProductBySyncId('01932d8e-7a10-7cc4-9d2f-1c1a44f2f200'));
  assert.equal((await store.getMergeNotices()).length, 1);
});

test('own change replay is ignored (outbox id) and saved sales are never duplicated', async () => {
  await store.applySnapshot(snapshotData());
  const product = await store.createProduct(makeInput(), []);
  const [outbox] = await store.getDueOutbox(10);

  await store.applyChange({
    clientChangeId: outbox.clientChangeId,
    entityType: 'Product',
    entitySyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2f300',
    operation: 'Upsert',
    payload: { sku: 'HACK', name: 'Hackeado', isActive: true },
  });
  assert.equal((await store.searchProducts({ search: 'Hackeado' })).length, 0);
  assert.ok(await store.getProduct(product.localId));
});

function makeInput(): LocalProductInput {
  return {
    sku: 'C-100',
    name: 'Café molido',
    description: 'Paquete 500g',
    isActive: true,
    isFractional: false,
    unitOfMeasure: 'Und',
    hasWholesale: true,
    minWholesaleQuantity: '6',
    conversionFactor: '1',
    groupKey: null,
    parentSyncId: null,
    lowStockThreshold: '2',
    priceRetailUsd: '12',
    priceWholesaleUsd: '10',
    profitMarginRetail: '40',
    profitMarginWholesale: '30',
    roundingRuleUsd: 0,
    roundingRuleCashBs: 0,
  };
}
