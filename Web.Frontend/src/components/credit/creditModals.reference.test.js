import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  buildRegisterAdvanceSignature,
} from './RegisterAdvanceModal.jsx';
import {
  buildAdvanceRefundSignature,
} from './AdvanceCashRefundModal.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const read = (name) => fs.readFileSync(path.resolve(__dirname, name), 'utf-8');
const creditPaymentSource = read('CreditPaymentModal.jsx');
const registerAdvanceSource = read('RegisterAdvanceModal.jsx');
const advanceRefundSource = read('AdvanceCashRefundModal.jsx');

describe('Credit payment & advance modals — requiresReference single source', () => {
  it('1. CreditPaymentModal drives required state from requiresReference and clears stale reference on method switch', () => {
    assert.match(creditPaymentSource, /const referenceRequired = Boolean\(selectedMethod\?\.requiresReference\);/);
    assert.match(creditPaymentSource, /const referenceValidationError = validatePaymentReference\(selectedMethod, reference\);/);
    assert.match(creditPaymentSource, /setMethodId\(nextMethodId\);\s*\n\s*setReference\(''\);\s*\n\s*setSubmitError\(null\);/);
    assert.match(creditPaymentSource, /referenceNumber: normalizePaymentReference\(reference\) \|\| null/);
    assert.doesNotMatch(creditPaymentSource, /name\.includes\('transfer'\)|name\.includes\('pago movil'\)/i);
  });

  it('2. RegisterAdvanceModal derives required state from the flag, validates via requiresReference and clears reference on switch', () => {
    assert.match(registerAdvanceSource, /const requiresReference = Boolean\(selectedMethod\?\.requiresReference\);/);
    assert.match(registerAdvanceSource, /validatePaymentReference\(selectedMethod, paymentReference\)/);
    assert.match(registerAdvanceSource, /paymentReference: normalizePaymentReference\(paymentReference\) \|\| null/);
    assert.match(
      registerAdvanceSource,
      /setMethodId\(e\.target\.value\);\s*\n\s*setPaymentReference\(''\);\s*\n\s*setError\(null\);/
    );
    assert.match(registerAdvanceSource, /Referencia \{requiresReference \? '\*' : '\(opcional\)'\}/);
  });

  it('3. RegisterAdvanceModal signature trims padded references and rotates on reference edits', () => {
    const base = {
      customerId: 7,
      paymentMethodId: 3,
      amount: 1500,
      paymentReference: '  REF-1  ',
      notes: 'Anticipo',
    };
    const signature = buildRegisterAdvanceSignature(base, 'VES');
    assert.strictEqual(buildRegisterAdvanceSignature({ ...base, paymentReference: 'REF-1' }, 'VES'), signature);
    assert.notStrictEqual(buildRegisterAdvanceSignature({ ...base, paymentReference: 'REF-2' }, 'VES'), signature);
    assert.notStrictEqual(buildRegisterAdvanceSignature({ ...base, paymentReference: '   ' }, 'VES'), signature);
  });

  it('4. AdvanceCashRefundModal shows required reference from the selected cash method and posts the trimmed value', () => {
    assert.match(advanceRefundSource, /const referenceRequired = Boolean\(selectedCashMethod\?\.requiresReference\);/);
    assert.match(advanceRefundSource, /const referenceError = validatePaymentReference\(selectedCashMethod, reference\);/);
    assert.match(advanceRefundSource, /Referencia \{referenceRequired \? '\*' : '\(opcional\)'\}/);
    assert.match(advanceRefundSource, /\.\.\.\(normalizedReference \? \{ referenceNumber: normalizedReference \} : \{\}\),/);
    assert.match(
      advanceRefundSource,
      /setCashMethodId\(e\.target\.value\);\s*\n\s*setReference\(''\);\s*\n\s*setError\(null\);/
    );
    assert.match(advanceRefundSource, /setCurrency\(e\.target\.value\);\s*\n\s*setReference\(''\);/);
  });

  it('5. AdvanceCashRefundModal signature trims padded references and rotates on reference edits', () => {
    const base = {
      currency: 'COP',
      amount: 1500,
      dispensedCashPaymentMethodId: 11,
      reason: 'Devolución en efectivo',
      paymentReference: '  REF-9  ',
    };
    const signature = buildAdvanceRefundSignature(44, base);
    assert.strictEqual(buildAdvanceRefundSignature(44, { ...base, paymentReference: 'REF-9' }), signature);
    assert.strictEqual(
      buildAdvanceRefundSignature(44, {
        ...base,
        paymentReference: undefined,
        referenceNumber: '  REF-9  ',
      }),
      signature
    );
    assert.notStrictEqual(buildAdvanceRefundSignature(44, { ...base, paymentReference: 'REF-10' }), signature);
    assert.notStrictEqual(buildAdvanceRefundSignature(44, { ...base, paymentReference: '   ' }), signature);
    assert.notStrictEqual(
      buildAdvanceRefundSignature(44, { ...base, paymentReference: undefined, referenceNumber: 'REF-10' }),
      signature
    );
  });

  it('6. Advance refund payload carries the trimmed referenceNumber through the modal and API client', () => {
    assert.match(advanceRefundSource, /const normalizedReference = normalizePaymentReference\(reference\);/);
    assert.match(advanceRefundSource, /\.\.\.\(normalizedReference \? \{ referenceNumber: normalizedReference \} : \{\}\),/);
  });
});
