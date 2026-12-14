// 8.211-T4b2b1 (S9): el formulario de pago usa la etiqueta local del perfil, muestra la
// equivalencia USD solo cuando el USD pertenece al perfil (Dual) y alinea la validación de
// efectivo con el backend: Dual USD/VES exige enteros; Single y Dual no-VES aceptan centavos.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import PaymentForm, { resolveCashAmountRules, validatePaymentAmountText } from './PaymentForm.jsx';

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

  it('4. autofocuses the main amount input and uses the comma cash hint', () => {
    setProfile(dualUsdVes);
    const html = renderPaymentForm();
    const __dirname = path.dirname(fileURLToPath(import.meta.url));
    const source = fs.readFileSync(path.resolve(__dirname, 'PaymentForm.jsx'), 'utf-8');

    assert.match(html, /id="pf-amount"[^>]*data-autofocus/);
    assert.strictEqual((html.match(/data-autofocus/g) || []).length, 1);
    assert.ok(source.includes("'Efectivo: solo enteros (ej: 10 o 10,00).'"));
    assert.ok(!source.includes("'Efectivo: solo enteros (ej: 10 o 10.00).'"));
  });
});

describe('PaymentForm cash validation rules [8.211-T4b2b1]', () => {
  it('1. Dual USD/VES keeps the integer cash rule', () => {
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

// 14B/S1: el monto capturado usa el parser canónico (miles + coma decimal) y conserva la
// validación de efectivo entero del backend.
describe('PaymentForm amount parsing and cash validation [14B/S1]', () => {
  it('1. parses "12.345,67" without corrupting it', () => {
    const result = validatePaymentAmountText('12.345,67', { isCashSelected: false });

    assert.strictEqual(result.parsedCents, 1234567);
    assert.strictEqual(result.isValidNum, true);
    assert.strictEqual(result.isAmountValid, true);
    assert.strictEqual(result.hasDecimalError, false);
  });

  it('2. parses "1.500" as fifteen hundred in the integer-cash path', () => {
    const result = validatePaymentAmountText('1.500', {
      isCashSelected: true,
      requiresIntegerCash: true,
    });

    assert.strictEqual(result.parsedCents, 150000);
    assert.strictEqual(result.isIntegerOrZeroDecimal, true);
    assert.strictEqual(result.isAmountValid, true);
  });

  it('3. integer cash still rejects cents and mixed-decimal amounts', () => {
    const cents = validatePaymentAmountText('15,01', {
      isCashSelected: true,
      requiresIntegerCash: true,
    });
    assert.strictEqual(cents.parsedCents, 1501);
    assert.strictEqual(cents.hasDecimalError, true);
    assert.strictEqual(cents.isAmountValid, false);

    const mixed = validatePaymentAmountText('12.345,67', {
      isCashSelected: true,
      requiresIntegerCash: true,
    });
    assert.strictEqual(mixed.parsedCents, 1234567);
    assert.strictEqual(mixed.hasDecimalError, true);
    assert.strictEqual(mixed.isAmountValid, false);
  });

  it('4. integer cash accepts whole numbers with .00', () => {
    for (const text of ['10', '10.00', '10,00']) {
      const result = validatePaymentAmountText(text, {
        isCashSelected: true,
        requiresIntegerCash: true,
      });
      assert.strictEqual(result.isAmountValid, true, `"${text}" must be valid integer cash`);
    }
  });

  it('5. non-integer contexts accept fractional amounts', () => {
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
});
