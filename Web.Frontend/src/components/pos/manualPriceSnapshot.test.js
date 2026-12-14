import test from 'node:test';
import assert from 'node:assert/strict';
import {
  deriveManualPriceValues,
  submitManualPriceItem,
  syncManualPriceOnLocalChange,
} from './manualPriceLogic.js';

const RATE = 937.36;

test('manual price — editing 1000 Bs.S at 937,36 derives 1,0668 USD and keeps 1000 local', () => {
  const synced = syncManualPriceOnLocalChange('1000', { exchangeRate: RATE });
  assert.equal(synced.usdText, '1.0668');
  assert.equal(synced.lastEditedCurrency, 'VES');

  const derived = deriveManualPriceValues({
    usdText: synced.usdText,
    localText: synced.localText,
    exchangeRate: RATE,
    isSingleMode: false,
    quantityText: '1',
    isFractional: false,
    lastEditedCurrency: synced.lastEditedCurrency,
  });

  assert.equal(derived.ok, true);
  assert.equal(derived.unitPriceLocal, 1000);
  assert.equal(derived.unitPriceUsd, 1.0668);
  assert.notEqual(derived.unitPriceLocal, 999.98);
});

test('submitManualPriceItem — dispatches the exact customUnitPriceLocal 1000 (never 999,98)', async () => {
  const derived = deriveManualPriceValues({
    usdText: '1.0668',
    localText: '1000',
    exchangeRate: RATE,
    isSingleMode: false,
    quantityText: '1',
    isFractional: false,
    lastEditedCurrency: 'VES',
  });
  assert.equal(derived.ok, true);

  let capturedArgs = null;
  let resetCalls = 0;
  const idempotencyHolder = {
    getKey: (signature) => `key:${signature}`,
    reset: () => {
      resetCalls += 1;
    },
  };

  const result = await submitManualPriceItem({
    saleId: 7,
    product: { id: 42, name: 'Harina PAN' },
    quantity: derived.quantity,
    unitPriceUsd: derived.unitPriceUsd,
    unitPriceLocal: derived.unitPriceLocal,
    exchangeRate: RATE,
    idempotencyHolder,
    addItemFn: async (...args) => {
      capturedArgs = args;
      return { id: 7, items: [] };
    },
  });

  assert.equal(result.status, 'succeeded');
  assert.equal(resetCalls, 1);
  const customPrices = capturedArgs[6];
  assert.equal(customPrices.customUnitPriceLocal, 1000);
  assert.equal(customPrices.customUnitPriceUsd, 1.0668);
  assert.notEqual(customPrices.customUnitPriceLocal, 999.98);
});
