import { describe, it } from 'node:test';
import assert from 'node:assert';
import { api } from './api.js';
import {
  buildCloseShiftPayload,
  closeShift,
  getCurrentShiftPaymentMethods,
  validateActualClosingBalanceUsd,
} from './shiftApi.js';

// Residual 8.187-8.188: payload del cierre diario con conteo USD opcional y gating de lectura.
describe('shiftApi - conteo USD del cierre diario', () => {
  it('omits actualClosingBalanceUsd when the count was not informed', () => {
    for (const raw of [undefined, null, '', '   ']) {
      const payload = buildCloseShiftPayload([{ paymentMethodId: 1, amount: 10 }], raw);
      assert.deepStrictEqual(payload, { declaredAmounts: [{ paymentMethodId: 1, amount: 10 }] });
      assert.strictEqual('actualClosingBalanceUsd' in payload, false);
    }
  });

  it('keeps an explicit zero count (zero is a real arqueo, not silence)', () => {
    const payload = buildCloseShiftPayload([], 0);
    assert.deepStrictEqual(payload, { declaredAmounts: [], actualClosingBalanceUsd: 0 });
  });

  it('sends the numeric count with four-decimal precision', () => {
    const payload = buildCloseShiftPayload([], '13.2500');
    assert.strictEqual(payload.actualClosingBalanceUsd, 13.25);
  });

  it('validates negative or non numeric counts and accepts blank as legacy behavior', () => {
    assert.strictEqual(validateActualClosingBalanceUsd(''), null);
    assert.strictEqual(validateActualClosingBalanceUsd('  '), null);
    assert.strictEqual(validateActualClosingBalanceUsd(undefined), null);
    assert.strictEqual(validateActualClosingBalanceUsd(0), null);
    assert.match(validateActualClosingBalanceUsd(-0.01), /USD/);
    assert.match(validateActualClosingBalanceUsd('abc'), /USD/);
  });

  it('loads the payment methods used in the current shift from the shift route', async () => {
    const originalGet = api.get;
    const calls = [];
    api.get = async (url) => {
      calls.push(url);
      return [{ id: 1, name: 'Efectivo Bs.S', currency: 'Bs.S' }];
    };

    try {
      const methods = await getCurrentShiftPaymentMethods();
      assert.deepStrictEqual(calls, ['/api/shifts/current/payment-methods']);
      assert.strictEqual(methods.length, 1);
      assert.strictEqual(methods[0].id, 1);
    } finally {
      api.get = originalGet;
    }
  });

  it('S5: carries confirmDiscrepancy and trimmed notes when requested on the confirmation object', () => {
    const payload = buildCloseShiftPayload(
      [{ paymentMethodId: 1, amount: 10 }],
      0,
      { nextOpeningFundLocal: null, nextOpeningFundUsd: null, confirmDiscrepancy: true, notes: '  Faltante verificado  ' }
    );
    assert.deepStrictEqual(payload, {
      declaredAmounts: [{ paymentMethodId: 1, amount: 10 }],
      actualClosingBalanceUsd: 0,
      nextOpeningFundLocal: null,
      nextOpeningFundUsd: null,
      confirmDiscrepancy: true,
      notes: 'Faltante verificado',
    });

    const cashierRecount = buildCloseShiftPayload(
      [{ paymentMethodId: 1, amount: 10 }],
      0,
      { confirmDiscrepancy: true, notes: '   ' }
    );
    assert.deepStrictEqual(cashierRecount, {
      declaredAmounts: [{ paymentMethodId: 1, amount: 10 }],
      actualClosingBalanceUsd: 0,
      confirmDiscrepancy: true,
      notes: '',
    });
  });

  it('S5: closeShift posts confirmation fields additively while legacy calls stay unchanged', async () => {
    const originalPost = api.post;
    const calls = [];
    api.post = async (url, body, options) => {
      calls.push({ url, body, options });
      return { shiftId: 1 };
    };
    try {
      await closeShift([{ paymentMethodId: 1, amount: 10 }], null, 'key-1', undefined, {
        confirmDiscrepancy: true,
        notes: ' Observación ',
      });
      assert.strictEqual(calls[0].url, '/api/shifts/close');
      assert.deepStrictEqual(calls[0].body, {
        declaredAmounts: [{ paymentMethodId: 1, amount: 10 }],
        confirmDiscrepancy: true,
        notes: 'Observación',
      });
      assert.strictEqual(calls[0].options.headers['Idempotency-Key'], 'key-1');

      await closeShift([], '', 'key-2');
      assert.deepStrictEqual(calls[1].body, { declaredAmounts: [] });
    } finally {
      api.post = originalPost;
    }
  });
});
