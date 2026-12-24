import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import { getSalesAudit } from './auditApi.js';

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

describe('auditApi — endpoint de Auditoría de ventas', () => {
  let originalFetch;
  let urls;

  beforeEach(() => {
    originalFetch = global.fetch;
    urls = [];
  });

  afterEach(() => {
    global.fetch = originalFetch;
  });

  it('sin closureId pide la última caja cerrada', async () => {
    const payload = { closures: [{ id: 12 }], selectedClosure: { id: 12 }, groups: [] };
    global.fetch = async (url) => {
      urls.push(new URL(String(url)));
      return jsonResponse(payload);
    };

    const result = await getSalesAudit();

    assert.strictEqual(urls.length, 1);
    assert.strictEqual(urls[0].pathname, '/api/audit/sales');
    assert.strictEqual(urls[0].searchParams.get('closureId'), null);
    assert.deepStrictEqual(result, payload);
  });

  it('con closureId agrega el query param para una caja anterior', async () => {
    global.fetch = async (url) => {
      urls.push(new URL(String(url)));
      return jsonResponse({ closures: [], selectedClosure: { id: 11 }, groups: [] });
    };

    await getSalesAudit(11);

    assert.strictEqual(urls[0].pathname, '/api/audit/sales');
    assert.strictEqual(urls[0].searchParams.get('closureId'), '11');
  });
});
