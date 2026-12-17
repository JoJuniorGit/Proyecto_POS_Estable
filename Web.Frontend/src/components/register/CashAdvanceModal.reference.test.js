// Payment reference single source of truth: cash advance receiver/payout methods drive
// required state from requiresReference, trim before posting and rotate the attempt key.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  buildCashAdvanceSignature,
  resolveCashAdvanceReferenceMethod,
} from './CashAdvanceModal.jsx';
import { validatePaymentReference } from '../../utils/paymentReference';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'CashAdvanceModal.jsx'), 'utf-8');

describe('CashAdvanceModal payment reference (requiresReference single source)', () => {
  it('1. resolves required state strictly from receiver/payout requiresReference flags', () => {
    const receiverRequired = { id: 1, name: 'Pago Móvil', requiresReference: true };
    const receiverOptional = { id: 2, name: 'Pago Móvil', requiresReference: false };
    const payoutRequired = { paymentMethodId: 10, name: 'Caja', requiresReference: true };
    const payoutOptional = { paymentMethodId: 11, name: 'Caja', requiresReference: false };

    assert.strictEqual(resolveCashAdvanceReferenceMethod(receiverRequired, payoutOptional), receiverRequired);
    assert.strictEqual(resolveCashAdvanceReferenceMethod(receiverOptional, payoutRequired), payoutRequired);
    assert.strictEqual(resolveCashAdvanceReferenceMethod({ name: 'Pago Móvil' }, { name: 'Transferencia' }), null);
  });

  it('2. validates required references with the method name, min length and trimmed acceptance', () => {
    const required = { id: 1, name: 'Pago Móvil', requiresReference: true };
    const optional = { id: 2, name: 'Pago Móvil', requiresReference: false };

    assert.match(validatePaymentReference(required, ''), /Pago Móvil/);
    assert.match(validatePaymentReference(required, '   '), /requiere un número de referencia/);
    assert.match(validatePaymentReference(required, ' 1234 '), /5 dígitos/);
    assert.strictEqual(validatePaymentReference(required, '  REF-123  '), null);
    assert.strictEqual(validatePaymentReference(optional, ''), null);
  });

  it('3. includes the normalized reference in the idempotency signature so edits rotate deterministically', () => {
    const base = {
      sessionId: 1,
      cashierId: 2,
      userName: 'Cajero',
      dispensedCashPaymentMethodId: 11,
      dispensedCurrencyCode: 'USD',
      paymentMethodId: 3,
      receiverCurrencyCode: 'VES',
      amount: 100,
      reference: '  REF-123  ',
    };
    const signature = buildCashAdvanceSignature(base);

    assert.strictEqual(buildCashAdvanceSignature({ ...base, reference: 'REF-123' }), signature);
    assert.strictEqual(buildCashAdvanceSignature({ ...base, reference: '  REF-456  ' }) !== signature, true);
    assert.strictEqual(buildCashAdvanceSignature({ ...base, reference: '   ' }) !== signature, true);
  });

  it('4. wires requiresReference validation, required indicator, trim and method-switch cleanup into the modal', () => {
    assert.match(source, /const referenceRequired = Boolean\(referenceMethod\);/);
    assert.match(source, /Referencia \{referenceRequired \? '\*' : '\(opcional\)'\}/);
    assert.match(source, /const referenceValidationError = validatePaymentReference\(referenceMethod, normalizedReference\);/);
    assert.match(source, /reference: normalizedReference,/);
    assert.match(source, /setSelectedMethodId\(e\.target\.value\);\s*\n\s*setReference\(''\);\s*\n\s*setError\(''\);/);
    assert.match(source, /setSelectedDispensedMethodId\(e\.target\.value\);\s*\n\s*setReference\(''\);/);
  });
});
