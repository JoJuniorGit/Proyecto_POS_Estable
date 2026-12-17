import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  buildCashAdvancePayload,
  formatPhysicalMethodAmount,
  formatPhysicalMethodLabel,
  resolveDispensedMethod,
  resolvePhysicalMethodBalance,
  validateDispensedBalance,
} from './cashDrawerApi.js';

const METHOD = Object.freeze({
  paymentMethodId: 10,
  name: 'Caja Bs.S',
  currencyCode: 'VES',
  currencySymbol: 'Bs.S',
  currentBalance: 500,
  isActive: true,
  canDispense: true,
});

describe('cashDrawerApi - 8.212-WU5', () => {
  it('keeps the legacy advance payload when no physical dispenser is selected', () => {
    const payload = buildCashAdvancePayload({
      sessionId: 1,
      requestedAmountLocal: 100,
      paymentMethodId: 2,
      paymentMethodName: 'Transferencia',
      isTransfer: true,
      exchangeRate: 50,
    });

    assert.equal(payload.dispensedCashPaymentMethodId, undefined);
    assert.equal(payload.dispensedAmount, undefined);
    assert.equal(payload.receivedPaymentMethodId, undefined);
  });

  it('adds the dispensed and received method fields for a method-aware advance', () => {
    const payload = buildCashAdvancePayload({
      sessionId: 1,
      requestedAmountLocal: 100,
      paymentMethodId: 2,
      paymentMethodName: 'Transferencia',
      isTransfer: true,
      exchangeRate: 50,
      dispensedCashPaymentMethodId: 10,
      dispensedAmount: 100,
      receivedPaymentMethodId: 2,
    });

    assert.equal(payload.dispensedCashPaymentMethodId, 10);
    assert.equal(payload.dispensedAmount, 100);
    assert.equal(payload.receivedPaymentMethodId, 2);
  });

  it('auto-selects the sole method and the first dispensable method', () => {
    assert.equal(resolveDispensedMethod([METHOD], '')?.paymentMethodId, 10);
    const disabled = { ...METHOD, paymentMethodId: 11, canDispense: false };
    assert.equal(resolveDispensedMethod([disabled, METHOD], '')?.paymentMethodId, 10);
    assert.equal(resolveDispensedMethod([METHOD], '10')?.paymentMethodId, 10);
  });

  it('blocks inactive and insufficient methods with the exact message shape', () => {
    assert.match(validateDispensedBalance(null, 1), /Seleccione el método físico/);
    assert.match(
      validateDispensedBalance({ ...METHOD, isActive: false }, 1),
      /no está activo para dispensar/
    );

    const message = validateDispensedBalance(METHOD, 700);
    assert.match(message, /^Existencia insuficiente en Caja Bs\.S \(VES\): disponible Bs\.S 500,00, requerido Bs\.S 700,00\.$/);
  });

  it('formats the method amount with its own symbol', () => {
    assert.match(formatPhysicalMethodAmount(METHOD, 25), /^Bs\.S 25,00$/);
  });

  it('omits empty or redundant currency parentheses in method labels', () => {
    assert.equal(formatPhysicalMethodLabel({ name: 'Efectivo Bs.S', currencyCode: '' }), 'Efectivo Bs.S');
    assert.equal(formatPhysicalMethodLabel({ name: 'Efectivo USD', currencyCode: 'USD' }), 'Efectivo USD');
    assert.equal(formatPhysicalMethodLabel({ name: 'Caja Bs.S', currencyCode: 'VES' }), 'Caja Bs.S (VES)');
    assert.equal(formatPhysicalMethodLabel(null), 'Método físico');
  });

  it('falls back to legacy balance fields when currentBalance is missing', () => {
    assert.equal(resolvePhysicalMethodBalance({ currencyCode: 'USD', amountUsd: 100, amountBsS: 5000 }), 100);
    assert.equal(resolvePhysicalMethodBalance({ currencyCode: 'VES', amountBsS: 5000, amountUsd: 100 }), 5000);
    assert.equal(resolvePhysicalMethodBalance({ currentBalance: 0, amountBsS: 5000 }), 0);
  });

  it('keeps insufficient-balance messages free of empty parentheses', () => {
    const message = validateDispensedBalance(
      { ...METHOD, name: 'Efectivo Bs.S', currencyCode: '', currencySymbol: '' },
      700
    );

    assert.doesNotMatch(message, /\(\s*\)/);
    assert.match(message, /^Existencia insuficiente en Efectivo Bs\.S: disponible 500,00, requerido 700,00\.$/);
  });

  it('sends exchangeRate 1 in Single mode even when the loaded rate is missing', () => {
    const payload = buildCashAdvancePayload({
      sessionId: 1,
      requestedAmountLocal: 100,
      paymentMethodId: 2,
      paymentMethodName: 'Transferencia',
      isTransfer: true,
      exchangeRate: 0,
      mode: 'Single',
    });

    assert.equal(payload.exchangeRate, 1);
  });

  it('rejects missing or non-positive exchangeRate in buildCashAdvancePayload instead of falling back to 1', () => {
    for (const badRate of [0, -10, null, undefined]) {
      assert.throws(() => {
        buildCashAdvancePayload({
          sessionId: 1,
          requestedAmountLocal: 100,
          paymentMethodId: 2,
          paymentMethodName: 'Transferencia',
          isTransfer: true,
          exchangeRate: badRate,
        });
      }, /tasa de cambio vigente/);
    }
  });

  it('trims padded references and omits blank references from the advance payload', () => {
    const padded = buildCashAdvancePayload({
      sessionId: 1,
      requestedAmountLocal: 100,
      paymentMethodId: 2,
      paymentMethodName: 'Pago Móvil',
      isTransfer: false,
      reference: '  REF-123  ',
      exchangeRate: 50,
    });
    const blank = buildCashAdvancePayload({
      sessionId: 1,
      requestedAmountLocal: 100,
      paymentMethodId: 2,
      paymentMethodName: 'Pago Móvil',
      isTransfer: false,
      reference: '   ',
      exchangeRate: 50,
    });

    assert.strictEqual(padded.referenceNumber, 'REF-123');
    assert.ok(!('paymentReference' in padded));
    assert.ok(!('referenceNumber' in blank));
  });
});
