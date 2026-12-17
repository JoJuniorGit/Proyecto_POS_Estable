// Multi-leg Change (S2/S7): el cierre de venta envía `changeLegs` opcional con montos en la
// moneda nativa de cada método, preservando los campos existentes y el header Idempotency-Key.
import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import { completeSale } from './salesApi.js';

function jsonResponse(payload, status = 200) {
  return {
    ok: status >= 200 && status < 300,
    status,
    statusText: status === 200 ? 'OK' : 'Service Unavailable',
    headers: {
      get: (header) => (header.toLowerCase() === 'content-type' ? 'application/json' : null),
    },
    text: async () => JSON.stringify(payload),
    json: async () => payload,
  };
}

describe('salesApi completeSale changeLegs payload', () => {
  let originalFetch;
  let calls;

  beforeEach(() => {
    originalFetch = global.fetch;
    calls = [];
    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse(123);
    };
  });

  afterEach(() => {
    global.fetch = originalFetch;
  });

  it('1. sends changeLegs with the Idempotency-Key and preserves the existing payload fields', async () => {
    const payments = [
      { paymentMethodId: 1, amount: 0, amountBsS: 900, amountLocal: 900, referenceNumber: null },
    ];
    const changeLegs = [
      { paymentMethodId: 3, amount: 0.5 },
      { paymentMethodId: 2, amount: 4230, referenceNumber: 'PM-12345' },
    ];

    const invoiceNumber = await completeSale(
      42,
      8460,
      payments,
      0,
      4,
      false,
      'checkout-attempt-leg',
      changeLegs
    );

    assert.strictEqual(invoiceNumber, 123);
    assert.strictEqual(calls.length, 1);
    assert.match(calls[0].url, /\/api\/sales\/42\/complete$/);
    assert.strictEqual(calls[0].config.method, 'POST');
    assert.strictEqual(calls[0].config.headers['Idempotency-Key'], 'checkout-attempt-leg');
    assert.deepStrictEqual(JSON.parse(calls[0].config.body), {
      exchangeRate: 8460,
      roundingAdjustment: 0,
      cashierId: 4,
      isPendingPickup: false,
      payments,
      changeLegs,
    });
  });

  it('2. omits changeLegs for legacy callers and for an empty array', async () => {
    await completeSale(42, 50, [{ paymentMethodId: 1, amount: 10 }], 0, 4, false, 'legacy-key');
    await completeSale(42, 50, [{ paymentMethodId: 1, amount: 10 }], 0, 4, false, 'empty-legs-key', []);

    assert.strictEqual(calls[0].config.headers['Idempotency-Key'], 'legacy-key');
    assert.strictEqual(calls[1].config.headers['Idempotency-Key'], 'empty-legs-key');
    for (const call of calls) {
      const body = JSON.parse(call.config.body);
      assert.strictEqual(Object.prototype.hasOwnProperty.call(body, 'changeLegs'), false);
      assert.deepStrictEqual(body.payments, [{ paymentMethodId: 1, amount: 10 }]);
    }
  });
});
