import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import {
  CONNECTION_INTERRUPTED_MESSAGE,
  api,
  apiFetch,
  createRequestSignal,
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

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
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

  it('2. apiFetch applies the resolved timeout and aborts with TimeoutError', async (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    try {
      // Helper contract: the timer aborts with the TimeoutError identity, and cleanup clears it.
      const timed = createRequestSignal(15000, null);
      t.mock.timers.tick(14999);
      assert.strictEqual(timed.signal.aborted, false);
      t.mock.timers.tick(1);
      assert.strictEqual(timed.signal.aborted, true);
      assert.strictEqual(timed.signal.reason?.name, 'TimeoutError');
      timed.cleanup();

      const cleared = createRequestSignal(15000, null);
      cleared.cleanup();
      t.mock.timers.tick(15001);
      assert.strictEqual(cleared.signal.aborted, false);

      // Caller cancellation propagates its reason through the request signal.
      const caller = new AbortController();
      const combined = createRequestSignal(15000, caller.signal);
      caller.abort();
      assert.strictEqual(combined.signal.aborted, true);
      assert.strictEqual(combined.signal.reason?.name, 'AbortError');
      combined.cleanup();

      // apiFetch plumbing: heavy financial POST uses 45 s, regular reads use 15 s.
      let longAborted = false;
      globalThis.fetch = (url, config) => new Promise((resolve, reject) => {
        config.signal.addEventListener('abort', () => {
          longAborted = true;
          reject(config.signal.reason);
        }, { once: true });
      });

      const longCall = apiFetch('/api/sales/9/complete', { method: 'POST', body: '{}' });
      t.mock.timers.tick(14999);
      assert.strictEqual(longAborted, false);
      t.mock.timers.tick(1);
      assert.strictEqual(longAborted, false);
      t.mock.timers.tick(29999);
      assert.strictEqual(longAborted, false);
      t.mock.timers.tick(1);
      assert.strictEqual(longAborted, true);
      await assert.rejects(longCall, (err) => err.name === 'TimeoutError');

      let shortAborted = false;
      globalThis.fetch = (url, config) => new Promise((resolve, reject) => {
        config.signal.addEventListener('abort', () => {
          shortAborted = true;
          reject(config.signal.reason);
        }, { once: true });
      });

      const shortCall = apiFetch('/api/products', { method: 'GET' });
      t.mock.timers.tick(14999);
      assert.strictEqual(shortAborted, false);
      t.mock.timers.tick(1);
      assert.strictEqual(shortAborted, true);
      await assert.rejects(shortCall, (err) => err.name === 'TimeoutError');
    } finally {
      t.mock.timers.reset();
    }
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

describe('api.js — method retry policy (S5)', () => {
  let originalFetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  it('DELETE without Idempotency-Key is not retried on 503', async () => {
    let calls = 0;
    globalThis.fetch = async () => {
      calls += 1;
      return jsonResponse({ message: 'backend unavailable' }, 503);
    };

    await assert.rejects(api.delete('/api/products/9'), (err) => err.status === 503);

    assert.strictEqual(calls, 1);
  });

  it('DELETE carrying a non-empty Idempotency-Key is retried once', async () => {
    let calls = 0;
    globalThis.fetch = async () => {
      calls += 1;
      return calls === 1
        ? jsonResponse({ message: 'backend unavailable' }, 503)
        : jsonResponse({ ok: true });
    };

    const result = await apiFetch('/api/products/9', {
      method: 'DELETE',
      headers: { 'Idempotency-Key': 'delete-product-9' },
    });

    assert.strictEqual(calls, 2);
    assert.deepStrictEqual(result, { ok: true });
  });

  it('HEAD is retried like GET', async () => {
    let calls = 0;
    globalThis.fetch = async () => {
      calls += 1;
      return calls === 1 ? jsonResponse({}, 504) : jsonResponse({ ok: true });
    };

    const result = await apiFetch('/api/health', { method: 'HEAD' });

    assert.strictEqual(calls, 2);
    assert.deepStrictEqual(result, { ok: true });
  });
});
