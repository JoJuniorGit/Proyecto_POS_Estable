// T5 (Paso 13 / 8.188, S2): modal de cierre de la sesión de caja con conteo USD opcional.
// Paridad WPF: el conteo Bs.S es obligatorio, el USD es opcional y su ausencia no cambia el
// contrato anterior del cierre (actualClosingBalanceUsd null).
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CashDrawerCloseModal, { CASH_DRAWER_CLOSE_TITLE } from './CashDrawerCloseModal.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'CashDrawerCloseModal.jsx'), 'utf-8');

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

// React intercala marcadores de comentario entre nodos de texto en SSR.
function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function render(props = {}) {
  return visibleText(renderToString(
    React.createElement(CashDrawerCloseModal, {
      isOpen: true,
      onClose: () => {},
      sessionId: 42,
      exchangeRate: 36.5,
      expectedCashBsS: 1250.5,
      expectedCashUsd: 20,
      role: 'Admin',
      onSuccess: () => {},
      ...props,
    })
  ));
}

describe('CashDrawerCloseModal [T5]', () => {
  beforeEach(() => storage.clear());

  it('1. renders the blind-close fields with the optional USD count', () => {
    const html = render();

    assert.strictEqual(CASH_DRAWER_CLOSE_TITLE, 'Cierre de caja');
    assert.match(html, /Efectivo Bs\.S contado \*/);
    assert.match(html, /Efectivo USD contado \(opcional\)/);
    assert.match(html, /El conteo en USD es opcional; si se deja vacío, el cierre se registra solo con moneda local\. El Reporte Z se procesa desde Cierre Diario\./);
    assert.match(html, /Tasa:/);
    assert.match(html, /Bs\.S 36,50 \/ USD/);
    assert.match(html, /modal-header-pill/);
    assert.match(html, /data-autofocus/);
    assert.match(html, /placeholder="0,00"/);
    assert.match(source, /onFocus=\{\(e\) => e\.target\.select\(\)\}/);
    assert.doesNotMatch(html, /CONFIRMAR CIERRE/);
    assert.match(html, />Confirmar cierre</);
  });

  it('2. shows the theoretical USD only when the supervisor read is available', () => {
    assert.match(render({ expectedCashUsd: 20 }), /EFECTIVO ESPERADO USD/);
    assert.match(render({ expectedCashUsd: 20 }), /\$ 20,00/);

    const withoutUsd = render({ expectedCashUsd: null });
    assert.match(withoutUsd, /EFECTIVO ESPERADO USD[\s\S]*No disponible/);
  });

  it('3. posts the close through the shared API with actualClosingBalanceUsd and expectedSessionId', () => {
    assert.match(source, /closeCashDrawerSession/);
    assert.match(source, /buildCashDrawerClosePayload/);
    assert.match(source, /canCloseCashDrawerSession/);
    assert.match(source, /sessionId\s*=\s*null/);
    assert.match(source, /expectedSessionId:\s*sessionId/);
  });

  it('4. never renders empty parentheses or concatenated physical-method rows', () => {
    const html = render({
      physicalMethodBalances: [
        { paymentMethodId: 1, name: 'Efectivo Bs.S', currencyCode: '', currentBalance: 7500 },
        { paymentMethodId: 2, name: 'Efectivo USD', currencyCode: 'USD', currencySymbol: '$', currentBalance: 100 },
      ],
    });

    assert.doesNotMatch(html, /\(\s*\)/);
    assert.doesNotMatch(html, /\):\s*0,00/);
    // Label and amount must be separate nodes: a single concatenated text node would mean the
    // row renders "Efectivo Bs.S7.500,00" (or "USD 100,00" glued to the label).
    assert.match(html, /<span>Efectivo Bs\.S<\/span><span class="regmod-method-amount">7\.500,00<\/span>/);
    assert.match(html, /<span>Efectivo USD<\/span><span class="regmod-method-amount">\$ 100,00<\/span>/);
  });

  it('5. renders the footer after the modal body inside the dialog', () => {
    const html = render();

    assert.ok(html.indexOf('modal-footer') > html.indexOf('modal-body'));
    assert.match(html, />Confirmar cierre</);
  });

  it('6. Single registers only the local count and hides the USD card and rate pill', () => {
    useProfile({
      mode: 'Single',
      primaryCurrencyCode: 'COP',
      primaryCurrencySymbol: 'COP',
      secondaryCurrencyCode: null,
      secondaryCurrencySymbol: null,
      isConfigured: true,
    });
    const html = render();

    assert.match(html, /EFECTIVO ESPERADO COP/);
    assert.match(html, /Efectivo COP contado \*/);
    assert.match(html, /COP 1\.250,50/);
    assert.doesNotMatch(html, /EFECTIVO ESPERADO USD/);
    assert.doesNotMatch(html, /Efectivo USD contado/);
    assert.doesNotMatch(html, /modal-header-pill/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('7. parses the optional USD field in decimal mode on blur', () => {
    assert.match(source, /blurFormat\(usdText, setUsdText, \{ mode: 'decimal' \}\)/);
    assert.match(source, /blurFormat\(localText, setLocalText\)/);
  });

  it('8. S1: denies Cashier defensively even with canCloseCashDrawer and allows Manager', () => {
    const cashierHtml = render({
      role: 'Cashier',
      user: { role: 'Cashier', canCloseCashDrawer: true },
    });
    assert.match(cashierHtml, /No tienes permiso para cerrar la sesión de caja/);
    assert.doesNotMatch(cashierHtml, /Efectivo Bs\.S contado/);
    assert.doesNotMatch(cashierHtml, /Confirmar cierre/);

    const managerHtml = render({
      role: 'Manager',
      user: { role: 'Manager', canCloseCashDrawer: false },
    });
    assert.match(managerHtml, /Efectivo Bs\.S contado \*/);
    assert.match(managerHtml, /Confirmar cierre/);
    assert.doesNotMatch(managerHtml, /EFECTIVO ESPERADO/);
    assert.match(source, /closeRole !== 'Cashier'/);
  });
});
