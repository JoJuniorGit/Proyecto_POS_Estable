import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  isPettyCashExpenseDraftComplete,
  resolveDefaultPhysicalPaymentMethod,
  validatePettyCashDraft,
} from './registerFormLogic.js';
import { validatePaymentReference } from '../../utils/paymentReference';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const cashInSource = fs.readFileSync(path.resolve(__dirname, 'CashInModal.jsx'), 'utf-8');
const cashOutSource = fs.readFileSync(path.resolve(__dirname, 'CashOutModal.jsx'), 'utf-8');
const pettyCashSource = fs.readFileSync(path.resolve(__dirname, 'PettyCashExpenseModal.jsx'), 'utf-8');

describe('Manual cash income/expense — default physical method requiresReference', () => {
  const methods = [
    { id: 1, name: 'Pago Móvil', isCash: false, isActive: true, currency: 'VES', requiresReference: true },
    { id: 2, name: 'Efectivo USD', isCash: true, isActive: true, currency: 'USD', requiresReference: false },
    { id: 3, name: 'Efectivo Bs.S', isCash: true, isActive: true, currency: 'Bs.S', requiresReference: true },
    { id: 4, name: 'Efectivo Archivado', isCash: true, isActive: false, currency: 'VES', requiresReference: true },
    { id: 5, name: 'Efectivo Borrado', isCash: true, isDeleted: true, currency: 'VES', requiresReference: true },
  ];

  it('1. resolves the active cash method matching the drawer local currency', () => {
    const local = resolveDefaultPhysicalPaymentMethod(methods, 'VES');
    const usd = resolveDefaultPhysicalPaymentMethod(methods, 'USD');

    assert.strictEqual(local?.id, 3);
    assert.strictEqual(local?.requiresReference, true);
    assert.strictEqual(usd?.id, 2);
    assert.strictEqual(usd?.requiresReference, false);
    assert.strictEqual(resolveDefaultPhysicalPaymentMethod(methods, null), null);
    assert.strictEqual(resolveDefaultPhysicalPaymentMethod(null, 'VES'), null);
  });

  it('2. requires a trimmed 5+ char reference only for annotated methods and names the method', () => {
    const required = resolveDefaultPhysicalPaymentMethod(methods, 'VES');
    const optional = resolveDefaultPhysicalPaymentMethod(methods, 'USD');

    assert.match(validatePaymentReference(required, '   '), /Efectivo Bs\.S/);
    assert.match(validatePaymentReference(required, '1234'), /Efectivo Bs\.S/);
    assert.match(validatePaymentReference(required, '1234'), /5 dígitos/);
    assert.strictEqual(validatePaymentReference(required, '  REF-123  '), null);
    assert.strictEqual(validatePaymentReference(optional, ''), null);
  });

  it('3. CashInModal/CashOutModal wire default-method required state, inline error and trimmed referenceNumber', () => {
    for (const [label, source] of [['CashInModal', cashInSource], ['CashOutModal', cashOutSource]]) {
      assert.match(source, /getActivePaymentMethods\(\)/, `${label}: loads active methods`);
      assert.match(source, /resolveDefaultPhysicalPaymentMethod\(methods, localCurrencyCode\)/, `${label}: resolves default method`);
      assert.match(source, /const referenceRequired = Boolean\(defaultMethod\?\.requiresReference\);/, `${label}: required flag`);
      assert.match(source, /validatePaymentReference\(defaultMethod, reference\)/, `${label}: inline validation`);
      assert.match(source, /setReference\(''\);/, `${label}: clears stale reference on close`);
      assert.match(source, /\.\.\.\(normalizedReference \? \{ referenceNumber: normalizedReference \} : \{\}\),/, `${label}: trimmed posting`);
    }
  });

  it('4. PettyCashExpenseModal applies the resolved cash method requiresReference and posts the trimmed receipt reference', () => {
    assert.match(pettyCashSource, /resolveDefaultPhysicalPaymentMethod\(/);
    assert.match(pettyCashSource, /const referenceRequired = Boolean\(referenceMethod\?\.requiresReference\);/);
    assert.match(pettyCashSource, /const paymentReferenceError = validatePaymentReference\(referenceMethod, referenceNumber\);/);
    assert.match(pettyCashSource, /referenceNumber: normalizePaymentReference\(referenceNumber\),/);
    assert.match(pettyCashSource, /Referencia del comprobante \{referenceRequired \? '\*' : '\(opcional\)'\}/);
    assert.match(pettyCashSource, /isPettyCashExpenseDraftComplete\(\{[\s\S]*?referenceRequired,/);
    assert.match(pettyCashSource, /validatePettyCashDraft\(\{[\s\S]*?referenceRequired,/);
  });

  it('5. petty cash optional blank reference keeps the CTA enabled, while required methods block blank/short and names the method', () => {
    const optional = { id: 10, name: 'Efectivo Bs.S', isCash: true, isActive: true, currency: 'VES', requiresReference: false };
    const required = { id: 11, name: 'Efectivo Bs.S', isCash: true, isActive: true, currency: 'VES', requiresReference: true };
    const baseDraft = {
      exchangeRate: 36.5,
      amount: 10,
      category: 2,
      concept: 'Compra',
      beneficiary: 'Proveedor',
    };

    assert.strictEqual(validatePaymentReference(optional, ''), null);
    assert.strictEqual(validatePaymentReference(optional, '   '), null);
    assert.match(validatePaymentReference(required, ''), /Efectivo Bs\.S/);
    assert.match(validatePaymentReference(required, '   '), /Efectivo Bs\.S/);
    assert.match(validatePaymentReference(required, '1234'), /Efectivo Bs\.S/);
    assert.match(validatePaymentReference(required, '1234'), /5 dígitos/);
    assert.strictEqual(validatePaymentReference(required, '  REF-123  '), null);

    assert.strictEqual(
      isPettyCashExpenseDraftComplete({ ...baseDraft, referenceNumber: '   ', referenceRequired: false }),
      true
    );
    assert.strictEqual(
      isPettyCashExpenseDraftComplete({ ...baseDraft, referenceNumber: '   ', referenceRequired: true }),
      false
    );
    assert.strictEqual(
      validatePettyCashDraft({ ...baseDraft, referenceNumber: '   ', referenceRequired: false }),
      null
    );
    assert.match(
      validatePettyCashDraft({ ...baseDraft, referenceNumber: '   ', referenceRequired: true }),
      /referencia del comprobante/
    );
    assert.strictEqual(
      validatePettyCashDraft({ ...baseDraft, referenceNumber: '  FAC-1  ', referenceRequired: false }),
      null
    );
  });
});
