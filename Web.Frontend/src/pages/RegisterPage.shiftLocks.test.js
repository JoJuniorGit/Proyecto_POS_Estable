// S11 Web parity: Caja retires every monetary drawer-close flow, routes to Cierre, shows live
// operational lock banners and disables every physical cash action while cash is locked.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import RegisterPage from './RegisterPage.jsx';
import PettyCashPanel from '../components/register/PettyCashPanel.jsx';
import { AuthProvider } from '../context/AuthContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';
import { AuthorizationProvider } from '../components/authorization/AuthorizationProvider.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'RegisterPage.jsx'), 'utf-8');

const CASH_LOCK_MESSAGE = 'Las operaciones en efectivo están bloqueadas en este turno desde la sección de Cierre.';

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
  getItem: () => JSON.stringify({
    id: 1,
    name: 'Admin Test',
    cedula: 'V-1',
    role: 'Admin',
    canCloseDailySales: true,
  }),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

function renderPage(initialOperationalLocks = null) {
  return renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <AuthorizationProvider>
          <RegisterPage initialOperationalLocks={initialOperationalLocks} />
        </AuthorizationProvider>
      </ExchangeRateProvider>
    </AuthProvider>
  ).replace(/<!--[\s\S]*?-->/g, '');
}

function extractButtons(html) {
  return [...html.matchAll(/<button\b[^>]*>[\s\S]*?<\/button>/g)].map((match) => match[0]);
}

function findButton(html, text) {
  return extractButtons(html).find((button) => button.includes(text));
}

describe('RegisterPage — unified closure + operational lock UI [S11]', () => {
  beforeEach(() => storage.clear());

  it('1. cash lock shows the live banner and disables every cash action with the backend reason', () => {
    const html = renderPage({
      sessionId: 42,
      isCashOperationsLocked: true,
      isSalesLocked: false,
    });

    assert.match(html, /data-testid="register-cash-lock-banner"/);
    assert.match(html, /Operaciones en efectivo bloqueadas desde Cierre/);
    assert.ok(html.includes(CASH_LOCK_MESSAGE));
    assert.doesNotMatch(html, /data-testid="register-sales-lock-banner"/);

    for (const label of ['Ingreso de caja', 'Retiro de caja', 'Adelanto de efectivo']) {
      const button = findButton(html, label);
      assert.ok(button, `${label} button must render`);
      assert.match(button, /disabled=""/, `${label} must be disabled under cash lock`);
      assert.ok(
        button.includes(`title="${CASH_LOCK_MESSAGE}"`),
        `${label} must explain the cash lock in its tooltip`
      );
    }

    const closingButton = findButton(html, 'Ir a Cierre');
    assert.ok(closingButton, 'Ir a Cierre shortcut must remain visible');
    assert.match(closingButton, /data-testid="register-close-shift-action"/);
    assert.ok(!closingButton.includes(CASH_LOCK_MESSAGE), 'Cierre route must stay independent of cash lock');
  });

  it('2. sales lock is independent from cash lock', () => {
    const html = renderPage({
      sessionId: 42,
      isCashOperationsLocked: false,
      isSalesLocked: true,
    });

    assert.match(html, /data-testid="register-sales-lock-banner"/);
    assert.match(html, /Ventas cerradas desde Cierre/);
    assert.doesNotMatch(html, /data-testid="register-cash-lock-banner"/);

    const cashInButton = findButton(html, 'Ingreso de caja');
    assert.ok(cashInButton);
    assert.ok(!cashInButton.includes(CASH_LOCK_MESSAGE), 'sales lock must not masquerade as a cash lock');
    assert.ok(findButton(html, 'Ir a Cierre'));
  });

  it('3. both locks render both statuses with sales first and keep Cierre reachable', () => {
    const html = renderPage({
      sessionId: 42,
      isCashOperationsLocked: true,
      isSalesLocked: true,
    });

    const salesIndex = html.indexOf('data-testid="register-sales-lock-banner"');
    const cashIndex = html.indexOf('data-testid="register-cash-lock-banner"');
    assert.ok(salesIndex >= 0 && cashIndex >= 0);
    assert.ok(salesIndex < cashIndex, 'sales closed status takes precedence visually');
    assert.ok(findButton(html, 'Ir a Cierre'));
  });

  it('4. monetary drawer close modal is retired from RegisterPage for every role', () => {
    const html = renderPage({ sessionId: 42, isCashOperationsLocked: false, isSalesLocked: false });

    assert.match(html, /Ingreso de caja/);
    assert.match(html, /Ir a Cierre/);
    assert.doesNotMatch(html, /Cerrar caja/);
    assert.doesNotMatch(source, /CashDrawerCloseModal/);
    assert.doesNotMatch(source, /showCloseCashDrawer/);
    assert.doesNotMatch(source, /canCloseCashDrawerSession/);
    assert.match(source, /onClick=\{navigateToDailyClosure\}/);
    assert.match(source, /useShiftOperationalLocks\(\{ initialLocks: initialOperationalLocks \}\)/);
    assert.match(source, /disabled=\{!session \|\| !isAdmin \|\| isCashOperationsLocked\}/);
    assert.match(source, /disabled=\{!session \|\| isCashOperationsLocked\}/);
  });

  it('5. PettyCashPanel register and cancel actions are disabled under cash lock', () => {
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

    const html = renderToString(
      React.createElement(PettyCashPanel, {
        expenses: [activeExpense],
        balances: { bsS: 100, usd: 2 },
        canViewBalances: true,
        loading: false,
        onRegister: () => {},
        onCancelExpense: () => {},
        onDownloadVoucher: () => {},
        dedicated: true,
        actionsDisabled: true,
        disabledReason: CASH_LOCK_MESSAGE,
      })
    );

    const registerButton = findButton(html, 'Registrar gasto');
    assert.ok(registerButton);
    assert.match(registerButton, /disabled=""/);
    assert.ok(registerButton.includes(`title="${CASH_LOCK_MESSAGE}"`));

    const cancelButton = findButton(html, 'Anular gasto');
    assert.ok(cancelButton);
    assert.match(cancelButton, /disabled=""/);
    assert.ok(cancelButton.includes(`title="${CASH_LOCK_MESSAGE}"`));

    const downloadButton = findButton(html, 'Descargar vale');
    assert.ok(downloadButton, 'read-only voucher download stays available');
    assert.doesNotMatch(downloadButton, /disabled=""/);
  });
});
