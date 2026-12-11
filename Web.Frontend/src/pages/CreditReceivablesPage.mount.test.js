// 8.187-T5 (Paso 11/12, F4): montaje real de la página CxC (molde PendingOrders) y su guarda
// de rol. Cashier cobra (acceso permitido); Driver queda fuera.
import { describe, it, before } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CreditReceivablesPage from './CreditReceivablesPage.jsx';
import {
  formatActiveLotCount,
  resolveActiveLotCount,
  resolveAdvanceCurrencyView,
  resolveAdvanceStatus,
} from '../components/credit/CreditReceivablesAdvancesSection';
import { AuthProvider } from '../context/AuthContext';

let currentRole = 'Cashier';

globalThis.sessionStorage = {
  getItem: () => JSON.stringify({ id: 1, name: 'Usuario Test', cedula: 'V-1', role: currentRole }),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

globalThis.localStorage = {
  getItem: () => null,
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

const renderPage = () => renderToString(
  <AuthProvider>
    <CreditReceivablesPage />
  </AuthProvider>
);

describe('CreditReceivablesPage real mount [T5]', () => {
  before(() => {
    currentRole = 'Cashier';
  });

  it('1. renders for a Cashier with metrics and server-side filters (title/rate live in TopBar)', () => {
    const html = renderPage();

    assert.match(html, /Cartera abierta/);
    assert.match(html, /En mora \(fuera de gracia\)/);
    assert.match(html, /Solo en mora/);
    assert.match(html, /Buscar por cliente, cédula\/RIF o factura/);
    assert.doesNotMatch(html, /Tasa del día/);
  });

  it('2. renders for an Admin with the metrics and filters intact', () => {
    currentRole = 'Admin';
    const html = renderPage();

    assert.match(html, /Cartera abierta/);
    assert.match(html, /Obligaciones/);
  });

  it('3. denies the view for a Driver (AccessDenied instead of the carte)', () => {
    currentRole = 'Driver';
    const html = renderPage();

    assert.doesNotMatch(html, /Cartera abierta/);
    currentRole = 'Cashier';
  });
});

// S1/S3 (T1): contrato puro de las celdas de anticipos y de la vista monetaria. Los helpers
// toleran los alias del DTO real y los fixtures dev para que Lotes/Estado nunca queden vacíos.
describe('CreditReceivablesAdvancesSection helpers [T1]', () => {
  it('counts active lots with the tolerant DTO priority', () => {
    assert.equal(resolveActiveLotCount({ activeLotsCount: 2, activeLotCount: 1 }), 2);
    assert.equal(resolveActiveLotCount({ activeLots: [{}, {}, {}], lotCount: 1 }), 3);
    assert.equal(resolveActiveLotCount({ lotCount: 4 }), 4);
    assert.equal(resolveActiveLotCount({ activeLotCount: 1 }), 1);
    assert.equal(resolveActiveLotCount({}), 0);
    assert.equal(resolveActiveLotCount(null), 0);
  });

  it('formats lot counts and falls back to an em dash only for empty counts', () => {
    assert.equal(formatActiveLotCount(1), '1 lote');
    assert.equal(formatActiveLotCount(2), '2 lotes');
    assert.equal(formatActiveLotCount(0), '—');
    assert.equal(formatActiveLotCount(null), '—');
  });

  it('resolves the status pill { label, tone } from tolerant signals', () => {
    assert.deepEqual(
      resolveAdvanceStatus({ hasActiveBalance: true, hasExpiringSoon: false }),
      { label: 'Activo', tone: 'emerald' }
    );
    assert.deepEqual(
      resolveAdvanceStatus({ hasExpiringSoon: true }),
      { label: 'Por vencer', tone: 'amber' }
    );
    assert.deepEqual(
      resolveAdvanceStatus({ hasActiveBalance: false, balanceLocal: 0, balanceUsd: 0 }),
      { label: 'Sin saldo', tone: 'slate' }
    );
    assert.deepEqual(
      resolveAdvanceStatus({ statusLabel: 'Con saldo' }),
      { label: 'Activo', tone: 'emerald' }
    );
  });

  it('hides the USD column and the currency filter in Single with a non-USD currency', () => {
    const localView = resolveAdvanceCurrencyView({ mode: 'Single', primaryCurrencyCode: 'VES' });
    assert.equal(localView.showLocalColumn, true);
    assert.equal(localView.showUsdColumn, false);
    assert.equal(localView.showCurrencyFilter, false);

    const usdView = resolveAdvanceCurrencyView({ mode: 'Single', primaryCurrencyCode: 'USD' });
    assert.equal(usdView.showLocalColumn, false);
    assert.equal(usdView.showUsdColumn, true);

    const dualView = resolveAdvanceCurrencyView({
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      secondaryCurrencyCode: 'VES',
    });
    assert.equal(dualView.showLocalColumn, true);
    assert.equal(dualView.showUsdColumn, true);
    assert.equal(dualView.showCurrencyFilter, true);
  });
});
