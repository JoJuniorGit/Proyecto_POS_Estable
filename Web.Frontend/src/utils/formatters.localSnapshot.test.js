import test from 'node:test';
import assert from 'node:assert/strict';
import { getLineAmounts } from './formatters.js';

test('getLineAmounts — server-first manual snapshot keeps 1000 Bs.S even with quantity 2', () => {
  const amounts = getLineAmounts(
    { unitPrice: 1.0668, unitPriceBsS: 1000, subtotalBsS: 1000, quantity: 2 },
    937.36,
  );

  assert.equal(amounts.unitBsS, 1000);
  assert.equal(amounts.subtotalBsS, 1000);
  assert.notEqual(amounts.unitBsS, 999.98);
  assert.notEqual(amounts.subtotalBsS, 999.98);
});
