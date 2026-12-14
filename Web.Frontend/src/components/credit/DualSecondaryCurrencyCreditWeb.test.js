// 8.211-T4b2b2b (S9): crédito/CxC Web consume el perfil monetario activo. La deuda está
// denominada en la primaria (USD en Dual, primaria en Single) y la proyección local sólo se
// muestra en Dual. El perfil se inyecta por el cache local que usa el fallback del hook.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CreditPaymentModal from './CreditPaymentModal.jsx';
import RegisterAdvanceModal, {
  filterRegisterAdvanceMethods,
  resolveRegisterAdvanceMethodCurrency,
} from './RegisterAdvanceModal.jsx';
import AdvanceCashRefundModal, {
  matchesRefundCashMethod,
  resolveRefundDefaultCurrency,
} from './AdvanceCashRefundModal.jsx';
import { resolveAdvanceCurrencyFilterOptions } from './CreditReceivablesAdvancesSection.jsx';
import { parseCreditAmount, resolveCreditPocketProfile } from './creditLogic.js';
import { resolveCreditCurrencyLabels } from './CreditProfilePanel.jsx';
import { resolveCreditStatementCurrencyLabels } from './CreditStatementModal.jsx';
import CreditReceivablesPage from '../../pages/CreditReceivablesPage.jsx';
import { AuthProvider } from '../../context/AuthContext';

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

// React intercala marcadores de comentario entre nodos de texto en SSR; las aserciones de
// etiquetas deben evaluar el texto visible, no los separadores del renderer.
function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function renderPage() {
  return visibleText(renderToString(
    <AuthProvider>
      <CreditReceivablesPage />
    </AuthProvider>
  ));
}

function renderModal(Component, props) {
  return visibleText(renderToString(
    React.createElement(Component, { onClose: () => {}, ...props })
  ));
}

describe('8.211-T4b2b2b — credit currency labels', () => {
  beforeEach(() => storage.clear());

  it('1. resolves the local label as secondary in Dual and primary in Single', () => {
    assert.deepStrictEqual(resolveCreditCurrencyLabels(DUAL_USD_COP), {
      isDual: true,
      primaryLabel: 'USD',
      localLabel: 'COP',
    });
    assert.deepStrictEqual(resolveCreditCurrencyLabels(SINGLE_COP), {
      isDual: false,
      primaryLabel: 'COP',
      localLabel: 'COP',
    });
    assert.strictEqual(
      resolveCreditStatementCurrencyLabels(DUAL_USD_VES).localLabel,
      'Bs.S'
    );
  });

  it('2. CreditPaymentModal in Dual USD/COP captures in COP and shows the USD projection', () => {
    useProfile(DUAL_USD_COP);
    const html = renderModal(CreditPaymentModal, {
      isOpen: true,
      customerId: 7,
      customerName: 'Ana Pérez',
      todayRate: 4000,
    });

    assert.match(html, /Monto del abono \(COP\)/);
    assert.match(html, /Equivalente USD/);
    assert.match(html, /Tasa del día: 1 USD = 4\.000,00 COP/);
    assert.match(html, /Saldo resultante del cliente/);
  });

  it('3. CreditPaymentModal in Single COP hides the secondary projection and the rate', () => {
    useProfile(SINGLE_COP);
    const html = renderModal(CreditPaymentModal, {
      isOpen: true,
      customerId: 7,
      customerName: 'Ana Pérez',
      todayRate: 1,
    });

    assert.match(html, /Monto del abono \(COP\)/);
    assert.doesNotMatch(html, /Equivalente/);
    assert.doesNotMatch(html, /Tasa del día/);
    assert.doesNotMatch(html, /Bs\.S/);
    assert.doesNotMatch(html, /USD/);
    assert.doesNotMatch(html, /\$/);
  });

  it('4. CreditReceivablesPage in Dual USD/COP labels the primary debt and hides duplicate rate chip', () => {
    useProfile(DUAL_USD_COP);
    const html = renderPage();

    assert.match(html, /\$ 0,00/);
    assert.match(html, /COP 0,00/);
    assert.doesNotMatch(html, /Tasa del día/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('5. CreditReceivablesPage in Single COP shows only COP and hides USD/rate', () => {
    useProfile(SINGLE_COP);
    const html = renderPage();

    assert.match(html, /COP 0,00/);
    assert.doesNotMatch(html, /Tasa del día/);
    assert.doesNotMatch(html, /Bs\.S/);
    assert.doesNotMatch(html, /USD/);
    assert.doesNotMatch(html, /\$/);
  });

  it('6. CreditReceivablesPage in Dual USD/VES keeps the Bs.S and USD labels without duplicate rate chip', () => {
    useProfile(DUAL_USD_VES);
    const html = renderPage();

    assert.match(html, /\$ 0,00/);
    assert.match(html, /Bs\.S 0,00/);
    assert.doesNotMatch(html, /Tasa del día/);
  });

  it('7. resolveCreditPocketProfile resolves COP symbol/code under Dual USD/COP and modals avoid hardcoded Bs.S/VES', () => {
    const fromBackend = resolveCreditPocketProfile(
      {
        isDual: true,
        primaryCurrencyCode: 'USD',
        primaryCurrencySymbol: '$',
        localCurrencyCode: 'COP',
        localCurrencySymbol: 'COP',
      },
      DUAL_USD_COP
    );
    assert.deepStrictEqual(fromBackend, {
      isDual: true,
      primaryCurrencyCode: 'USD',
      primaryCurrencySymbol: '$',
      localCurrencyCode: 'COP',
      localCurrencySymbol: 'COP',
      localCurrencyLabel: 'COP',
      showsUsdPocket: true,
      showsLocalPocket: true,
    });

    const fallbackFromProfile = resolveCreditPocketProfile(null, DUAL_USD_COP);
    assert.strictEqual(fallbackFromProfile.localCurrencyCode, 'COP');
    assert.strictEqual(fallbackFromProfile.localCurrencySymbol, 'COP');
    assert.strictEqual(fallbackFromProfile.localCurrencyLabel, 'COP');

    const __dirname = path.dirname(fileURLToPath(import.meta.url));
    const creditPaymentSource = fs.readFileSync(path.resolve(__dirname, 'CreditPaymentModal.jsx'), 'utf-8');
    const checkoutSource = fs.readFileSync(path.resolve(__dirname, '../checkout/CheckoutModal.jsx'), 'utf-8');

    assert.match(creditPaymentSource, /resolveCreditPocketProfile\(customerBalances, monetaryProfile\)/);
    assert.match(creditPaymentSource, /customerCreditCurrency:\s*localPocketCode/);
    assert.match(creditPaymentSource, /Saldo a Favor \(\$\{localPocketSymbol\}\)/);
    assert.doesNotMatch(creditPaymentSource, /handleAddCreditMixLine\('VES'\)/);

    assert.match(checkoutSource, /resolveCreditPocketProfile\(customerBalances, monetaryProfile\)/);
    assert.match(checkoutSource, /customerCreditCurrency:\s*localCreditCode/);
    assert.match(checkoutSource, /Saldo a Favor \(\$\{localCreditSymbol\}\)/);
    assert.doesNotMatch(checkoutSource, /handleApplyCreditPocket\('VES'\)/);
  });

  it('8. advance modals parse "1.500" as 1500 in local currency and 1.5 in USD (#3)', () => {
    assert.strictEqual(parseCreditAmount('1.500', 'COP'), 1500);
    assert.strictEqual(parseCreditAmount('1.500', 'VES'), 1500);
    assert.strictEqual(parseCreditAmount('1.500', 'USD'), 1.5);

    const registerSource = fs.readFileSync(
      path.resolve(path.dirname(fileURLToPath(import.meta.url)), 'RegisterAdvanceModal.jsx'),
      'utf-8'
    );
    const refundSource = fs.readFileSync(
      path.resolve(path.dirname(fileURLToPath(import.meta.url)), 'AdvanceCashRefundModal.jsx'),
      'utf-8'
    );
    assert.match(registerSource, /parseCreditAmount\(amountText,\s*methodIso\)/);
    assert.match(refundSource, /parseCreditAmount\(amountText,\s*currency\)/);
  });

  it('9. Dual USD/COP and Single COP match local cash methods and filter COP (never VES/Bs.S) (#4, #11)', () => {
    const dualPocket = resolveCreditPocketProfile(null, DUAL_USD_COP);
    const singlePocket = resolveCreditPocketProfile(null, SINGLE_COP);

    assert.strictEqual(resolveRefundDefaultCurrency(dualPocket, null), 'COP');
    assert.strictEqual(resolveRefundDefaultCurrency(dualPocket, 'USD'), 'USD');
    assert.strictEqual(resolveRefundDefaultCurrency(singlePocket, 'VES'), 'COP');

    const cashCop = { id: 1, name: 'Efectivo COP', isCash: true, isActive: true, currency: 'COP' };
    const cashUsd = { id: 2, name: 'Efectivo USD', isCash: true, isActive: true, currency: 'USD' };
    const cashVes = { id: 3, name: 'Efectivo Bs.S', isCash: true, isActive: true, currency: 'Bs.S' };
    const cashLegacy = { id: 4, name: 'Efectivo', isCash: true, isActive: true, currency: null };

    assert.strictEqual(matchesRefundCashMethod(cashCop, 'COP', singlePocket.localCurrencyCode), true);
    assert.strictEqual(matchesRefundCashMethod(cashLegacy, 'COP', singlePocket.localCurrencyCode), true);
    assert.strictEqual(matchesRefundCashMethod(cashUsd, 'COP', singlePocket.localCurrencyCode), false);
    assert.strictEqual(matchesRefundCashMethod(cashVes, 'COP', dualPocket.localCurrencyCode), false);
    assert.strictEqual(matchesRefundCashMethod(cashUsd, 'USD', dualPocket.localCurrencyCode), true);

    assert.deepStrictEqual(
      filterRegisterAdvanceMethods([cashCop, cashUsd, cashVes], dualPocket).map((m) => m.id),
      [1, 2]
    );
    assert.deepStrictEqual(
      filterRegisterAdvanceMethods([cashCop, cashUsd, cashVes], singlePocket).map((m) => m.id),
      [1]
    );
    assert.strictEqual(resolveRegisterAdvanceMethodCurrency(cashLegacy, singlePocket.localCurrencyCode), 'COP');

    const filterOptions = resolveAdvanceCurrencyFilterOptions(DUAL_USD_COP);
    assert.deepStrictEqual(filterOptions, [
      { value: 'ALL', label: 'Todas las monedas' },
      { value: 'COP', label: 'COP (Local)' },
      { value: 'USD', label: 'USD ($)' },
    ]);
  });

  it('10. RegisterAdvanceModal and AdvanceCashRefundModal render COP labels cleanly without Bs.S/VES', () => {
    useProfile(SINGLE_COP);
    const singleRegisterHtml = renderModal(RegisterAdvanceModal, {
      isOpen: true,
      preselectedCustomer: { id: 7, name: 'Ana Pérez', cedulaOrRif: 'CC-1', isActive: true },
    });
    assert.match(singleRegisterHtml, /Bolsillo COP:/);
    assert.doesNotMatch(singleRegisterHtml, /Bs\.S/);

    const singleRefundHtml = renderModal(AdvanceCashRefundModal, {
      isOpen: true,
      detail: {
        customerId: 7,
        customerName: 'Ana Pérez',
        isDual: false,
        primaryCurrencyCode: 'COP',
        primaryCurrencySymbol: 'COP',
        localCurrencyCode: 'COP',
        localCurrencySymbol: 'COP',
        balanceLocal: 2500,
        balanceUsd: 0,
      },
      isAdmin: true,
    });
    assert.match(singleRefundHtml, /value="COP"/);
    assert.match(singleRefundHtml, /COP 2\.500,00/);
    assert.doesNotMatch(singleRefundHtml, /value="USD"/);
    assert.doesNotMatch(singleRefundHtml, /value="VES"/);
    assert.doesNotMatch(singleRefundHtml, /Bs\.S/);

    useProfile(DUAL_USD_COP);
    const dualRefundHtml = renderModal(AdvanceCashRefundModal, {
      isOpen: true,
      detail: {
        customerId: 7,
        customerName: 'Ana Pérez',
        isDual: true,
        primaryCurrencyCode: 'USD',
        primaryCurrencySymbol: '$',
        localCurrencyCode: 'COP',
        localCurrencySymbol: 'COP',
        balanceLocal: 2500,
        balanceUsd: 10,
      },
      initialCurrency: 'COP',
      isAdmin: true,
    });
    assert.match(dualRefundHtml, /value="COP"/);
    assert.match(dualRefundHtml, /value="USD"/);
    assert.doesNotMatch(dualRefundHtml, /value="VES"/);
    assert.doesNotMatch(dualRefundHtml, /Bs\.S/);
  });
});
