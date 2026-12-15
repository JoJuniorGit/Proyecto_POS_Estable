import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CashAdvanceModal from './CashAdvanceModal.jsx';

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

// React intercala marcadores de comentario entre nodos de texto en SSR.
function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function render(physicalMethodBalances, userRole = 'Admin') {
  return visibleText(renderToString(
    React.createElement(CashAdvanceModal, {
      isOpen: true,
      onClose: () => {},
      sessionId: 1,
      availableCashBsS: 2000,
      exchangeRate: 50,
      user: { id: 1, name: 'Admin', role: userRole },
      physicalMethodBalances,
      onSuccess: () => {},
    })
  ));
}

describe('CashAdvanceModal - physical dispenser [8.212-WU5]', () => {
  beforeEach(() => {
    storage.clear();
    storage.set('monetary_profile_client', JSON.stringify(DUAL_USD_VES));
  });

  it('renders the sole physical method, its balance and the projection', () => {
    const html = render([
      {
        paymentMethodId: 10,
        name: 'Caja Bs.S',
        currencyCode: 'VES',
        currencySymbol: 'Bs.S',
        currentBalance: 500,
        isActive: true,
        canDispense: true,
      },
    ]);

    assert.match(html, /Método físico que entrega el efectivo/);
    assert.match(html, /Caja Bs\.S/);
    assert.match(html, /Disponible:[\s\S]*Bs\.S 500,00/);
    assert.match(html, /Existencia actual: Bs\.S 500,00/);
  });

  it('shows the dispensed balance in the header instead of the legacy local cap', () => {
    const html = render([
      {
        paymentMethodId: 11,
        name: 'Caja USD',
        currencyCode: 'USD',
        currencySymbol: '$',
        currentBalance: 25,
        isActive: true,
        canDispense: true,
      },
    ]);

    assert.match(html, /Disponible en método físico/);
    assert.match(html, /\$ 25,00/);
  });

  it('never renders empty parentheses and keeps option availability aligned with the header', () => {
    const html = render([
      {
        paymentMethodId: 12,
        name: 'Efectivo Bs.S',
        currencyCode: '',
        currencySymbol: '',
        currentBalance: 7500,
        isActive: true,
        canDispense: true,
      },
    ]);

    assert.doesNotMatch(html, /\(\s*\)/);
    const headerValue = html.match(
      /Disponible en método físico<\/span><span class="regmod-availability-value">([^<]+)<\/span>/
    )?.[1];
    const optionValue = html.match(/<option[^>]*>Efectivo Bs\.S — Disponible: ([^<]+)<\/option>/)?.[1];
    assert.strictEqual(headerValue, '7.500,00', 'the top availability card keeps the funded balance');
    assert.strictEqual(optionValue, headerValue, 'the option must read the same source as the header');
    assert.match(html, /Existencia actual: 7\.500,00/);
  });

  it('uses legacy balance fields before showing 0,00 for a funded method', () => {
    const html = render([
      {
        paymentMethodId: 13,
        name: 'Efectivo USD',
        currency: 'USD',
        amountUsd: 100,
      },
    ]);

    assert.doesNotMatch(html, /\(\s*\)/);
    const headerValue = html.match(
      /Disponible en método físico<\/span><span class="regmod-availability-value">([^<]+)<\/span>/
    )?.[1];
    const optionValue = html.match(/<option[^>]*>Efectivo USD — Disponible: ([^<]+)<\/option>/)?.[1];
    assert.strictEqual(headerValue, 'USD 100,00', 'legacy funded balance must not render 0,00');
    assert.strictEqual(optionValue, headerValue, 'the option must read the same source as the header');
  });

  it('Model A S1: non-Admin never sees availability, per-method balances or projection', () => {
    for (const role of ['Cashier', 'Manager']) {
      const html = render([
        {
          paymentMethodId: 10,
          name: 'Caja Bs.S',
          currencyCode: 'VES',
          currencySymbol: 'Bs.S',
          currentBalance: 500,
          isActive: true,
          canDispense: true,
        },
      ], role);

      // The dispenser select keeps working for authorized Manager/Cashier advances...
      assert.match(html, /Método físico que entrega el efectivo/);
      assert.match(html, /Caja Bs\.S/);
      // ...but no balance figure is displayed anywhere.
      assert.doesNotMatch(html, /Disponible en método físico/);
      assert.doesNotMatch(html, /Disponible:/);
      assert.doesNotMatch(html, /Existencia actual/);
      assert.doesNotMatch(html, /Existencia tras el avance/);
      assert.doesNotMatch(html, /500,00/);
    }
  });

  it('Model A S1: non-Admin without physical methods sees no availability strip', () => {
    const html = render([], 'Cashier');

    assert.doesNotMatch(html, /Disponible en método físico/);
    assert.doesNotMatch(html, /2\.000,00/);
  });
});
