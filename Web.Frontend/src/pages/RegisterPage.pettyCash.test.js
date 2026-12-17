// T5 (Paso 13 / 8.188, F5): paridad web de caja chica en el registro de caja.
// Model A (S1/S3): saldos, tarjetas, movimientos y el listado de caja chica son solo Admin;
// el cierre de la sesión (con conteo USD opcional) sigue el flag canCloseCashDrawer del
// usuario (Admin siempre); Driver sigue bloqueado.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import RegisterPage, { navigateToDailyClosure } from './RegisterPage.jsx';
import { AuthProvider } from '../context/AuthContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';
import { AuthorizationProvider } from '../components/authorization/AuthorizationProvider.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'RegisterPage.jsx'), 'utf-8');

let currentRole = 'Admin';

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

function renderPage() {
  // La pagina real vive dentro del AuthorizationProvider (App.jsx): los modales de caja chica
  // consumen el flujo de espera (residual 3).
  return renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <AuthorizationProvider>
          <RegisterPage />
        </AuthorizationProvider>
      </ExchangeRateProvider>
    </AuthProvider>
  );
}

describe('RegisterPage — caja chica y cierre de sesión [T5]', () => {
  beforeEach(() => {
    currentRole = 'Admin';
  });

  it('1. renders the Cerrar caja action and wires the Caja chica tab for an Admin', () => {
    const html = renderPage();

    assert.match(html, /Cerrar caja/);
    assert.match(html, /Ingreso de caja/);
    assert.match(source, /ent-tabs/);
    assert.match(source, /Caja chica <span className="ent-tab-count">/);
  });

  it('2. renders the register for a Cashier with Cerrar turno instead of manual drawer close', () => {
    currentRole = 'Cashier';
    const html = renderPage();

    assert.match(html, /Ingreso de caja/);
    assert.match(html, /Acceso limitado/);
    assert.match(html, /Cerrar turno/);
    assert.doesNotMatch(html, /Cerrar caja/);
    assert.match(html, /data-testid="register-close-shift-action"/);
    // Model A correction: Manager/Cashier keep a direct path to register petty cash
    // without fetching the Admin-only list/balances.
    assert.match(html, /data-testid="register-petty-cash-action"/);
    assert.match(html, /Caja chica/);
    assert.match(source, /showPettyCash && !isAdmin/);
    assert.match(source, /setIsPettyCashExpenseOpen\(true\)/);
    assert.match(source, /navigateToDailyClosure/);
  });

  it('2b. S1: Cashier Cerrar turno navigates directly to the unified closing view', () => {
    const previousWindow = globalThis.window;
    globalThis.window = { ...previousWindow, location: { hash: '' } };
    try {
      navigateToDailyClosure();
      assert.strictEqual(globalThis.window.location.hash, 'closing');
    } finally {
      globalThis.window = previousWindow;
    }
    assert.match(source, /window\.location\.hash = 'closing'/);
    assert.match(source, /navigateToDailyClosure/);
  });

  it('3. keeps the Driver out of the register view entirely', () => {
    currentRole = 'Driver';
    const html = renderPage();

    assert.match(html, /Acceso Denegado/);
    assert.doesNotMatch(html, /Cerrar caja/);
    assert.doesNotMatch(html, /Cerrar turno/);
    assert.doesNotMatch(html, /Ingreso de caja/);
  });

  it('4. wires the panel, both petty cash modals and the close modal through the service', () => {
    assert.match(source, /getPettyCashExpenses/);
    assert.match(source, /getPettyCashPhysicalBalances/);
    assert.match(source, /PettyCashPanel/);
    assert.match(source, /PettyCashExpenseModal/);
    assert.match(source, /PettyCashCancelModal/);
    assert.match(source, /CashDrawerCloseModal/);
    assert.match(source, /<CashDrawerCloseModal[\s\S]{0,200}sessionId=\{session\?\.id\}/);
    assert.match(source, /canUsePettyCash/);
    assert.match(source, /canCloseCashDrawerSession/);
    assert.match(source, /canViewTheoreticalBalance\s*=\s*role === 'Admin'/);
    assert.doesNotMatch(source, /canViewTheoreticalBalance\s*=\s*role === 'Admin' \|\| role === 'Manager'/);
    assert.match(source, /if\s*\(!balances && sessionData\?\.id && canViewTheoreticalBalance\)/);
    assert.doesNotMatch(source, /register-subnav/);
    assert.match(source, /dedicated/);
  });
});
