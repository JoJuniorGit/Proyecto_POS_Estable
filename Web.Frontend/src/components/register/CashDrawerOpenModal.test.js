// 8.211-T4b2b2a (S9): la apertura de caja etiqueta el fondo local con el símbolo del perfil y
// oculta la segunda gaveta en Single. La cabecera y el pie unificados son contrato del Modal.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CashDrawerOpenModal from './CashDrawerOpenModal.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'CashDrawerOpenModal.jsx'), 'utf-8');

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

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

const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

function useProfile(profile) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function render() {
  return visibleText(renderToString(
    React.createElement(CashDrawerOpenModal, {
      isOpen: true,
      onClose: () => {},
      exchangeRate: 400,
      onSuccess: () => {},
    })
  ));
}

describe('CashDrawerOpenModal — perfil monetario [8.211-T4b2b2a]', () => {
  beforeEach(() => storage.clear());

  it('1. Dual USD/COP renders both drawers, the rate pill and the USD equivalence', () => {
    useProfile(DUAL_USD_COP);
    const html = render();

    assert.match(html, /Apertura de caja/);
    assert.match(html, /Fondo inicial COP \*/);
    assert.match(html, /Fondo inicial USD \*/);
    assert.match(html, /Tasa: COP [\d.,]+ \/ USD/);
    assert.match(html, /Equivalente USD del fondo local/);
    assert.match(html, /Abrir caja/);
    assert.match(html, /Cancelar/);
  });

  it('2. Single COP renders only the local drawer without USD, rate or equivalence', () => {
    useProfile(SINGLE_COP);
    const html = render();

    assert.match(html, /Fondo inicial COP \*/);
    assert.match(html, /data-autofocus/);
    assert.doesNotMatch(html, /Fondo inicial USD/);
    assert.doesNotMatch(html, /USD/);
    assert.doesNotMatch(html, /\$/);
    assert.doesNotMatch(html, /Tasa:/);
    assert.doesNotMatch(html, /Equivalente/);
    // Single keeps the local drawer at full width: no two-column grid.
    assert.doesNotMatch(html, /cf-grid-2/);
  });

  it('3. Dual USD/VES keeps the Bs.S local drawer and the USD drawer', () => {
    useProfile(DUAL_USD_VES);
    const html = render();

    assert.match(html, /Fondo inicial Bs\.S \*/);
    assert.match(html, /Fondo inicial USD \*/);
    assert.match(html, /Tasa: Bs\.S [\d.,]+ \/ USD/);
    assert.match(html, /cf-grid-2/);
  });

  it('4. keeps the open payload, method breakdown and idempotency key wiring', () => {
    assert.match(source, /buildCashDrawerOpenPayload\(\{/);
    assert.match(source, /payload\.methodBalances = methodBalances;/);
    assert.match(source, /openCashDrawerSession\(payload, \{/);
    assert.match(source, /idempotencyKey: idempotencyHolderRef\.current\.getKey\(signature\)/);
    assert.match(source, /createIdempotentAttemptHolder\(\)/);
    assert.match(source, /data-testid="cash-drawer-open-submit"/);
  });
});
