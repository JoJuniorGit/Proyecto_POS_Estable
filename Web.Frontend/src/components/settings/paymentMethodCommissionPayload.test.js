// Free-text payment method resolution for the fee-rules card (web mirror of the WPF flow).
// New names are created through the atomic POST /api/PaymentMethods payload; existing names
// resolve to the configured method id and use the fee-rule endpoints.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  PAYMENT_METHOD_NAME_MAX_LENGTH,
  buildNewPaymentMethodPayload,
  buildPaymentMethodSuggestions,
  normalizePaymentMethodName,
  resolvePaymentMethodByName,
  validatePaymentMethodName,
} from './paymentMethodCommissionPayload.js';

const METHODS = [
  { id: 4, name: 'Punto de Venta', isCash: false, isDeleted: false, displayOrder: 1 },
  { id: 5, name: 'Pago Móvil', isCash: false, isDeleted: false, displayOrder: 2 },
  { id: 6, name: 'Efectivo Bs.S', isCash: true, isDeleted: false, displayOrder: 3 },
];

describe('paymentMethodCommissionPayload — name resolution', () => {
  it('1. trims and collapses whitespace before comparing', () => {
    assert.strictEqual(normalizePaymentMethodName('  Pago    Móvil  '), 'Pago Móvil');
    assert.strictEqual(normalizePaymentMethodName(null), '');
  });

  it('2. resolves an existing configured method case-insensitively', () => {
    assert.strictEqual(resolvePaymentMethodByName(' pago   MÓVIL ', METHODS)?.id, 5);
    assert.strictEqual(resolvePaymentMethodByName('Punto de Venta', METHODS)?.id, 4);
    assert.strictEqual(resolvePaymentMethodByName('Cashea', METHODS), null);
  });

  it('3. reports a cash method so the UI can reject the commission', () => {
    const cash = resolvePaymentMethodByName('efectivo bs.s', METHODS);
    assert.strictEqual(cash?.isCash, true);
  });

  it('4. builds unique suggestions from methods and rule names, excluding cash', () => {
    const suggestions = buildPaymentMethodSuggestions(METHODS, [
      { paymentMethodName: 'pago móvil' },
      { paymentMethodName: 'Zelle' },
      { paymentMethodName: '  ' },
    ]);

    assert.deepStrictEqual(suggestions, ['Punto de Venta', 'Pago Móvil', 'Zelle']);
  });

  it('5. validates 2–80 characters after normalization', () => {
    assert.match(validatePaymentMethodName(' a '), /entre 2 y 80 caracteres/);
    assert.strictEqual(validatePaymentMethodName('ab'), null);
    assert.strictEqual(validatePaymentMethodName('x'.repeat(PAYMENT_METHOD_NAME_MAX_LENGTH)), null);
    assert.match(
      validatePaymentMethodName('x'.repeat(PAYMENT_METHOD_NAME_MAX_LENGTH + 1)),
      /entre 2 y 80 caracteres/
    );
  });
});

describe('paymentMethodCommissionPayload — atomic creation payload', () => {
  it('6. builds the method + commission payload with the form dates', () => {
    const payload = buildNewPaymentMethodPayload({
      name: '  Binance   Pay ',
      feeType: 0,
      percentage: '0,75',
      fixedAmount: '',
      currencyCode: 'USD',
      effectiveFrom: '2026-12-01',
      effectiveTo: '2026-12-31',
      isActive: true,
      displayOrder: 7,
    });

    assert.deepStrictEqual(payload, {
      name: 'Binance Pay',
      isActive: true,
      isCash: false,
      requiresReference: false,
      currency: 'USD',
      displayOrder: 7,
      commission: {
        feeType: 0,
        percentage: 0.75,
        fixedAmount: null,
        currencyCode: 'USD',
        isActive: true,
        effectiveFromUtc: '2026-12-01T00:00:00.000Z',
        effectiveToUtc: '2026-12-31T00:00:00.000Z',
      },
    });
  });

  it('7. sends a null end date when the rule has no expiry', () => {
    const payload = buildNewPaymentMethodPayload({
      name: 'Zelle',
      feeType: 1,
      percentage: '',
      fixedAmount: '1,50',
      currencyCode: 'USD',
      effectiveFrom: '2026-12-01',
      effectiveTo: '',
      isActive: false,
      displayOrder: 0,
    });

    assert.strictEqual(payload.commission.effectiveToUtc, null);
    assert.strictEqual(payload.commission.fixedAmount, 1.5);
    assert.strictEqual(payload.commission.isActive, false);
  });

  it('8. refuses to build a method without a positive commission', () => {
    assert.throws(
      () => buildNewPaymentMethodPayload({
        name: 'Cashea',
        feeType: 0,
        percentage: '',
        fixedAmount: '',
        currencyCode: 'USD',
        effectiveFrom: '2026-12-01',
        effectiveTo: '',
      }),
      /comisión debe ser mayor que cero/
    );
  });
});
