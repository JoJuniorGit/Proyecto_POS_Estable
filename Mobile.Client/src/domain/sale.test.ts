import assert from 'node:assert/strict';
import { test } from 'node:test';
import type { Product } from '../db/store';
import { addItem, completeSale, createDraft, previewPayments, setPriceList } from './sale';
import { deterministicRandom } from '../test/fixtures';

const product = (overrides: Partial<Product> = {}): Product => ({
  localId: 1,
  syncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2b001',
  sku: 'A-001',
  name: 'Harina',
  description: '',
  isActive: true,
  isDeleted: false,
  isFractional: false,
  hasWholesale: true,
  isCashAdvance: false,
  isGroupHeader: false,
  isStockShared: false,
  hasIndependentPricing: false,
  unitOfMeasure: 'Und',
  minWholesaleQuantity: '6',
  conversionFactor: '1',
  groupKey: null,
  parentSyncId: null,
  stockQuantity: '10',
  reservedQuantity: '0',
  lowStockThreshold: '0',
  priceUsd: '10',
  priceRetailUsd: '10',
  priceWholesaleUsd: '8.5',
  priceBsS: '365',
  profitMarginRetail: '30',
  profitMarginWholesale: '25',
  roundingRuleUsd: 0,
  roundingRuleCashBs: 0,
  activePriceVersionSyncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2b101',
  activePriceVersionNumber: 1,
  activeEffectiveAtUtc: '2026-12-01T00:00:00Z',
  activeCreatedAtUtc: '2026-12-01T00:00:00Z',
  createdAtUtc: '2026-12-01T00:00:00Z',
  updatedAtUtc: '2026-12-01T00:00:00Z',
  categoryIds: [],
  categoryNames: [],
  ...overrides,
});

const options = { allowCustomPrice: false, defaultCashRule: 0, neverRoundDown: true };

test('retail sale computes USD and Bs.S with the snapshot rate', () => {
  const draft = createDraft({ syncId: 'draft-1', rate: '36.5', cashierId: 1 });
  const sale = addItem(draft, product(), 2, options);
  assert.equal(sale.lines[0].unitPrice.toFixed(2), '10.00');
  assert.equal(sale.lines[0].unitPriceBsS.toFixed(2), '365.00');
  assert.equal(sale.subtotal.toFixed(2), '20.00');
  assert.equal(sale.totalUsd.toFixed(2), '20.00');
  assert.equal(sale.totalBsS.toFixed(2), '730.00');
});

test('wholesale list applies only when the quantity reaches the threshold', () => {
  const draft = setPriceList(createDraft({ syncId: 'draft-2', rate: '36.5', cashierId: 1 }), 'Wholesale');
  const below = addItem(draft, product(), 5, options);
  assert.equal(below.lines[0].unitPrice.toFixed(2), '10.00');
  const atThreshold = addItem(below, product(), 1, options);
  assert.equal(atThreshold.lines[0].unitPrice.toFixed(2), '8.50');
  assert.equal(atThreshold.lines[0].isWholesaleApplied, true);
});

test('manual price is role-gated and separate from the catalog line', () => {
  const draft = createDraft({ syncId: 'draft-3', rate: '36.5', cashierId: 1 });
  assert.throws(() => addItem(draft, product(), 1, { ...options, customUnitPriceUsd: '5' }), /administrador/i);
  const admin = addItem(draft, product(), 1, {
    ...options,
    allowCustomPrice: true,
    customUnitPriceUsd: '5',
  });
  assert.equal(admin.lines[0].unitPrice.toFixed(2), '5.00');
  assert.equal(admin.lines[0].isCustomPrice, true);
  const both = addItem(admin, product(), 1, options);
  assert.equal(both.lines.length, 2);
});

test('mixed payment covers the dual total and returns cross-currency change', () => {
  const draft = addItem(createDraft({ syncId: 'draft-4', rate: '36.5', cashierId: 1 }), product(), 2, options);
  const preview = previewPayments(draft, [
    { methodName: 'Cash USD', currencyCode: 'USD', amount: '10' },
    { methodName: 'Cash BsS', currencyCode: 'VES', amount: '400' },
  ]);
  assert.equal(preview.isFullyPaid, true);
  assert.equal(preview.paidUsd.toFixed(2), '20.96');
  assert.equal(preview.paidBsS.toFixed(2), '765.00');
  assert.equal(preview.remainingUsd.toFixed(2), '0.00');
  assert.equal(preview.changeBsS.toFixed(2), '35.00');
  assert.equal(preview.changeUsd.toFixed(2), '0.96');
  assert.equal(preview.payments[1].currencyCode, 'VES');
  assert.equal(preview.payments[1].referenceNumber, null);
});

test('underpayment is rejected and completion requires full coverage', () => {
  const draft = addItem(createDraft({ syncId: 'draft-5', rate: '36.5', cashierId: 1 }), product(), 2, options);
  const preview = previewPayments(draft, [{ methodName: 'Cash BsS', currencyCode: 'VES', amount: '100' }]);
  assert.equal(preview.isFullyPaid, false);
  assert.equal(preview.remainingUsd.toFixed(2), '17.26');
  assert.throws(
    () =>
      completeSale({
        draft,
        preview,
        businessDay: '2026-12-09',
        occurredAtUtc: '2026-12-09T12:00:00Z',
        random: deterministicRandom(3),
        cashierId: 1,
      }),
    /no cubre/i,
  );
});

test('completed sale payload satisfies the hub invariants and never sends cost', () => {
  const draft = addItem(createDraft({ syncId: 'draft-6', rate: '36.5', cashierId: 1 }), product(), 2, options);
  const preview = previewPayments(draft, [{ methodName: 'Cash USD', currencyCode: 'USD', amount: '20' }]);
  const sale = completeSale({
    draft,
    preview,
    businessDay: '2026-12-09',
    occurredAtUtc: '2026-12-09T12:00:00Z',
    random: deterministicRandom(4),
    cashierId: 1,
  });
  const payload = JSON.parse(sale.outbox.payloadJson) as Record<string, unknown>;
  assert.equal(payload.businessDay, '2026-12-09');
  assert.equal(payload.saleType, 'Merchandise');
  assert.equal(payload.subtotal, 20);
  assert.equal(payload.totalUsd, 20);
  assert.equal(payload.totalBsS, 730);
  assert.equal(payload.finalPaidAmountBsS, 730);
  const items = payload.items as Array<Record<string, unknown>>;
  assert.equal(items[0].subtotal, 20);
  assert.equal(items[0].unitPriceBsS, 365);
  assert.equal(items[0].unitCostUsd, null);
  assert.equal(items[0].priceVersionSyncId, '01932d8e-7a10-7cc4-9d2f-1c1a44f2b101');
  const movements = payload.movements as Array<Record<string, unknown>>;
  assert.equal(movements.length, 1);
  assert.equal(movements[0].quantityChange, -2);
  const payments = payload.payments as Array<Record<string, unknown>>;
  assert.equal(payments[0].amount, 20);
  assert.equal(payments[0].amountBsS, 730);
  assert.equal(sale.items[0].quantity, '2');
});

test('fractional quantities round to three decimals, integers never go below one', () => {
  const fractional = product({ isFractional: true });
  const draft = addItem(createDraft({ syncId: 'draft-7', rate: '36.5', cashierId: 1 }), fractional, '0.5555', options);
  assert.equal(draft.lines[0].quantity.toFixed(3), '0.556');
  const whole = addItem(createDraft({ syncId: 'draft-8', rate: '36.5', cashierId: 1 }), product(), '0.2', options);
  assert.equal(whole.lines[0].quantity.toFixed(0), '1');
});

test('previewPayments suma la linea cobrable de deuda al total y exige cobertura completa', () => {
  const draft = addItem(createDraft({ syncId: 'draft-debt', rate: '36.5', cashierId: 1 }), product(), 1, options);
  const preview = previewPayments(draft, [{ methodName: 'Cash USD', currencyCode: 'USD', amount: '25' }], {
    totalUsd: '15',
    totalBsS: '547.5',
  });
  assert.equal(preview.totalUsd.toFixed(2), '25.00');
  assert.equal(preview.totalBsS.toFixed(2), '912.50');
  assert.equal(preview.isFullyPaid, true);
  assert.equal(preview.remainingUsd.toFixed(2), '0.00');

  const partial = previewPayments(draft, [{ methodName: 'Cash USD', currencyCode: 'USD', amount: '20' }], {
    totalUsd: '15',
    totalBsS: '547.5',
  });
  assert.equal(partial.isFullyPaid, false);
  assert.equal(partial.remainingUsd.toFixed(2), '5.00');
});

