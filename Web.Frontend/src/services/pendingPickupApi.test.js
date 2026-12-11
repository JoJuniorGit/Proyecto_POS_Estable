import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import { getPendingPickups, getPendingPickupsPage } from './pendingPickupApi.js';

function metaResponse(payload, headers = {}) {
  return {
    ok: true,
    status: 200,
    statusText: 'OK',
    headers: {
      get: (name) => {
        const key = name.toLowerCase();
        if (key === 'content-type') return 'application/json';
        return headers[key] ?? null;
      }
    },
    text: async () => JSON.stringify(payload),
    json: async () => payload
  };
}

describe('pendingPickupApi — server pagination', () => {
  let originalFetch;
  let fetchCalls;

  beforeEach(() => {
    originalFetch = global.fetch;
    fetchCalls = [];
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return metaResponse([{ saleId: 9 }], {
        'x-total-count': '51',
        'x-not-picked-count': '40',
        'x-partial-count': '11'
      });
    };
  });

  afterEach(() => {
    global.fetch = originalFetch;
  });

  it('1. builds the encoded page query and exposes totals plus chip counts', async () => {
    const result = await getPendingPickupsPage({
      limit: 25,
      offset: 50,
      search: ' Ana Pérez ',
      status: 'Partial',
      sort: 'OldestFirst'
    });

    assert.strictEqual(fetchCalls.length, 1);
    assert.strictEqual(
      fetchCalls[0].url,
      'http://localhost:5000/api/sales/pending-pickups?limit=25&offset=50&search=Ana%20P%C3%A9rez&status=Partial&sort=OldestFirst'
    );
    assert.strictEqual(fetchCalls[0].config.method, 'GET');
    assert.deepStrictEqual(result, {
      items: [{ saleId: 9 }],
      totalCount: 51,
      notPickedCount: 40,
      partialCount: 11
    });
  });

  it('2. omits blank optional filters and keeps the legacy defaults', async () => {
    const result = await getPendingPickupsPage();

    assert.strictEqual(
      fetchCalls[0].url,
      'http://localhost:5000/api/sales/pending-pickups?limit=200&offset=0'
    );
    assert.ok(Array.isArray(result.items));
    assert.strictEqual(result.totalCount, 51);
  });

  it('3. getPendingPickups keeps the legacy array contract without query params', async () => {
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return metaResponse([{ saleId: 3 }]);
    };

    const result = await getPendingPickups();

    assert.strictEqual(fetchCalls[0].url, 'http://localhost:5000/api/sales/pending-pickups');
    assert.deepStrictEqual(result, [{ saleId: 3 }]);
  });

  it('4. derives total and partial counts from the items when headers are missing', async () => {
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return metaResponse([{ saleId: 2013, totalUnits: 3, deliveredUnits: 1 }]);
    };

    const result = await getPendingPickupsPage();

    assert.deepStrictEqual(result, {
      items: [{ saleId: 2013, totalUnits: 3, deliveredUnits: 1 }],
      totalCount: 1,
      notPickedCount: 0,
      partialCount: 1
    });
  });

  it('5. derives the not-picked count from rows without deliveries', async () => {
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return metaResponse([
        { saleId: 2013, totalUnits: 3, deliveredUnits: 1 },
        { saleId: 2014, totalUnits: 2, deliveredUnits: 0 }
      ]);
    };

    const result = await getPendingPickupsPage();

    assert.strictEqual(result.totalCount, 2);
    assert.strictEqual(result.notPickedCount, 1);
    assert.strictEqual(result.partialCount, 1);
  });
});
