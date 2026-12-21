import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import {
  DEFAULT_CUSTOMERS_PAGE,
  DEFAULT_CUSTOMERS_PAGE_SIZE,
  getCustomers,
} from './customerApi.js';

function jsonResponse(payload) {
  return {
    ok: true,
    status: 200,
    statusText: 'OK',
    headers: {
      get: (name) => (name.toLowerCase() === 'content-type' ? 'application/json' : null),
    },
    text: async () => JSON.stringify(payload),
    json: async () => payload,
  };
}

describe('customerApi — getCustomers pagination', () => {
  let originalFetch;
  let fetchCalls;

  beforeEach(() => {
    originalFetch = global.fetch;
    fetchCalls = [];
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return jsonResponse({ items: [{ id: 1, name: 'Ana' }], totalCount: 1 });
    };
  });

  afterEach(() => {
    global.fetch = originalFetch;
  });

  it('1. sends default page and pageSize when omitted', async () => {
    const result = await getCustomers();

    assert.strictEqual(fetchCalls.length, 1);
    const parsed = new URL(fetchCalls[0].url);
    assert.strictEqual(parsed.pathname, '/api/sales/customers');
    assert.strictEqual(parsed.searchParams.get('query'), null);
    assert.strictEqual(parsed.searchParams.get('page'), String(DEFAULT_CUSTOMERS_PAGE));
    assert.strictEqual(parsed.searchParams.get('pageSize'), String(DEFAULT_CUSTOMERS_PAGE_SIZE));
    assert.deepStrictEqual(result, [{ id: 1, name: 'Ana' }]);
  });

  it('2. trims query, keeps default pagination, and forwards AbortSignal', async () => {
    const controller = new AbortController();
    let abortedDuringFetch = false;
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      controller.abort();
      abortedDuringFetch = config.signal.aborted;
      return {
        ok: true,
        status: 200,
        headers: { get: () => 'application/json' },
        json: async () => ({ items: [] }),
      };
    };

    await getCustomers('  Juan Pérez  ', controller.signal);

    assert.strictEqual(fetchCalls.length, 1);
    const parsed = new URL(fetchCalls[0].url);
    assert.strictEqual(parsed.searchParams.get('query'), 'Juan Pérez');
    assert.strictEqual(parsed.searchParams.get('page'), '1');
    assert.strictEqual(parsed.searchParams.get('pageSize'), '20');
    assert.ok(fetchCalls[0].config.signal instanceof AbortSignal);
    assert.strictEqual(abortedDuringFetch, true);
  });

  it('3. sends explicit page and pageSize overrides', async () => {
    await getCustomers('Ana', undefined, { page: 3, pageSize: 50 });

    assert.strictEqual(fetchCalls.length, 1);
    const parsed = new URL(fetchCalls[0].url);
    assert.strictEqual(parsed.searchParams.get('query'), 'Ana');
    assert.strictEqual(parsed.searchParams.get('page'), '3');
    assert.strictEqual(parsed.searchParams.get('pageSize'), '50');
  });

  it('4. preserves legacy array response handling', async () => {
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return jsonResponse([{ id: 7, name: 'Luis' }]);
    };

    const result = await getCustomers('');
    assert.deepStrictEqual(result, [{ id: 7, name: 'Luis' }]);
  });
});
