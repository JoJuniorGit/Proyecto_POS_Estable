import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import React from 'react';
import { renderToString } from 'react-dom/server';
import SaleRecoveryModal from './SaleRecoveryModal.jsx';

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

describe('SaleRecoveryModal (structural, SSR)', () => {
  beforeEach(() => storage.clear());

  it('1. renders structured summary with exact singular pluralization (1 artículo)', () => {
    const html = visibleText(renderToString(React.createElement(SaleRecoveryModal, {
      isOpen: true,
      recovery: { customerName: 'María Rodríguez', itemCount: 1, totalUSD: 4.3 },
      onRecover: () => {},
      onDiscard: () => {},
    })));

    assert.match(html, /Venta sin finalizar detectada/);
    assert.match(html, /María Rodríguez/);
    assert.match(html, /1 artículo/);
    assert.ok(!html.includes('artículo(s)'), 'must never render artículo(s)');
    assert.match(html, /¿Desea retomar esta venta donde la dejó\?/);
    assert.ok(html.indexOf('Descartar') < html.indexOf('Recuperar venta'), 'Descartar must be left of Recuperar venta');
  });

  it('2. renders plural artículos and Bs.S equivalent in Dual mode when draft has totalBsS', () => {
    storage.set('monetary_profile_client', JSON.stringify({
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      primaryCurrencySymbol: '$',
      secondaryCurrencyCode: 'VES',
      secondaryCurrencySymbol: 'Bs.S',
      isConfigured: true,
    }));

    const html = visibleText(renderToString(React.createElement(SaleRecoveryModal, {
      isOpen: true,
      recovery: { customerName: '', itemCount: 3, totalUSD: 10, totalBsS: 365 },
      onRecover: () => {},
      onDiscard: () => {},
    })));

    assert.match(html, /Sin cliente asignado/);
    assert.match(html, /3 artículos/);
    assert.match(html, /Bs\.S/);
  });
});
