// Bloque 4 / S7-S8 (11-caja-chica): cabecera plana sin recarga/cierre, CTA en sentence case,
// subtítulo 1 activo · montos duales, liquidez visible y USD oculto en Single.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import PettyCashPanel from './PettyCashPanel.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const panelSource = fs.readFileSync(path.resolve(__dirname, 'PettyCashPanel.jsx'), 'utf-8');
const panelCss = fs.readFileSync(path.resolve(__dirname, 'PettyCashPanel.css'), 'utf-8');

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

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

const activeExpense = {
  id: 11,
  voucherNumber: 12,
  voucherCode: 'VCC-000012',
  sessionId: 42,
  category: 0,
  currency: 0,
  amountBsS: 350,
  amountUsd: 7,
  historicalRate: 50,
  concept: 'Insumos de limpieza',
  beneficiary: 'Limpieza Total C.A.',
  referenceNumber: 'FAC-350',
  createdByUserId: 7,
  createdAtUtc: '2026-12-11T14:30:00Z',
  authorizedByUserId: 9,
  status: 0,
};

const cancelledExpense = {
  id: 12,
  voucherNumber: 13,
  voucherCode: 'VCC-000013',
  sessionId: 42,
  category: 2,
  currency: 0,
  amountBsS: 100,
  amountUsd: 2,
  historicalRate: 50,
  concept: 'Compra duplicada',
  beneficiary: 'Proveedor Local',
  referenceNumber: 'REC-013',
  createdByUserId: 7,
  createdAtUtc: '2026-12-11T15:00:00Z',
  authorizedByUserId: 9,
  status: 1,
  cancellationReason: 'Duplicado',
};

function useProfile(profile) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

// El punto de estado y su texto viven en nodos distintos; se comparan ya sin etiquetas.
function plainText(html) {
  return visibleText(html).replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ').trim();
}

function renderPanel(overrides = {}) {
  return visibleText(renderToString(
    React.createElement(PettyCashPanel, {
      expenses: [activeExpense, cancelledExpense],
      balances: { bsS: 7500, usd: 150 },
      canViewBalances: true,
      loading: false,
      onRegister: () => {},
      onCancelExpense: () => {},
      onDownloadVoucher: () => {},
      dedicated: true,
      ...overrides,
    })
  ));
}

describe('PettyCashPanel — Bloque 4 (11): cabecera, montos y USD [S7/S8]', () => {
  beforeEach(() => storage.clear());

  it('1. Dual USD/VES: flat header, sentence-case CTA and the 1 activo subtitle', () => {
    useProfile(DUAL_USD_VES);
    const html = renderPanel();

    assert.match(html, /Caja chica del turno/);
    assert.match(html, /1 activo · Bs\.S 350,00 · \$ 7,00/);
    assert.match(html, /Registrar gasto/);
    assert.doesNotMatch(html, /activo\(s\)/);
    assert.doesNotMatch(html, /REGISTRAR GASTO/);
  });

  it('2. Dual USD/VES: physical balances, status pills and no legacy refresh/close glyphs', () => {
    useProfile(DUAL_USD_VES);
    const html = renderPanel();

    assert.match(html, /Efectivo físico Bs\.S:/);
    assert.match(html, /Bs\.S 7\.500,00/);
    assert.match(html, /Efectivo físico USD:/);
    assert.match(html, /\$ 150,00/);
    const text = plainText(html);
    assert.match(text, /• Activo/);
    assert.match(text, /• Anulado/);
    assert.doesNotMatch(html, /[×↻]/);
  });

  it('3. source removes the refresh/close icons and protects the money cells', () => {
    assert.doesNotMatch(panelSource, /RefreshCw/);
    assert.doesNotMatch(panelSource, /\bX\b/);

    const moneyRule = panelCss.match(/:root \.pc-money \{([^}]*)\}/)?.[1] || '';
    assert.match(moneyRule, /white-space:\s*nowrap/);
    assert.match(moneyRule, /font-variant-numeric:\s*tabular-nums/);
    assert.match(moneyRule, /font-family:\s*inherit/);
  });

  it('4. Single COP hides the USD column, the USD balance and the $ symbol', () => {
    useProfile(SINGLE_COP);
    const html = renderPanel();

    assert.match(html, /MONTO COP/);
    assert.match(html, /Efectivo físico COP:/);
    assert.doesNotMatch(html, /MONTO USD/);
    assert.doesNotMatch(html, /Efectivo físico USD/);
    assert.doesNotMatch(html, /\$/);
  });
});
