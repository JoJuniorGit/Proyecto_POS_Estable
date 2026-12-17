// 8.211-T4b2b1 (S9) + Multi-leg Change (S1): el formulario de pago usa la etiqueta local del
// perfil, muestra la equivalencia USD solo cuando el USD pertenece al perfil (Dual) y acepta
// 2 decimales en todos los métodos físicos y electrónicos (sin restricción de enteros).
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import PaymentForm, { buildPaymentFormEntry, resolveCashAmountRules, validatePaymentAmountText } from './PaymentForm.jsx';
import { validatePaymentReference } from '../../utils/paymentReference';

const profileStore = new Map();
globalThis.window = {
  localStorage: {
    getItem(key) {
      return profileStore.has(key) ? profileStore.get(key) : null;
    },
    setItem(key, value) {
      profileStore.set(key, value);
    },
    removeItem(key) {
      profileStore.delete(key);
    },
  },
};

function setProfile(profile) {
  profileStore.set('monetary_profile_client', JSON.stringify(profile));
}

function clearProfile() {
  profileStore.delete('monetary_profile_client');
}

function renderPaymentForm() {
  return renderToString(
    <PaymentForm
      methods={[{ id: 1, name: 'Efectivo', isCash: true }]}
      remainingBsS={100}
      exchangeRate={3600}
      onAddPayment={() => {}}
    />
  ).replace(/<!-- -->/g, '');
}

const dualUsdCop = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'COP',
  secondaryCurrencySymbol: 'COP',
  isConfigured: true,
};

const dualUsdVes = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

const singleCop = {
  mode: 'Single',
  primaryCurrencyCode: 'COP',
  primaryCurrencySymbol: 'COP',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

describe('PaymentForm monetary profile labels [8.211-T4b2b1]', () => {
  beforeEach(clearProfile);

  it('1. Dual USD/COP labels the amount in COP and keeps the USD equivalent', () => {
    setProfile(dualUsdCop);
    const html = renderPaymentForm();

    assert.match(html, /Monto \(COP\)/);
    assert.match(html, /Equivalente USD/);
    assert.match(html, /USD/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('2. Single COP labels the amount in COP and hides the USD equivalent', () => {
    setProfile(singleCop);
    const html = renderPaymentForm();

    assert.match(html, /Monto \(COP\)/);
    assert.doesNotMatch(html, /Equivalente/);
    assert.doesNotMatch(html, /USD/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('3. Dual USD/VES keeps the Bs.S local label and the USD equivalent', () => {
    setProfile(dualUsdVes);
    const html = renderPaymentForm();

    assert.match(html, /Monto \(Bs\.S\)/);
    assert.match(html, /Equivalente USD/);
  });

  it('4. autofocuses the main amount input and shows the decimal cash hint', () => {
    setProfile(dualUsdVes);
    const html = renderPaymentForm();
    const __dirname = path.dirname(fileURLToPath(import.meta.url));
    const source = fs.readFileSync(path.resolve(__dirname, 'PaymentForm.jsx'), 'utf-8');

    assert.match(html, /id="pf-amount"[^>]*data-autofocus/);
    assert.strictEqual((html.match(/data-autofocus/g) || []).length, 1);
    assert.match(html, /placeholder="0\.00"/);
    assert.doesNotMatch(html, /10 o 10\.00/);
    assert.ok(source.includes('Efectivo: acepta centavos (ej: 15.01).'));
    assert.ok(source.includes('resolveSuggestedPaymentAmount(remainingBsS, false)'));
    assert.ok(!source.includes('solo enteros'));
    assert.ok(!source.includes('requiresIntegerInput'));
  });
});

describe('PaymentForm legacy cash rule helper [8.211-T4b2b1]', () => {
  // El helper compartido se conserva para los modales de caja (CashIn/CashOut/CashAdvance);
  // el checkout ya no aplica restricción de enteros a los métodos físicos (S1).
  it('1. Dual USD/VES keeps the legacy register helper parity', () => {
    assert.deepStrictEqual(
      resolveCashAmountRules({ mode: 'Dual', secondaryCurrencyCode: 'VES' }),
      { requiresIntegerCash: true, allowsFractionalCash: false }
    );
  });

  it('2. Single accepts fractional cash regardless of the primary currency', () => {
    assert.deepStrictEqual(
      resolveCashAmountRules({ mode: 'Single', secondaryCurrencyCode: null }),
      { requiresIntegerCash: false, allowsFractionalCash: true }
    );
  });

  it('3. Dual with a non-VES secondary accepts fractional cash', () => {
    assert.deepStrictEqual(
      resolveCashAmountRules({ mode: 'Dual', secondaryCurrencyCode: 'COP' }),
      { requiresIntegerCash: false, allowsFractionalCash: true }
    );
  });
});

// 14B/S1 + Multi-leg Change S1: el monto capturado usa el parser canónico (miles + coma decimal)
// y acepta 2 decimales en efectivo físico y métodos electrónicos.
describe('PaymentForm amount parsing and cash validation [14B/S1]', () => {
  it('1. parses "12.345,67" without corrupting it', () => {
    const result = validatePaymentAmountText('12.345,67', { isCashSelected: false });

    assert.strictEqual(result.parsedCents, 1234567);
    assert.strictEqual(result.isValidNum, true);
    assert.strictEqual(result.isAmountValid, true);
    assert.strictEqual(result.hasDecimalError, false);
  });

  it('2. parses "1.500" as fifteen hundred in local mode', () => {
    const result = validatePaymentAmountText('1.500', {
      isCashSelected: true,
      requiresIntegerCash: true,
    });

    assert.strictEqual(result.parsedCents, 150000);
    assert.strictEqual(result.isIntegerOrZeroDecimal, true);
    assert.strictEqual(result.isAmountValid, true);
  });

  it('3. physical cash accepts cents and mixed-decimal amounts (no integer-only restriction)', () => {
    const cents = validatePaymentAmountText('15,01', {
      isCashSelected: true,
      requiresIntegerCash: true,
    });
    assert.strictEqual(cents.parsedCents, 1501);
    assert.strictEqual(cents.hasDecimalError, false);
    assert.strictEqual(cents.isAmountValid, true);

    const mixed = validatePaymentAmountText('12.345,67', {
      isCashSelected: true,
      requiresIntegerCash: true,
    });
    assert.strictEqual(mixed.parsedCents, 1234567);
    assert.strictEqual(mixed.hasDecimalError, false);
    assert.strictEqual(mixed.isAmountValid, true);
  });

  it('4. physical cash accepts whole numbers and two-decimal amounts', () => {
    for (const text of ['10', '10.00', '10,00', '15.01', '15,01', '1234,56']) {
      const result = validatePaymentAmountText(text, {
        isCashSelected: true,
        requiresIntegerCash: true,
      });
      assert.strictEqual(result.isAmountValid, true, `"${text}" must be valid physical cash`);
      assert.strictEqual(result.hasDecimalError, false);
    }
  });

  it('5. electronic and non-cash contexts accept fractional amounts', () => {
    const result = validatePaymentAmountText('12.345,67', {
      isCashSelected: true,
      requiresIntegerCash: false,
    });
    assert.strictEqual(result.isAmountValid, true);
    assert.strictEqual(result.hasDecimalError, false);
  });

  it('6. rejects empty, zero and non-numeric input', () => {
    for (const text of ['', '   ', '0', 'abc', '12a']) {
      const result = validatePaymentAmountText(text, { isCashSelected: false });
      assert.strictEqual(result.isValidNum, false, `"${text}" must be invalid`);
      assert.strictEqual(result.isAmountValid, false);
    }
  });

  it('7. parses USD payment inputs in decimal mode ("1.500" -> 1.50)', () => {
    const usdDot = validatePaymentAmountText('1.500', { isCashSelected: true, isUsd: true });
    assert.strictEqual(usdDot.parsedCents, 150);
    assert.strictEqual(usdDot.isValidNum, true);
    assert.strictEqual(usdDot.isAmountValid, true);

    const usdComma = validatePaymentAmountText('12,50', { isCashSelected: false, isUsd: true });
    assert.strictEqual(usdComma.parsedCents, 1250);
    assert.strictEqual(usdComma.isAmountValid, true);

    const usdGrouped = validatePaymentAmountText('1.234,56', { isCashSelected: false, isUsd: true });
    assert.strictEqual(usdGrouped.parsedCents, 123456);
    assert.strictEqual(usdGrouped.isAmountValid, true);
  });

  it('8. builds decimal physical-cash payment entries (e.g. 15,01 Bs.S)', () => {
    const entry = buildPaymentFormEntry({
      selectedMethod: { id: 1, name: 'Efectivo Bs.S', isCash: true, currency: 'VES' },
      parsedCents: 1501,
      exchangeRate: 50,
      profile: { mode: 'Dual', primaryCurrencyCode: 'USD', secondaryCurrencyCode: 'VES' },
      uid: 'cash-dec-1',
    });

    assert.strictEqual(entry.currency, 'VES');
    assert.strictEqual(entry.amountBsS, 15.01);
    assert.strictEqual(entry.amountUsd, 0.3);
    assert.strictEqual(entry.isCash, true);
  });
});

describe('PaymentForm reference validation (requiresReference single source)', () => {
  it('1. requires a trimmed 5+ char reference only when requiresReference is true', () => {
    const required = { id: 2, name: 'Pago Móvil', isCash: false, requiresReference: true };
    assert.match(validatePaymentReference(required, '   '), /Pago Móvil/);
    assert.match(validatePaymentReference(required, ''), /requiere un número de referencia/);
    assert.match(validatePaymentReference(required, '1234'), /5 dígitos/);
    assert.strictEqual(validatePaymentReference(required, '  REF-123  '), null);
  });

  it('2. allows blank references on electronic methods when requiresReference is false', () => {
    const optional = { id: 2, name: 'Pago Móvil', isCash: false, requiresReference: false };
    assert.strictEqual(validatePaymentReference(optional, ''), null);
    assert.strictEqual(validatePaymentReference(optional, '   '), null);
    assert.strictEqual(validatePaymentReference({ name: 'Pago Móvil', isCash: false }, ''), null);
  });

  it('3. trims padded references and maps blank to null deterministically', () => {
    const method = { id: 2, name: 'Pago Móvil', isCash: false, requiresReference: true, currency: 'VES' };
    const profile = { mode: 'Dual', primaryCurrencyCode: 'USD', secondaryCurrencyCode: 'VES' };
    const padded = buildPaymentFormEntry({
      selectedMethod: method,
      parsedCents: 10000,
      exchangeRate: 50,
      reference: '  REF-123  ',
      profile,
      uid: 'pay-ref-1',
    });
    const blank = buildPaymentFormEntry({
      selectedMethod: { ...method, requiresReference: false },
      parsedCents: 10000,
      exchangeRate: 50,
      reference: '   ',
      profile,
      uid: 'pay-ref-2',
    });

    assert.strictEqual(padded.reference, 'REF-123');
    assert.strictEqual(blank.reference, null);
  });

  it('4. switching methods clears stale reference text and validation error and derives required state from Boolean(flag)', () => {
    const source = fs.readFileSync(path.resolve(path.dirname(fileURLToPath(import.meta.url)), 'PaymentForm.jsx'), 'utf-8');
    assert.match(source, /const requiresReference = Boolean\(selectedMethod\?\.requiresReference\);/);
    assert.match(
      source,
      /setSelectedMethodId\(e\.target\.value\);\s*\n\s*setReference\(''\);\s*\n\s*setReferenceError\(null\);/
    );
    assert.match(source, /\{requiresReference && \(/);
  });
});
