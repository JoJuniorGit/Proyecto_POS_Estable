import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import * as apiModule from './api.js';
import { resolveBaseUrl, apiFetch, api, resolvePaginationState } from './api.js';
import { canOfferRecovery, hasOrphanedSnapshot, isSnapshotOwnedByCashier, saveRecoverySnapshot, readRecoverySnapshot } from '../utils/saleRecovery.js';
import { resolveVisiblePendingRecovery } from '../context/CartContext.jsx';

describe('api.js resolveBaseUrl', () => {
  let originalWindow;
  let originalLocalStorage;
  let mockStorage = {};

  beforeEach(() => {
    mockStorage = {};
    originalWindow = global.window;
    originalLocalStorage = global.localStorage;

    global.localStorage = {
      getItem: (key) => mockStorage[key] || null,
      setItem: (key, val) => { mockStorage[key] = String(val); },
      removeItem: (key) => { delete mockStorage[key]; },
      clear: () => { mockStorage = {}; }
    };
  });

  afterEach(() => {
    global.window = originalWindow;
    global.localStorage = originalLocalStorage;
  });

  it('1. Returns http://localhost:5000 when window is undefined', () => {
    global.window = undefined;
    const url = resolveBaseUrl();
    assert.strictEqual(url, 'http://localhost:5000');
  });

  it('2. On Kestrel HTTPS port 5001 returns https origin', () => {
    global.window = {
      location: {
        protocol: 'https:',
        origin: 'https://192.168.1.50:5001',
        hostname: '192.168.1.50',
        port: '5001',
        search: ''
      }
    };

    const url = resolveBaseUrl();
    assert.strictEqual(url, 'https://192.168.1.50:5001');
  });

  it('3. On Kestrel HTTP port 5000 returns http origin', () => {
    global.window = {
      location: {
        protocol: 'http:',
        origin: 'http://192.168.1.50:5000',
        hostname: '192.168.1.50',
        port: '5000',
        search: ''
      }
    };

    const url = resolveBaseUrl();
    assert.strictEqual(url, 'http://192.168.1.50:5000');
  });

  it('4. Security (#1): ignores ?api=http://192.168.1.99:5000&pair=x on Kestrel HTTPS origin without fetching or persisting', async () => {
    const fetchCalls = [];
    const originalFetch = global.fetch;
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return { ok: true, status: 200, json: async () => ({}) };
    };
    global.window = {
      location: {
        protocol: 'https:',
        origin: 'https://192.168.1.50:5001',
        hostname: '192.168.1.50',
        port: '5001',
        search: '?api=http://192.168.1.99:5000&pair=x',
        pathname: '/',
      },
      history: {
        replaceState: () => {},
      },
    };

    try {
      const url = resolveBaseUrl();
      await new Promise((resolve) => setTimeout(resolve, 0));
      assert.strictEqual(url, 'https://192.168.1.50:5001');
      assert.strictEqual(mockStorage['pos_custom_api_url'], undefined);
      assert.strictEqual(fetchCalls.length, 0);
    } finally {
      if (originalFetch) global.fetch = originalFetch; else delete global.fetch;
    }
  });

  it('5. Security (#1): ignores ?api=...&pair=x on non-5000/5001 HTTPS origin, keeping window.location.origin without persistence', async () => {
    const fetchCalls = [];
    const originalFetch = global.fetch;
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return { ok: true, status: 200, json: async () => ({}) };
    };
    global.window = {
      location: {
        protocol: 'https:',
        origin: 'https://pos.tienda.local',
        hostname: 'pos.tienda.local',
        port: '',
        search: '?api=http://192.168.1.99:5000&pair=x',
        pathname: '/',
      },
    };

    try {
      const url = resolveBaseUrl();
      await new Promise((resolve) => setTimeout(resolve, 0));
      assert.strictEqual(url, 'https://pos.tienda.local');
      assert.strictEqual(mockStorage['pos_custom_api_url'], undefined);
      assert.strictEqual(fetchCalls.length, 0);
    } finally {
      if (originalFetch) global.fetch = originalFetch; else delete global.fetch;
    }
  });

  it('6. Security (#1): ignores ?server= and ?backend= query overrides without persisting to localStorage', () => {
    for (const search of [
      '?server=http://192.168.1.99:5000',
      '?server=192.168.1.99:5000&pair=x',
      '?backend=https://192.168.1.99:5001&pair=x',
    ]) {
      mockStorage = {};
      global.window = {
        location: {
          protocol: 'https:',
          origin: 'https://pos.tienda.local',
          hostname: 'pos.tienda.local',
          port: '',
          search,
          pathname: '/',
        },
      };

      const url = resolveBaseUrl();
      assert.strictEqual(url, 'https://pos.tienda.local', `search ${search} must not override origin`);
      assert.strictEqual(mockStorage['pos_custom_api_url'], undefined);
    }
  });

  it('7. Security (#1): ignores ?server=192.168.1.99:5000 on Vite dev port 5173 and resolves to local dev host', () => {
    global.window = {
      location: {
        protocol: 'https:',
        origin: 'https://192.168.1.100:5173',
        hostname: '192.168.1.100',
        port: '5173',
        search: '?server=192.168.1.99:5000&pair=x',
        pathname: '/',
      },
    };

    const url = resolveBaseUrl();
    assert.strictEqual(url, 'https://192.168.1.100:5001');
    assert.strictEqual(mockStorage['pos_custom_api_url'], undefined);
  });

  it('8. Security (#1): ignores pre-existing pos_custom_api_url in localStorage and resolves to window.location.origin', () => {
    mockStorage['pos_custom_api_url'] = 'http://192.168.1.99:5000';
    global.window = {
      location: {
        protocol: 'https:',
        origin: 'https://pos.tienda.local',
        hostname: 'pos.tienda.local',
        port: '',
        search: '',
      },
    };

    const url = resolveBaseUrl();
    assert.strictEqual(url, 'https://pos.tienda.local');
    assert.strictEqual(mockStorage['pos_custom_api_url'], 'http://192.168.1.99:5000');
  });

  it('9. Security (#1): removes the dead setCustomBaseUrl export', () => {
    assert.strictEqual('setCustomBaseUrl' in apiModule, false);
    assert.strictEqual(apiModule.setCustomBaseUrl, undefined);
  });

  it('10. On port 5001 with ?paired=true&pair=<token> (no ?api=) claims against origin, scrubs URL, without persisting or reloading', async () => {
    const calls = [];
    const replaceCalls = [];
    let reloads = 0;
    const originalFetch = global.fetch;
    global.fetch = async (url, config) => {
      calls.push({ url, config });
      return {
        ok: true,
        status: 200,
        headers: { get: () => 'application/json' },
        json: async () => ({ status: 'ok', paired: true }),
        text: async () => ''
      };
    };
    global.window = {
      location: {
        protocol: 'https:',
        origin: 'https://192.168.1.50:5001',
        hostname: '192.168.1.50',
        port: '5001',
        search: '?paired=true&pair=TOK123&thumbprint=AB12',
        pathname: '/',
        hash: '',
        reload: () => { reloads += 1; }
      },
      history: {
        replaceState: (...args) => { replaceCalls.push(args); }
      }
    };

    try {
      const url = resolveBaseUrl();
      assert.strictEqual(url, 'https://192.168.1.50:5001');
      await new Promise((resolve) => setTimeout(resolve, 0));

      assert.strictEqual(calls.length, 1, 'pair token must be claimed exactly once');
      assert.strictEqual(calls[0].url, 'https://192.168.1.50:5001/api/pairing/claim');
      assert.strictEqual(calls[0].config.method, 'POST');
      assert.deepStrictEqual(JSON.parse(calls[0].config.body), { token: 'TOK123' });
      assert.strictEqual(replaceCalls.length, 1, 'pairing params must be scrubbed from the URL');
      assert.strictEqual(replaceCalls[0][2], '/', 'token, paired and thumbprint must not remain in the URL');
      assert.strictEqual(mockStorage['pos_custom_api_url'], undefined, 'must not persist when target equals origin');
      assert.strictEqual(reloads, 0, 'must not force a reload when target equals origin');
    } finally {
      if (originalFetch) global.fetch = originalFetch; else delete global.fetch;
    }
  });

  it('11. On port 5001 a failed pair claim still scrubs pair/paired/thumbprint (token burned, no re-claim loop)', async () => {
    const calls = [];
    const replaceCalls = [];
    let reloads = 0;
    const originalFetch = global.fetch;
    global.fetch = async (url, config) => {
      calls.push({ url, config });
      return {
        ok: false,
        status: 400,
        headers: { get: () => 'application/json' },
        json: async () => ({ message: 'Token de emparejamiento inválido, expirado o ya utilizado.' }),
        text: async () => ''
      };
    };
    global.window = {
      location: {
        protocol: 'https:',
        origin: 'https://192.168.1.50:5001',
        hostname: '192.168.1.50',
        port: '5001',
        search: '?paired=true&pair=TOK123&thumbprint=AB12',
        pathname: '/',
        hash: '',
        reload: () => { reloads += 1; }
      },
      history: {
        replaceState: (...args) => { replaceCalls.push(args); }
      }
    };

    try {
      const url = resolveBaseUrl();
      assert.strictEqual(url, 'https://192.168.1.50:5001');
      await new Promise((resolve) => setTimeout(resolve, 0));

      assert.strictEqual(calls.length, 1, 'pair token claim must be attempted exactly once');
      assert.strictEqual(calls[0].url, 'https://192.168.1.50:5001/api/pairing/claim');
      assert.strictEqual(replaceCalls.length, 1, 'pairing params must be scrubbed even when the claim fails');
      assert.strictEqual(replaceCalls[0][2], '/', 'token, paired and thumbprint must not remain in the URL');
      assert.strictEqual(mockStorage['pos_custom_api_url'], undefined);
      assert.strictEqual(reloads, 0);
    } finally {
      if (originalFetch) global.fetch = originalFetch; else delete global.fetch;
    }
  });

  it('12. On reverse-proxy port 8443 with ?paired=true&pair=<token>&thumbprint=ABC claims against origin and scrubs params', async () => {
    const calls = [];
    const replaceCalls = [];
    const originalFetch = global.fetch;
    global.fetch = async (url, config) => {
      calls.push({ url, config });
      return {
        ok: true,
        status: 200,
        headers: { get: () => 'application/json' },
        json: async () => ({ status: 'ok', paired: true }),
        text: async () => ''
      };
    };
    global.window = {
      location: {
        protocol: 'https:',
        origin: 'https://pos.local:8443',
        hostname: 'pos.local',
        port: '8443',
        search: '?paired=true&pair=TOKEN&thumbprint=ABC',
        pathname: '/',
        hash: '',
        reload: () => {}
      },
      history: {
        replaceState: (...args) => { replaceCalls.push(args); }
      }
    };

    try {
      const url = resolveBaseUrl();
      assert.strictEqual(url, 'https://pos.local:8443');
      await new Promise((resolve) => setTimeout(resolve, 0));

      assert.strictEqual(calls.length, 1, 'pair token must be claimed exactly once on 8443');
      assert.strictEqual(calls[0].url, 'https://pos.local:8443/api/pairing/claim');
      assert.strictEqual(calls[0].config.method, 'POST');
      assert.deepStrictEqual(JSON.parse(calls[0].config.body), { token: 'TOKEN' });
      assert.strictEqual(replaceCalls.length, 1, 'pairing params must be scrubbed from the URL');
      assert.strictEqual(replaceCalls[0][2], '/', 'pair and thumbprint must not remain in the URL');
      assert.strictEqual(mockStorage['pos_custom_api_url'], undefined);
    } finally {
      if (originalFetch) global.fetch = originalFetch; else delete global.fetch;
    }
  });

  it('13. On default HTTPS port (empty port) claims against origin and scrubs pair', async () => {
    const calls = [];
    const replaceCalls = [];
    const originalFetch = global.fetch;
    global.fetch = async (url, config) => {
      calls.push({ url, config });
      return {
        ok: true,
        status: 200,
        headers: { get: () => 'application/json' },
        json: async () => ({ status: 'ok', paired: true }),
        text: async () => ''
      };
    };
    global.window = {
      location: {
        protocol: 'https:',
        origin: 'https://pos.local',
        hostname: 'pos.local',
        port: '',
        search: '?paired=true&pair=TOKEN',
        pathname: '/',
        hash: '',
        reload: () => {}
      },
      history: {
        replaceState: (...args) => { replaceCalls.push(args); }
      }
    };

    try {
      const url = resolveBaseUrl();
      assert.strictEqual(url, 'https://pos.local');
      await new Promise((resolve) => setTimeout(resolve, 0));

      assert.strictEqual(calls.length, 1, 'pair token must be claimed exactly once on default port');
      assert.strictEqual(calls[0].url, 'https://pos.local/api/pairing/claim');
      assert.strictEqual(calls[0].config.method, 'POST');
      assert.deepStrictEqual(JSON.parse(calls[0].config.body), { token: 'TOKEN' });
      assert.strictEqual(replaceCalls.length, 1, 'pairing params must be scrubbed from the URL');
      assert.strictEqual(replaceCalls[0][2], '/', 'pair must not remain in the URL');
      assert.strictEqual(mockStorage['pos_custom_api_url'], undefined);
    } finally {
      if (originalFetch) global.fetch = originalFetch; else delete global.fetch;
    }
  });
});

describe('saleRecovery cashier isolation (#12)', () => {
  const now = 1_700_000_000_000;
  const snapA = { saleId: 42, cashierId: 7, itemCount: 3, status: 'Pending', savedAt: now - 1000 };

  function createMemoryStorage() {
    const store = new Map();
    return {
      getItem: (key) => (store.has(key) ? store.get(key) : null),
      setItem: (key, value) => { store.set(key, String(value)); },
      removeItem: (key) => { store.delete(key); },
      clear: () => { store.clear(); }
    };
  }

  beforeEach(() => {
    globalThis.window = { localStorage: createMemoryStorage(), sessionStorage: createMemoryStorage() };
  });

  afterEach(() => {
    delete globalThis.window;
  });

  it('1. Cashier B is never offered Cashier A snapshot; A is offered it; legacy null-cashier snapshot is offerable to B', () => {
    assert.strictEqual(isSnapshotOwnedByCashier(snapA, 8), false);
    assert.strictEqual(isSnapshotOwnedByCashier(snapA, 7), true);
    assert.strictEqual(isSnapshotOwnedByCashier({ ...snapA, cashierId: '7' }, 7), true, 'string/number ids must compare equal');
    assert.strictEqual(canOfferRecovery(snapA, now, 8), false);
    assert.strictEqual(canOfferRecovery(snapA, now, 7), true);
    assert.strictEqual(canOfferRecovery({ ...snapA, cashierId: null }, now, 8), true, 'legacy null snapshots stay offerable');
  });

  it('2. hasOrphanedSnapshot hides A snapshot from B without deleting it, and A still sees it afterwards', () => {
    saveRecoverySnapshot({ saleId: 42, cashierId: 7, itemCount: 3, status: 'Pending' });

    assert.strictEqual(hasOrphanedSnapshot(Date.now(), 8), false, 'B must never see A crashed cart');
    const stored = readRecoverySnapshot();
    assert.ok(stored, 'B checks must not delete A snapshot from localStorage');
    assert.strictEqual(stored.saleId, 42);
    assert.strictEqual(stored.cashierId, 7);
    assert.strictEqual(hasOrphanedSnapshot(Date.now(), 7), true, 'A can still recover after B session');
  });

  it('3. Visible pending recovery is null for B and the snapshot for A (recover/discard guard relies on the same ownership check)', () => {
    assert.strictEqual(isSnapshotOwnedByCashier(snapA, 8), false, 'recover/discard must be denied for B');
    assert.strictEqual(resolveVisiblePendingRecovery(snapA, 8), null);
    assert.deepStrictEqual(resolveVisiblePendingRecovery(snapA, 7), snapA);
    assert.deepStrictEqual(resolveVisiblePendingRecovery({ ...snapA, cashierId: null }, 8), { ...snapA, cashierId: null });
  });

  it('4. With visible pendingRecovery null for B, the stored-snapshot fallback still denies B and allows A (recover/discard must not clear A snapshot)', () => {
    saveRecoverySnapshot({ saleId: 42, cashierId: 7, itemCount: 3, status: 'Pending' });
    const visibleForB = resolveVisiblePendingRecovery(readRecoverySnapshot(), 8);
    assert.strictEqual(visibleForB, null, 'B visible recovery is null even though A snapshot is stored');

    // Mismo predicado que recoverPendingSale/discardPendingRecovery: visible ?? stored.
    const effectiveForB = visibleForB ?? readRecoverySnapshot();
    assert.strictEqual(isSnapshotOwnedByCashier(effectiveForB, 8), false, 'B recover/discard must hide without clearing');
    const storedAfterB = readRecoverySnapshot();
    assert.ok(storedAfterB && storedAfterB.saleId === 42, 'A snapshot survives B recover/discard predicate');

    const effectiveForA = resolveVisiblePendingRecovery(readRecoverySnapshot(), 7) ?? readRecoverySnapshot();
    assert.strictEqual(isSnapshotOwnedByCashier(effectiveForA, 7), true, 'A recovers normally after B session');
  });
});

describe('apiFetch ProblemDetails and validation error extraction', () => {
  let originalFetch;
  let originalLocalStorage;

  beforeEach(() => {
    originalLocalStorage = global.localStorage;
    global.localStorage = {
      getItem: () => null,
      setItem: () => {},
      removeItem: () => {},
      clear: () => {}
    };
  });

  afterEach(() => {
    if (originalFetch) global.fetch = originalFetch;
    global.localStorage = originalLocalStorage;
  });

  function mockFetchResponse(status, bodyJson, statusText = 'Bad Request') {
    originalFetch = global.fetch;
    global.fetch = async () => ({
      ok: status >= 200 && status < 300,
      status,
      statusText,
      headers: {
        get: (h) => (h.toLowerCase() === 'content-type' ? 'application/json' : null)
      },
      text: async () => JSON.stringify(bodyJson),
      json: async () => bodyJson
    });
  }

  it('1. Extracts RFC 7807 detail', async () => {
    mockFetchResponse(400, { detail: 'Saldo insuficiente en la caja' });
    await assert.rejects(
      async () => await apiFetch('/api/test'),
      { message: 'Saldo insuficiente en la caja' }
    );
  });

  it('2. Extracts RFC 7807 title when detail is absent', async () => {
    mockFetchResponse(400, { title: 'One or more validation errors occurred.' });
    await assert.rejects(
      async () => await apiFetch('/api/test'),
      { message: 'One or more validation errors occurred.' }
    );
  });

  it('3. Extracts validation errors from ASP.NET Core object format', async () => {
    mockFetchResponse(400, {
      errors: {
        Sku: ['El SKU es requerido'],
        Name: ['El nombre es obligatorio']
      }
    });
    await assert.rejects(
      async () => await apiFetch('/api/test'),
      { message: 'El SKU es requerido; El nombre es obligatorio' }
    );
  });

  it('4. Extracts validation errors from array format', async () => {
    mockFetchResponse(400, {
      errors: ['Error A', 'Error B']
    });
    await assert.rejects(
      async () => await apiFetch('/api/test'),
      { message: 'Error A; Error B' }
    );
  });

  it('5. Prioritizes standard message property', async () => {
    mockFetchResponse(400, { message: 'Operación no permitida para el usuario' });
    await assert.rejects(
      async () => await apiFetch('/api/test'),
      { message: 'Operación no permitida para el usuario' }
    );
  });

  it('6. Preserves Content-Type application/json when options.headers are provided with body', async () => {
    let capturedConfig = null;
    originalFetch = global.fetch;
    global.fetch = async (url, config) => {
      capturedConfig = config;
      return {
        ok: true,
        status: 200,
        headers: { get: () => 'application/json' },
        text: async () => JSON.stringify({ success: true }),
        json: async () => ({ success: true })
      };
    };

    await apiFetch('/api/sales/1/complete', {
      method: 'POST',
      body: JSON.stringify({ exchangeRate: 40 }),
      headers: { 'Idempotency-Key': 'test-uuid-123' }
    });

    assert.ok(capturedConfig, 'fetch should have been called');
    assert.strictEqual(capturedConfig.headers['Content-Type'], 'application/json');
    assert.strictEqual(capturedConfig.headers['Accept'], 'application/json');
    assert.strictEqual(capturedConfig.headers['Idempotency-Key'], 'test-uuid-123');
    assert.strictEqual(capturedConfig.headers['X-Client-Platform'], 'Web');
  });

  it('7. api.post restarts the POS service via /api/administration/restart', async () => {
    let capturedUrl = null;
    let capturedConfig = null;
    originalFetch = global.fetch;
    global.fetch = async (url, config) => {
      capturedUrl = url;
      capturedConfig = config;
      return {
        ok: true,
        status: 202,
        headers: { get: () => 'application/json' },
        text: async () => JSON.stringify({ status: 'restarting' }),
        json: async () => ({ status: 'restarting' })
      };
    };

    const result = await api.post('/api/administration/restart');

    assert.ok(capturedUrl.endsWith('/api/administration/restart'));
    assert.strictEqual(capturedConfig.method, 'POST');
    assert.strictEqual(capturedConfig.body, undefined);
    assert.strictEqual(result.status, 'restarting');
    assert.strictEqual(capturedConfig.headers['X-Client-Platform'], 'Web');
  });

  it('8. Retries once on 503 and then succeeds', async () => {
    let calls = 0;
    originalFetch = global.fetch;
    global.fetch = async () => {
      calls++;
      if (calls === 1) {
        return {
          ok: false,
          status: 503,
          statusText: 'Service Unavailable',
          headers: { get: () => 'application/json' },
          text: async () => '{}',
          json: async () => ({})
        };
      }
      return {
        ok: true,
        status: 200,
        headers: { get: () => 'application/json' },
        text: async () => JSON.stringify({ recovered: true }),
        json: async () => ({ recovered: true })
      };
    };

    const result = await apiFetch('/api/test');

    assert.strictEqual(calls, 2);
    assert.deepStrictEqual(result, { recovered: true });
  });

  it('9. Retries only once on persistent 504 and surfaces the error', async () => {
    let calls = 0;
    originalFetch = global.fetch;
    global.fetch = async () => {
      calls++;
      return {
        ok: false,
        status: 504,
        statusText: 'Gateway Timeout',
        headers: { get: () => 'application/json' },
        text: async () => '{}',
        json: async () => ({})
      };
    };

    await assert.rejects(
      async () => await apiFetch('/api/test'),
      { message: 'Error 504: Gateway Timeout' }
    );
    assert.strictEqual(calls, 2);
  });

  it('9.1. Cancels the discarded 503 response body once before retrying and succeeds', async () => {
    const events = [];
    let calls = 0;
    originalFetch = global.fetch;
    global.fetch = async () => {
      calls++;
      events.push(`fetch-${calls}`);
      if (calls === 1) {
        return {
          ok: false,
          status: 503,
          statusText: 'Service Unavailable',
          headers: { get: () => 'application/json' },
          body: {
            cancel: async () => { events.push('cancel-1'); }
          },
          text: async () => '{}',
          json: async () => ({})
        };
      }
      return {
        ok: true,
        status: 200,
        headers: { get: () => 'application/json' },
        text: async () => JSON.stringify({ recovered: true }),
        json: async () => ({ recovered: true })
      };
    };

    const result = await apiFetch('/api/test');

    assert.strictEqual(calls, 2);
    assert.deepStrictEqual(events, ['fetch-1', 'cancel-1', 'fetch-2']);
    assert.deepStrictEqual(result, { recovered: true });
  });

  it('9.2. On persistent 504 cancels only the discarded first body and surfaces the final error', async () => {
    const cancelled = [];
    let calls = 0;
    originalFetch = global.fetch;
    global.fetch = async () => {
      calls++;
      const call = calls;
      return {
        ok: false,
        status: 504,
        statusText: 'Gateway Timeout',
        headers: { get: () => 'application/json' },
        body: {
          cancel: async () => { cancelled.push(call); }
        },
        text: async () => '{}',
        json: async () => ({})
      };
    };

    await assert.rejects(
      async () => await apiFetch('/api/test'),
      { message: 'Error 504: Gateway Timeout' }
    );
    assert.strictEqual(calls, 2);
    assert.deepStrictEqual(cancelled, [1], 'only the discarded response body must be cancelled');
  });

  it('9.3. Swallows body.cancel failures and still retries successfully', async () => {
    const cancelFailures = [
      async () => { throw new Error('cancel rejected'); },
      () => { throw new Error('cancel threw'); },
    ];
    originalFetch = global.fetch;
    for (const failCancel of cancelFailures) {
      let calls = 0;
      let cancelCalls = 0;
      global.fetch = async () => {
        calls++;
        if (calls === 1) {
          return {
            ok: false,
            status: 503,
            statusText: 'Service Unavailable',
            headers: { get: () => 'application/json' },
            body: {
              cancel: () => {
                cancelCalls++;
                return failCancel();
              }
            },
            text: async () => '{}',
            json: async () => ({})
          };
        }
        return {
          ok: true,
          status: 200,
          headers: { get: () => 'application/json' },
          text: async () => JSON.stringify({ recovered: true }),
          json: async () => ({ recovered: true })
        };
      };

      const result = await apiFetch('/api/test');

      assert.strictEqual(calls, 2);
      assert.strictEqual(cancelCalls, 1, 'cancel must be attempted on the discarded response');
      assert.deepStrictEqual(result, { recovered: true });
    }
  });

  it('10. getWithMeta unifies with apiFetch and returns X-Total-Count', async () => {
    let capturedSignal = null;
    originalFetch = global.fetch;
    global.fetch = async (url, config) => {
      capturedSignal = config.signal;
      return {
        ok: true,
        status: 200,
        headers: {
          get: (h) => (h.toLowerCase() === 'content-type' ? 'application/json'
            : h.toLowerCase() === 'x-total-count' ? '42' : null)
        },
        text: async () => JSON.stringify([{ id: 1 }]),
        json: async () => [{ id: 1 }]
      };
    };

    const { data, totalCount } = await api.getWithMeta('/api/sales/pending');

    assert.ok(capturedSignal, 'signal should be a combined AbortSignal');
    assert.strictEqual(totalCount, 42);
    assert.deepStrictEqual(data, [{ id: 1 }]);
  });
});

describe('api.js server pagination helpers', () => {
  let originalFetch;

  afterEach(() => {
    if (originalFetch) global.fetch = originalFetch;
    originalFetch = undefined;
  });

  function mockMetaResponse(payload, headerValues) {
    originalFetch = global.fetch;
    global.fetch = async () => ({
      ok: true,
      status: 200,
      headers: {
        get: (name) => {
          const key = name.toLowerCase();
          if (key === 'content-type') return 'application/json';
          return headerValues[key] ?? null;
        }
      },
      text: async () => JSON.stringify(payload),
      json: async () => payload
    });
  }

  it('11. getWithMeta exposes pickup status chip counts from response headers', async () => {
    mockMetaResponse([{ saleId: 1 }], {
      'x-total-count': '7',
      'x-not-picked-count': '4',
      'x-partial-count': '3'
    });

    const meta = await api.getWithMeta('/api/sales/pending-pickups?limit=25&offset=0');

    assert.deepStrictEqual(meta, {
      data: [{ saleId: 1 }],
      totalCount: 7,
      notPickedCount: 4,
      partialCount: 3
    });
  });

  it('12. getWithMeta defaults missing pickup count headers to zero', async () => {
    mockMetaResponse([], { 'x-total-count': '0' });

    const meta = await api.getWithMeta('/api/sales/pending-pickups?limit=25&offset=0');

    assert.deepStrictEqual(meta, {
      data: [],
      totalCount: 0,
      notPickedCount: 0,
      partialCount: 0
    });
  });

  it('13. resolvePaginationState derives total pages and clamps out-of-range pages', () => {
    assert.deepStrictEqual(resolvePaginationState(51, 1, 25), {
      totalCount: 51,
      totalPages: 3,
      currentPage: 1
    });
    assert.deepStrictEqual(resolvePaginationState(51, 9, 25), {
      totalCount: 51,
      totalPages: 3,
      currentPage: 3
    });
    assert.deepStrictEqual(resolvePaginationState(0, 4, 25), {
      totalCount: 0,
      totalPages: 1,
      currentPage: 1
    });
  });
});

