// Bloque 5 — Frente 1 (12-cierre-diario): S1 input compuesto, S2 copy/arqueo USD, S3 tipografía/CTA.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import RegisterClosePage, { filterUsedClosureDetails, resolveVisibleMethods } from './RegisterClosePage.jsx';
import { AuthProvider } from '../context/AuthContext';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const pagePath = path.resolve(__dirname, 'RegisterClosePage.jsx');
const cssPath = path.resolve(__dirname, 'RegisterClosePage.css');
const source = fs.readFileSync(pagePath, 'utf-8');
const css = fs.readFileSync(cssPath, 'utf-8');

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };
globalThis.sessionStorage = {
  getItem: () => JSON.stringify({ id: 1, name: 'Admin Test', cedula: 'V-1', role: 'Admin' }),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

const DUAL_USD_COP = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'COP',
  secondaryCurrencySymbol: 'COP',
  isConfigured: true,
};

const SINGLE_COP = {
  mode: 'Single',
  primaryCurrencyCode: 'COP',
  primaryCurrencySymbol: 'COP',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

const METHODS = [
  { id: 1, name: 'Efectivo local', currency: 'COP' },
  { id: 2, name: 'Efectivo USD', currency: 'USD' },
];

function useProfile(profile) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function renderPage() {
  return renderToString(
    <AuthProvider>
      <RegisterClosePage />
    </AuthProvider>
  ).replace(/<!--[\s\S]*?-->/g, '');
}

describe('RegisterClosePage — Bloque 5 (S1-S3)', () => {
  beforeEach(() => storage.clear());

  it('S2: elimina el anglicismo Blind Close y usa Cierre ciego de caja', () => {
    useProfile(DUAL_USD_COP);
    const html = renderPage();

    assert.match(html, /Cierre ciego de caja/);
    assert.doesNotMatch(html, /Blind Close/);
    assert.doesNotMatch(source, /Blind Close/);
  });

  it('S2: Single oculta métodos USD y la tasa informativa', () => {
    useProfile(SINGLE_COP);
    const html = renderPage();

    assert.doesNotMatch(html, /Tasa del Día/);
    assert.doesNotMatch(html, /USD/);
    assert.doesNotMatch(html, /\$/);
    assert.match(source, /visibleMethods\.map/);
  });

  it('S2: resolveVisibleMethods filtra USD en Single y conserva ambos en Dual', () => {
    const single = resolveVisibleMethods(METHODS, SINGLE_COP);
    assert.deepStrictEqual(single.map((method) => method.id), [1]);

    const dual = resolveVisibleMethods(METHODS, DUAL_USD_COP);
    assert.deepStrictEqual(dual.map((method) => method.id), [1, 2]);
  });

  it('S2: el payload usa solo métodos declarables (físicos en Cashier), sin currency y conserva actualClosingBalanceUsd', () => {
    const payloadSection = source.match(/const payloadAmounts[\s\S]*?(?=\n\s*try)/);
    assert.ok(payloadSection, 'payloadAmounts must exist');

    const payload = payloadSection[0];
    assert.match(source, /payloadDeclaredMethods = isCashier \? cashierPhysicalMethods : visibleMethods/);
    assert.match(payload, /payloadDeclaredMethods\.map/);
    assert.match(payload, /paymentMethodId/);
    assert.match(payload, /paymentMethodName/);
    assert.match(payload, /amount/);
    assert.doesNotMatch(payload, /currency\s*:/);
    assert.match(
      source,
      /closeShift\(\s*payloadAmounts\s*,\s*actualClosingBalanceUsd\s*,\s*idempotencyKey\s*,\s*nextOpeningFunds\s*\)/
    );
  });

  it('S4: carga solo los métodos con movimientos del turno actual', () => {
    assert.match(source, /getCurrentShiftPaymentMethods/);
    assert.match(source, /No hay métodos de pago con movimientos en el turno actual/);

    const loadSection = source.match(/const loadInitialData[\s\S]*?finally/);
    assert.ok(loadSection, 'loadInitialData must exist');
    assert.match(loadSection[0], /getCurrentShiftPaymentMethods\(\)/);
    assert.match(loadSection[0], /getActivePaymentMethods\(\)/);
  });

  it('S4: el Reporte Z oculta los métodos sin movimientos del cierre', () => {
    const rows = [
      { paymentMethodName: 'Efectivo Bs.S', declaredAmount: 855, systemAmount: 800, difference: 55 },
      { paymentMethodName: 'Tarjeta de Crédito (TDC)', declaredAmount: 0, systemAmount: 0, difference: 0 },
      { paymentMethodName: 'Efectivo USD', declaredAmount: 0, systemAmount: 10, difference: -10 },
    ];

    assert.deepStrictEqual(
      filterUsedClosureDetails(rows).map((row) => row.paymentMethodName),
      ['Efectivo Bs.S', 'Efectivo USD']
    );
    assert.deepStrictEqual(filterUsedClosureDetails(null), []);
    assert.match(source, /filterUsedClosureDetails/);
  });

  it('S3: elimina el conteo USD independiente y deriva el único monto USD de las filas físicas', () => {
    assert.match(source, /Efectivo físico \{usdCurrencyLabel\} declarado/);
    assert.match(source, /derivePhysicalUsdTotal/);
    assert.doesNotMatch(source, /conteo independiente/);
    assert.doesNotMatch(source, /usdCountText/);
  });

  it('S1/S3: input compuesto, cifras tabulares, tarjetas planas y CTA violeta de página', () => {
    assert.match(source, /rcl-amount-input/);
    assert.match(source, /rcl-amount-prefix/);
    assert.match(source, /rcl-amount-field/);
    assert.match(source, /rcl-submit-btn/);

    assert.match(css, /\.rcl-amount-input\s*\{/);
    assert.match(css, /\.rcl-amount-prefix\s*\{/);
    assert.match(css, /tabular-nums/);
    assert.match(css, /#7C3AED/);
    assert.match(css, /#6D28D9/);
    assert.match(css, /#5B21B6/);
    assert.match(css, /box-shadow:\s*none/);
  });
});
