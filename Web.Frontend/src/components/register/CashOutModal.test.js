// 8.211-T4b2b2a (S9): CASH OUT usa la moneda local del perfil y replica la regla de efectivo del
// backend (Dual USD/VES entero; Single y Dual no-VES con centavos).
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CashOutModal from './CashOutModal.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'CashOutModal.jsx'), 'utf-8');

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

function useProfile(profile) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function render(overrides = {}) {
  return visibleText(renderToString(
    React.createElement(CashOutModal, {
      isOpen: true,
      onClose: () => {},
      sessionId: 1,
      availableCashBsS: 2000,
      exchangeRate: 50,
      user: { id: 1, name: 'Admin' },
      onSuccess: () => {},
      ...overrides,
    })
  ));
}

describe('CashOutModal — moneda local y precisión [8.211-T4b2b2a]', () => {
  beforeEach(() => storage.clear());

  it('1. Dual USD/VES keeps the integer-only Bs.S input', () => {
    useProfile({
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      primaryCurrencySymbol: '$',
      secondaryCurrencyCode: 'VES',
      secondaryCurrencySymbol: 'Bs.S',
      isConfigured: true,
    });
    const html = render();

    assert.match(html, /Retiro de efectivo de caja/);
    assert.match(html, /Cash Out/);
    assert.match(html, /Monto a retirar \*/);
    assert.match(html, /maxLength="12"/);
    assert.match(html, /inputMode="numeric"/);
    assert.match(html, /Solo números enteros sin decimales \(ej\. 10, 50, 100\)/);
    assert.match(html, /0 \/ 40/);
    assert.match(html, /Se registrará como: &quot;Retiro de Caja - Admin&quot;/);
    assert.match(html, /data-autofocus/);
    assert.match(html, /Confirmar retiro/);

    const submitTag = html.match(/<button[^>]*data-testid="cash-out-submit"[^>]*>/)?.[0] ?? '';
    assert.match(submitTag, /disabled/, 'el CTA debe iniciar deshabilitado con el formulario vacío');
  });

  it('2. Single COP accepts fractional cash and shows only the COP label', () => {
    useProfile({
      mode: 'Single',
      primaryCurrencyCode: 'COP',
      primaryCurrencySymbol: 'COP',
      secondaryCurrencyCode: null,
      secondaryCurrencySymbol: null,
      isConfigured: true,
    });
    const html = render();

    assert.match(html, /Monto a retirar \*/);
    assert.match(html, /maxLength="15"/);
    assert.match(html, /inputMode="decimal"/);
    assert.doesNotMatch(html, /Bs\.S/);
    assert.doesNotMatch(html, /USD/);
  });

  it('3. keeps the expense payload, availability guard and idempotency wiring intact', () => {
    assert.match(source, /api\.post\('\/api\/cashdrawer\/transaction'/);
    assert.match(source, /amountLocal: numAmount/);
    assert.match(source, /type: 1, \/\/ Expense/);
    assert.match(source, /source: 6, \/\/ CashOut/);
    assert.match(source, /description: formattedDescription/);
    assert.match(source, /const isSingleMode = mode === MONETARY_MODE_SINGLE/);
    assert.match(source, /const effectiveExchangeRate = isSingleMode \? 1 : Number\(exchangeRate\)/);
    assert.match(source, /const hasRate = effectiveExchangeRate > 0/);
    assert.match(source, /if \(!hasRate\)/);
    assert.match(source, /exchangeRate: effectiveExchangeRate/);
    assert.doesNotMatch(source, /exchangeRate\s*\|\|\s*1/);
    assert.match(source, /numAmount > availableCashBsS/);
    // Verifier S1: the balance guard is Admin-only; non-Admin submits reach the server.
    assert.match(source, /const isAdmin = normalizeRole\(user\?\.role\) === 'Admin'/);
    assert.match(source, /if \(isAdmin && availableCashBsS !== undefined && availableCashBsS !== null && numAmount > availableCashBsS\)/);
    assert.match(source, /requiresIntegerCash && \(!Number\.isInteger\(numAmount\) \|\| numAmount % 1 !== 0\)/);
    assert.match(source, /'Idempotency-Key': cashKeyHolderRef\.current\.getOrCreateKey\(\)/);
  });

  it('4. blocks submission and warns when exchangeRate is 0, null or undefined', () => {
    useProfile({
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      primaryCurrencySymbol: '$',
      secondaryCurrencyCode: 'VES',
      secondaryCurrencySymbol: 'Bs.S',
      isConfigured: true,
    });

    for (const rate of [0, null, undefined]) {
      const html = render({ exchangeRate: rate });
      assert.match(html, /data-testid="cash-out-missing-rate"/);
      assert.match(html, /No hay una tasa de cambio vigente cargada/);
      const submitTag = html.match(/<button[^>]*data-testid="cash-out-submit"[^>]*>/)?.[0] ?? '';
      assert.match(submitTag, /disabled/);
    }
  });

  it('5. Single mode does not warn about a missing rate when exchangeRate is 0 (sends 1)', () => {
    useProfile({
      mode: 'Single',
      primaryCurrencyCode: 'COP',
      primaryCurrencySymbol: 'COP',
      secondaryCurrencyCode: null,
      secondaryCurrencySymbol: null,
      isConfigured: true,
    });
    const html = render({ exchangeRate: 0 });
    assert.doesNotMatch(html, /data-testid="cash-out-missing-rate"/);
  });
});
