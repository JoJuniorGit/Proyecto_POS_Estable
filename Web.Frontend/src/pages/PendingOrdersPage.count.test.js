import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  formatPendingCountLabel,
  resolvePendingCount,
} from './PendingOrdersPage.jsx';

describe('PendingOrdersPage counter', () => {
  it('1. never reports 0 when the page brought visible orders', () => {
    assert.strictEqual(resolvePendingCount(0, 1), 1);
    assert.strictEqual(resolvePendingCount(0, 3), 3);
    assert.strictEqual(resolvePendingCount(undefined, 2), 2);
  });

  it('2. keeps the server total when it is positive', () => {
    assert.strictEqual(resolvePendingCount(51, 25), 51);
  });

  it('3. pluralizes 1 pedido / {n} pedidos', () => {
    assert.strictEqual(formatPendingCountLabel(0), '0 pedidos');
    assert.strictEqual(formatPendingCountLabel(1), '1 pedido');
    assert.strictEqual(formatPendingCountLabel(3), '3 pedidos');
  });
});
