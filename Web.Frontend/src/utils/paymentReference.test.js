import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  MIN_PAYMENT_REFERENCE_LENGTH,
  hasMinimumPaymentReferenceLength,
  isDigitsOnlyPaymentReference,
  isPaymentReferenceRequired,
  normalizeOptionalPaymentReference,
  normalizePaymentReference,
  sanitizePaymentReferenceInput,
  validatePaymentReference,
} from './paymentReference.js';

describe('paymentReference — digits only', () => {
  it('accepts only numeric references and strips non-digits from input', () => {
    assert.strictEqual(isDigitsOnlyPaymentReference('12345'), true);
    assert.strictEqual(isDigitsOnlyPaymentReference(' 12345 '), true);
    assert.strictEqual(isDigitsOnlyPaymentReference('12A45'), false);
    assert.strictEqual(isDigitsOnlyPaymentReference('REF-123'), false);
    assert.strictEqual(isDigitsOnlyPaymentReference(''), false);

    assert.strictEqual(sanitizePaymentReferenceInput('12A45'), '1245');
    assert.strictEqual(sanitizePaymentReferenceInput('REF-123'), '123');
    assert.strictEqual(sanitizePaymentReferenceInput(' 12 34 '), '1234');
    assert.strictEqual(sanitizePaymentReferenceInput(null), '');
  });
});

describe('paymentReference — minimum last 5 digits', () => {
  it('trims and requires at least 5 characters', () => {
    assert.strictEqual(MIN_PAYMENT_REFERENCE_LENGTH, 5);
    assert.strictEqual(normalizePaymentReference('  12345  '), '12345');
    assert.strictEqual(hasMinimumPaymentReferenceLength('1234'), false);
    assert.strictEqual(hasMinimumPaymentReferenceLength(' 1234 '), false);
    assert.strictEqual(hasMinimumPaymentReferenceLength('12345'), true);
    assert.strictEqual(hasMinimumPaymentReferenceLength(' 12345 '), true);
    assert.strictEqual(hasMinimumPaymentReferenceLength(null), false);
  });
});

describe('paymentReference — requiresReference single source of truth', () => {
  it('requires a reference only from the method flag and names the method on blank', () => {
    const required = { id: 1, name: 'Pago Móvil', requiresReference: true };
    const notRequired = { id: 2, name: 'Pago Móvil', isCash: false, requiresReference: false };
    const cashRequired = { id: 4, name: 'Efectivo', isCash: true, requiresReference: true };
    const cashOptional = { id: 5, name: 'Efectivo', isCash: true, requiresReference: false };
    const unnamed = { id: 3, requiresReference: true };

    assert.strictEqual(isPaymentReferenceRequired(required), true);
    assert.strictEqual(isPaymentReferenceRequired(notRequired), false);
    assert.strictEqual(isPaymentReferenceRequired({ name: 'Transferencia' }), false);

    assert.match(validatePaymentReference(required, '   '), /Pago Móvil/);
    assert.match(validatePaymentReference(required, ''), /requiere un número de referencia/);
    assert.match(validatePaymentReference(required, '1234'), /Pago Móvil/);
    assert.match(validatePaymentReference(required, '1234'), /5 dígitos/);
    assert.match(validatePaymentReference(required, '  REF-123  '), /solo números/);
    assert.strictEqual(validatePaymentReference(required, '12345'), null);

    assert.strictEqual(validatePaymentReference(notRequired, ''), null);
    assert.strictEqual(validatePaymentReference(notRequired, '   '), null);
    assert.strictEqual(validatePaymentReference({ name: 'Pago Móvil' }, ''), null);
    assert.match(validatePaymentReference(cashRequired, ''), /Efectivo/);
    assert.match(validatePaymentReference(cashRequired, '   '), /requiere un número de referencia/);
    assert.strictEqual(validatePaymentReference(cashOptional, ''), null);
    assert.match(validatePaymentReference(unnamed, ' '), /método de pago seleccionado/);
  });

  it('normalizes optional references for deterministic posting', () => {
    assert.strictEqual(normalizeOptionalPaymentReference('  REF-123  '), 'REF-123');
    assert.strictEqual(normalizeOptionalPaymentReference('   '), null);
    assert.strictEqual(normalizeOptionalPaymentReference(null), null);
    assert.strictEqual(normalizeOptionalPaymentReference(undefined), null);
  });
});
