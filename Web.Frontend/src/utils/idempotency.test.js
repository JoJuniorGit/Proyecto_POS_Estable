import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  createCheckoutKeyHolder,
  createIdempotentAttemptHolder,
  generateIdempotencyKey,
  makeUid,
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

  it('5. makeUid produces unique [A-Za-z0-9-]+ IDs under 100 chars and sanitizes prefixes', () => {
    const first = makeUid('pay');
    const second = makeUid('pay');

    assert.match(first, /^pay-[A-Za-z0-9-]+$/);
    assert.ok(first.length < 100);
    assert.notStrictEqual(first, second);
    assert.match(makeUid('  !@#  '), /^id-[A-Za-z0-9-]+$/);
    assert.match(makeUid('cred.cop'), /^cred-cop-[A-Za-z0-9-]+$/);
  });

  it('6. falls back to crypto.getRandomValues without Math.random when randomUUID is unavailable', () => {
    const cryptoDescriptor = Object.getOwnPropertyDescriptor(globalThis, 'crypto');
    const originalCrypto = globalThis.crypto;
    const originalMathRandom = Math.random;

    Object.defineProperty(globalThis, 'crypto', {
      configurable: true,
      value: {
        getRandomValues: (buffer) => originalCrypto.getRandomValues(buffer),
      },
    });
    Math.random = () => {
      throw new Error('Math.random must never be called');
    };

    try {
      const uid1 = makeUid('pay');
      const uid2 = makeUid('pay');
      const idem1 = generateIdempotencyKey('ret-exec');
      const idem2 = generateIdempotencyKey('ret-exec');

      assert.match(uid1, /^pay-[0-9a-f]{32}$/);
      assert.ok(uid1.length < 100);
      assert.notStrictEqual(uid1, uid2);
      assert.match(idem1, /^ret-exec-[0-9a-f]{32}$/);
      assert.notStrictEqual(idem1, idem2);
    } finally {
      Math.random = originalMathRandom;
      if (cryptoDescriptor) {
        Object.defineProperty(globalThis, 'crypto', cryptoDescriptor);
      } else {
        delete globalThis.crypto;
      }
    }
  });

  it('7. throws explicitly instead of falling back to Math.random when Web Crypto is missing', () => {
    const cryptoDescriptor = Object.getOwnPropertyDescriptor(globalThis, 'crypto');
    const originalMathRandom = Math.random;

    Object.defineProperty(globalThis, 'crypto', {
      configurable: true,
      value: undefined,
    });
    Math.random = () => {
      throw new Error('Math.random must never be called');
    };

    try {
      assert.throws(() => makeUid('pay'), /Web Crypto API/);
      assert.throws(() => generateIdempotencyKey('ret-exec'), /Web Crypto API/);
    } finally {
      Math.random = originalMathRandom;
      if (cryptoDescriptor) {
        Object.defineProperty(globalThis, 'crypto', cryptoDescriptor);
      } else {
        delete globalThis.crypto;
      }
    }
  });
});
