import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import {
  CONNECTION_INTERRUPTED_MESSAGE,
  api,
  apiFetch,
  isUncertainRequestError,
  mapNetworkError,
  resolveRequestTimeoutMs,
} from './api.js';

function jsonResponse(payload, status = 200) {
  return {
    ok: status >= 200 && status < 300,
    status,
    statusText: status === 200 ? 'OK' : 'Error',
    headers: { get: () => 'application/json' },
    text: async () => JSON.stringify(payload),
    json: async () => payload,
  };
}

describe('api.js — timeoutMs y reintento de red (13A / S15)', () => {
  let originalFetch;
  let originalTimeout;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
    originalTimeout = AbortSignal.timeout;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    AbortSignal.timeout = originalTimeout;
  });

  it('1. resolveRequestTimeoutMs honors the per-call override and the financial defaults', () => {
    assert.strictEqual(resolveRequestTimeoutMs('/api/sales/5/complete', 3000), 3000);
    assert.strictEqual(resolveRequestTimeoutMs('/api/sales/5/complete'), 45000);
    assert.strictEqual(resolveRequestTimeoutMs('/api/sales/5/complete-credit'), 45000);
    assert.strictEqual(resolveRequestTimeoutMs('/api/sales/5/payments/batch'), 45000);
    assert.strictEqual(resolveRequestTimeoutMs('/api/shifts/close'), 45000);
    assert.strictEqual(resolveRequestTimeoutMs('/api/sales-returns/sales/5', null, 'POST'), 45000);
    assert.strictEqual(resolveRequestTimeoutMs('/api/sales-returns/sales/5', null, 'GET'), 15000);
    assert.strictEqual(resolveRequestTimeoutMs('/api/products'), 15000);
  });

  it('2. apiFetch passes the endpoint timeout to AbortSignal.timeout', async () => {
    const seen = [];
    AbortSignal.timeout = (ms) => {
      seen.push(ms);
      return new AbortController().signal;
    };
    globalThis.fetch = async () => jsonResponse({ ok: true });

    await apiFetch('/api/sales/9/complete', { method: 'POST', body: '{}' });
    await apiFetch('/api/products', { method: 'GET' });

    assert.deepStrictEqual(seen, [45000, 15000]);
  });

  it('3. a fetch TypeError retries exactly once for a POST carrying Idempotency-Key', async (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    try {
      let calls = 0;
      globalThis.fetch = async () => {
        calls += 1;
        if (calls === 1) throw new TypeError('Failed to fetch');
        return jsonResponse({ invoiceNumber: 12 });
      };

      const pending = apiFetch('/api/sales/9/complete', {
        method: 'POST',
        body: '{}',
        headers: { 'Idempotency-Key': 'same-attempt-key' },
      });

      for (let i = 0; i < 4; i += 1) await Promise.resolve();
      t.mock.timers.tick(999);
      for (let i = 0; i < 4; i += 1) await Promise.resolve();
      assert.strictEqual(calls, 1);

      t.mock.timers.tick(1);
      const result = await pending;

      assert.strictEqual(calls, 2);
      assert.deepStrictEqual(result, { invoiceNumber: 12 });
    } finally {
      t.mock.timers.reset();
    }
  });

  it('4. a fetch TypeError without Idempotency-Key is NOT retried and maps to the Spanish message', async () => {
    let calls = 0;
    globalThis.fetch = async () => {
      calls += 1;
      throw new TypeError('Failed to fetch');
    };

    await assert.rejects(
      api.post('/api/sales/9/complete', { amount: 1 }),
      (err) => {
        assert.strictEqual(err.message, CONNECTION_INTERRUPTED_MESSAGE);
        assert.strictEqual(err.isNetworkError, true);
        return true;
      }
    );
    assert.strictEqual(calls, 1);
  });

  it('5. GET retries a transient TypeError once (idempotent read)', async (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    try {
      let calls = 0;
      globalThis.fetch = async () => {
        calls += 1;
        if (calls === 1) throw new TypeError('network down');
        return jsonResponse([{ id: 1 }]);
      };

      const pending = api.get('/api/products');

      for (let i = 0; i < 4; i += 1) await Promise.resolve();
      t.mock.timers.tick(999);
      for (let i = 0; i < 4; i += 1) await Promise.resolve();
      assert.strictEqual(calls, 1);

      t.mock.timers.tick(1);
      const rows = await pending;

      assert.deepStrictEqual(rows, [{ id: 1 }]);
      assert.strictEqual(calls, 2);
    } finally {
      t.mock.timers.reset();
    }
  });

  it('6. TimeoutError and AbortError map to the exact Spanish message without retrying', async () => {
    for (const name of ['TimeoutError', 'AbortError']) {
      let calls = 0;
      globalThis.fetch = async () => {
        calls += 1;
        throw new DOMException('transport failure', name);
      };

      await assert.rejects(
        apiFetch('/api/sales/9/complete', {
          method: 'POST',
          body: '{}',
          headers: { 'Idempotency-Key': 'key-1' },
        }),
        (err) => {
          assert.strictEqual(err.message, CONNECTION_INTERRUPTED_MESSAGE);
          assert.strictEqual(err.name, name);
          return true;
        }
      );
      assert.strictEqual(calls, 1, `${name} must not be retried`);
    }
  });

  it('7. mapNetworkError leaves backend errors untouched and flags 422 as uncertain', () => {
    const backendError = new Error('Saldo insuficiente');
    backendError.status = 400;
    assert.strictEqual(mapNetworkError(backendError), backendError);
    assert.strictEqual(isUncertainRequestError(backendError), false);

    const validation = new Error('Idempotency payload mismatch');
    validation.status = 422;
    assert.strictEqual(isUncertainRequestError(validation), true);
    assert.strictEqual(isUncertainRequestError({ name: 'TimeoutError' }), true);
  });
});
