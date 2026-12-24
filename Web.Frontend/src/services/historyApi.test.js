import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import { getAllSalesHistory } from './historyApi.js';

function jsonResponse(payload) {
  return {
    ok: true,
    status: 200,
    statusText: 'OK',
    headers: { get: (name) => (name.toLowerCase() === 'content-type' ? 'application/json' : null) },
    json: async () => payload,
    text: async () => JSON.stringify(payload),
  };
}

describe('historyApi — historial sin paginación (solo scroll)', () => {
  let originalFetch;
  let urls;

  beforeEach(() => {
    originalFetch = global.fetch;
    urls = [];
  });

  afterEach(() => {
    global.fetch = originalFetch;
  });

  it('recorre todas las páginas del endpoint y devuelve las ventas del día juntas', async () => {
    global.fetch = async (url) => {
      const parsed = new URL(String(url));
      urls.push(parsed);
      const page = Number(parsed.searchParams.get('page'));
      return page === 1
        ? jsonResponse({ items: [{ id: 1 }, { id: 2 }], totalCount: 3, hasMore: true })
        : jsonResponse({ items: [{ id: 3 }], totalCount: 3, hasMore: false });
    };

    const result = await getAllSalesHistory('2026-12-24', '2026-12-24', '');

    assert.deepStrictEqual(result.items.map((item) => item.id), [1, 2, 3]);
    assert.strictEqual(result.totalCount, 3);
    assert.strictEqual(urls.length, 2);
    assert.strictEqual(urls[0].searchParams.get('page'), '1');
    assert.strictEqual(urls[0].searchParams.get('pageSize'), '100');
    assert.strictEqual(urls[0].searchParams.get('startDate'), '2026-12-24');
    assert.strictEqual(urls[0].searchParams.get('endDate'), '2026-12-24');
    assert.strictEqual(urls[1].searchParams.get('page'), '2');
  });

  it('se detiene en la primera página cuando el servidor informa hasMore=false', async () => {
    global.fetch = async (url) => {
      urls.push(new URL(String(url)));
      return jsonResponse({ items: [{ id: 9 }], totalCount: 1, hasMore: false });
    };

    const result = await getAllSalesHistory('2026-12-24', '2026-12-24', 'ana');

    assert.deepStrictEqual(result.items.map((item) => item.id), [9]);
    assert.strictEqual(urls.length, 1);
    assert.strictEqual(urls[0].searchParams.get('search'), 'ana');
  });
});
