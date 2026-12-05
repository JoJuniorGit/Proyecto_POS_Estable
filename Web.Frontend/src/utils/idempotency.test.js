import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  createCheckoutKeyHolder,
  createIdempotentAttemptHolder,
  generateIdempotencyKey,
} from './idempotency.js';

describe('idempotency.js — shared attempt key lifecycle (13A / S11)', () => {
  it('1. generateIdempotencyKey prefixes and produces a safe header value', () => {
    const key = generateIdempotencyKey('ret-exec');
    assert.match(key, /^ret-exec-[A-Za-z0-9-]+$/);
    assert.ok(key.length <= 128, 'backend limit is 128 chars');
    assert.notStrictEqual(generateIdempotencyKey(), generateIdempotencyKey());
  });

  it('2. same payload signature reuses the exact same key', () => {
    const holder = createIdempotentAttemptHolder();
    const signature = JSON.stringify({ saleId: 7, payments: [{ id: 1, amount: 5 }] });

    const first = holder.getKey(signature);
    const retry = holder.getKey(signature);

    assert.strictEqual(first, retry);
    assert.strictEqual(holder.hasPendingKey(), true);
  });

  it('3. changing the signature rotates the key; reset clears key and signature', () => {
    const holder = createIdempotentAttemptHolder();
    const first = holder.getKey('payload-a');
    const rotated = holder.getKey('payload-b');

    assert.notStrictEqual(first, rotated);

    holder.reset();
    assert.strictEqual(holder.hasPendingKey(), false);
    const fresh = holder.getKey('payload-b');
    assert.notStrictEqual(fresh, rotated);
  });

  it('4. createCheckoutKeyHolder remains source-compatible with legacy modals', () => {
    let calls = 0;
    const holder = createCheckoutKeyHolder(() => {
      calls += 1;
      return `uuid-${calls}`;
    });

    assert.strictEqual(holder.getOrCreateKey(), 'uuid-1');
    assert.strictEqual(holder.getOrCreateKey(), 'uuid-1');
    holder.reset();
    assert.strictEqual(holder.getOrCreateKey(), 'uuid-2');
  });
});
