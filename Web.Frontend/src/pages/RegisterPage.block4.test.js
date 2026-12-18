// Bloque 4 / S3-S6 (10-caja): shell en Topbar, acciones y filtros en sentence case, cifras con
// el símbolo antes del monto y Single sin la sección USD.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import RegisterPage from './RegisterPage.jsx';
import { AuthProvider } from '../context/AuthContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';
import { AuthorizationProvider } from '../components/authorization/AuthorizationProvider.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'RegisterPage.jsx'), 'utf-8');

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

const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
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

function useProfile(profile) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function plainText(html) {
  return visibleText(html).replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ').trim();
}

function renderPage() {
  return visibleText(renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <AuthorizationProvider>
          <RegisterPage />
        </AuthorizationProvider>
      </ExchangeRateProvider>
    </AuthProvider>
  ));
}

describe('RegisterPage — Bloque 4 (10): shell, acciones y cifras [S3-S6]', () => {
  beforeEach(() => storage.clear());

  it('1. Dual USD/VES: sentence-case actions, no English and no duplicate petty-cash CTA', () => {
    useProfile(DUAL_USD_VES);
    const html = renderPage();

    assert.doesNotMatch(html, /CASH IN|CASH OUT/);
    assert.doesNotMatch(html, /CAJA CHICA/);
    assert.doesNotMatch(html, /REGISTRAR GASTO/);
    for (const label of [
      'Ingreso de caja',
      'Retiro de caja',
      'Adelanto de efectivo',
      'Ir a Cierre',
      'Todos los tipos',
      'Todos los orígenes',
    ]) {
      assert.ok(html.includes(label), `expected "${label}" in the rendered page`);
    }
  });

  it('2. Dual USD/VES: symbol before the amount in both currencies', () => {
    useProfile(DUAL_USD_VES);
    const html = renderPage();

    assert.ok(html.includes('Bs.S 0,00'));
    assert.ok(html.includes('$ 0,00'));
    assert.doesNotMatch(html, /0,00\s*(?:Bs\.S|\$)/);
  });

  it('3. Dual USD/VES: filters row and the 0 de 0 counter pill', () => {
    useProfile(DUAL_USD_VES);
    const html = renderPage();

    assert.match(html, /register-count-pill/);
    assert.match(html, /register-table-filters-container/);
    assert.match(plainText(html), /0 de 0/);
  });

  it('4. Single COP hides USD and $', () => {
    useProfile(SINGLE_COP);
    const html = renderPage();

    assert.match(html, /COP/);
    assert.ok(html.includes('COP 0,00'));
    assert.doesNotMatch(html, /USD/);
    assert.doesNotMatch(html, /\$/);
  });

  it('5. source keeps the Topbar tabs and a sane pagination label', () => {
    assert.match(source, /useTopbarConfig/);
    assert.match(source, /ent-tabs/);
    assert.match(source, /ent-tab-count/);
    assert.match(source, /itemLabel="movimientos"/);
    assert.doesNotMatch(source, /register-subnav|REGISTRAR GASTO|CASH IN|CASH OUT|Tasa Actual/);
  });
});
