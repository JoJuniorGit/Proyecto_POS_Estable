import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import { getPendingSalesPage } from './salesApi.js';

function metaResponse(payload, totalCount) {
  return {
    ok: true,
    status: 200,
    statusText: 'OK',
    headers: {
      get: (name) => {
        const key = name.toLowerCase();
        if (key === 'content-type') return 'application/json';
        if (key === 'x-total-count') return String(totalCount);
        return null;
      }
    },
    text: async () => JSON.stringify(payload),
    json: async () => payload
  };
}

describe('salesApi — pending sales server pagination', () => {
  let originalFetch;
  let fetchCalls;

  beforeEach(() => {
    originalFetch = global.fetch;
    fetchCalls = [];
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return metaResponse([{ id: 7 }], 51);
    };
  });

  afterEach(() => {
    global.fetch = originalFetch;
  });

  it('1. builds the encoded server page query and returns the filtered total', async () => {
    const result = await getPendingSalesPage({ limit: 25, offset: 25, search: ' José Pérez ' });

    assert.strictEqual(fetchCalls.length, 1);
    assert.strictEqual(
      fetchCalls[0].url,
      'http://localhost:5000/api/sales/pending?limit=25&offset=25&search=Jos%C3%A9%20P%C3%A9rez'
    );
    assert.strictEqual(fetchCalls[0].config.method, 'GET');
    assert.deepStrictEqual(result, {
      items: [{ id: 7 }],
      totalCount: 51
    });
  });

  it('2. omits an empty search and preserves the legacy defaults', async () => {
    const result = await getPendingSalesPage();

    assert.strictEqual(
      fetchCalls[0].url,
      'http://localhost:5000/api/sales/pending?limit=200&offset=0'
    );
    assert.ok(Array.isArray(result.items));
    assert.strictEqual(result.totalCount, 51);
  });

  it('3. falls back to the page end when X-Total-Count is missing or zero', async () => {
    global.fetch = async () => metaResponse([{ id: 7 }, { id: 8 }], 0);

    const result = await getPendingSalesPage({ limit: 25, offset: 25 });

    assert.deepStrictEqual(result, {
      items: [{ id: 7 }, { id: 8 }],
      totalCount: 27
    });
  });
});
