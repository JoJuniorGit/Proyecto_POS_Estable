// S11 Web parity: CheckoutModal and tender components honor shift operational locks.
// Cash-only lock disables physical cash tenders/change while electronic methods stay usable;
// sales lock blocks finalizing the sale; 423/409 ProblemDetails messages surface verbatim.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CheckoutModal, {
  resolveCheckoutLockConstraints,
  resolveCheckoutServerError,
} from './CheckoutModal.jsx';
import PaymentForm, { filterSelectablePaymentMethods } from './PaymentForm.jsx';
import ChangeDistributionModal, { filterChangeMethods } from './ChangeDistributionModal.jsx';
import { CartProvider } from '../../context/CartContext';
import { ExchangeRateProvider } from '../../context/ExchangeRateContext';
import { AuthProvider } from '../../context/AuthContext';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'CheckoutModal.jsx'), 'utf-8');
const paymentFormSource = fs.readFileSync(path.resolve(__dirname, 'PaymentForm.jsx'), 'utf-8');

const SALES_LOCK_MESSAGE = 'Las ventas están cerradas temporalmente en este turno desde la sección de Cierre.';
const CASH_LOCK_MESSAGE = 'Las operaciones en efectivo están bloqueadas en este turno desde la sección de Cierre.';

const METHODS = [
  { id: 1, name: 'Efectivo Bs.S', isCash: true, currency: 'VES', isActive: true },
  { id: 2, name: 'Pago Móvil', isCash: false, currency: 'VES', requiresReference: true, isActive: true },
  { id: 3, name: 'Efectivo USD', isCash: true, currency: 'USD', isActive: true },
  { id: 4, name: 'Transferencia', isCash: false, currency: 'VES', isActive: true },
  { id: 5, name: 'Zelle', isCash: false, currency: 'USD', isActive: true },
];

function renderCheckout(initialOperationalLocks) {
  return renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <CartProvider>
          <CheckoutModal
            isOpen
            onClose={() => {}}
            onSuccess={() => {}}
            initialOperationalLocks={initialOperationalLocks}
          />
        </CartProvider>
      </ExchangeRateProvider>
    </AuthProvider>
  ).replace(/<!--[\s\S]*?-->/g, '');
}

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

describe('CheckoutModal operational lock matrix helpers [S11]', () => {
  it('1. derives checkout constraints for unlocked, cash-only, sales and both locks', () => {
    const unlocked = resolveCheckoutLockConstraints({});
    assert.deepStrictEqual(unlocked, {
      isSalesLocked: false,
      isCashOperationsLocked: false,
      blockSales: false,
      blockCashPayments: false,
      blockCashChange: false,
      allowElectronicPayments: true,
      allowCashPayments: true,
    });

    const cashOnly = resolveCheckoutLockConstraints({ isCashOperationsLocked: true });
    assert.strictEqual(cashOnly.blockSales, false);
    assert.strictEqual(cashOnly.allowElectronicPayments, true);
    assert.strictEqual(cashOnly.allowCashPayments, false);
    assert.strictEqual(cashOnly.blockCashPayments, true);
    assert.strictEqual(cashOnly.blockCashChange, true);

    const salesOnly = resolveCheckoutLockConstraints({ isSalesLocked: true });
    assert.strictEqual(salesOnly.blockSales, true);
    assert.strictEqual(salesOnly.allowElectronicPayments, false);
    assert.strictEqual(salesOnly.allowCashPayments, false);

    const both = resolveCheckoutLockConstraints({ isSalesLocked: true, isCashOperationsLocked: true });
    assert.strictEqual(both.blockSales, true);
    assert.strictEqual(both.allowElectronicPayments, false);
    assert.strictEqual(both.allowCashPayments, false);
  });

  it('2. surfaces exact 423/409 ProblemDetails detail/message and keeps other errors intact', () => {
    const lockedError = Object.assign(new Error('Error 423: Locked'), {
      status: 423,
      body: { code: 'SALES_OPERATIONS_LOCKED', detail: SALES_LOCK_MESSAGE },
    });
    assert.strictEqual(resolveCheckoutServerError(lockedError), SALES_LOCK_MESSAGE);

    const conflictError = Object.assign(new Error('Conflict'), {
      status: 409,
      body: { code: 'CASH_OPERATIONS_LOCKED', message: CASH_LOCK_MESSAGE },
    });
    assert.strictEqual(resolveCheckoutServerError(conflictError), CASH_LOCK_MESSAGE);

    const plainApiError = Object.assign(new Error(SALES_LOCK_MESSAGE), { status: 423, body: null });
    assert.strictEqual(resolveCheckoutServerError(plainApiError), SALES_LOCK_MESSAGE);

    const otherError = Object.assign(new Error('No hay tasa vigente'), { status: 400 });
    assert.strictEqual(resolveCheckoutServerError(otherError), 'No hay tasa vigente');
    assert.strictEqual(resolveCheckoutServerError(null, 'fallback'), 'fallback');
  });
});

describe('PaymentForm — cash tender disabled under cash lock [S11]', () => {
  it('1. filters physical cash methods out while keeping electronic methods selectable', () => {
    const all = filterSelectablePaymentMethods(METHODS, { cashDisabled: false });
    assert.deepStrictEqual(all.map((method) => method.id), [1, 2, 3, 4, 5]);

    const electronicOnly = filterSelectablePaymentMethods(METHODS, { cashDisabled: true });
    assert.deepStrictEqual(electronicOnly.map((method) => method.id), [2, 4, 5]);
    assert.ok(electronicOnly.every((method) => method.isCash !== true));
  });

  it('2. renders only electronic options and the Spanish lock explanation when cash is locked', () => {
    const lockedHtml = visibleText(renderToString(
      <PaymentForm
        methods={METHODS}
        remainingBsS={100}
        remainingUsd={2}
        exchangeRate={50}
        onAddPayment={() => {}}
        cashDisabled
      />
    ));

    assert.match(lockedHtml, /Pago Móvil/);
    assert.match(lockedHtml, /Transferencia/);
    assert.match(lockedHtml, /Zelle/);
    assert.doesNotMatch(lockedHtml, /Efectivo Bs\.S/);
    assert.doesNotMatch(lockedHtml, /Efectivo USD/);
    assert.match(lockedHtml, /data-testid="pf-cash-lock-hint"/);
    assert.ok(lockedHtml.includes(CASH_LOCK_MESSAGE));
    assert.match(lockedHtml, /Solo se aceptan pagos electrónicos/);

    const unlockedHtml = visibleText(renderToString(
      <PaymentForm
        methods={METHODS}
        remainingBsS={100}
        remainingUsd={2}
        exchangeRate={50}
        onAddPayment={() => {}}
      />
    ));
    assert.match(unlockedHtml, /Efectivo Bs\.S/);
    assert.doesNotMatch(unlockedHtml, /pf-cash-lock-hint/);
  });

  it('3. disables the form while a sales lock blocks the checkout', () => {
    const html = visibleText(renderToString(
      <PaymentForm
        methods={METHODS}
        remainingBsS={100}
        remainingUsd={2}
        exchangeRate={50}
        onAddPayment={() => {}}
        disabled
      />
    ));
    assert.match(html, /id="pf-method"[^>]*disabled=""/);
    assert.match(html, /id="pf-amount"[^>]*disabled=""/);
    assert.match(html, /class="pf-add-btn"[^>]*disabled=""/);
    assert.match(paymentFormSource, /if \(disabled\) return;/);
    assert.match(paymentFormSource, /if \(cashDisabled && selectedMethod\?\.isCash === true\) return;/);
  });
});

describe('ChangeDistributionModal — physical cash change disabled under cash lock [S11]', () => {
  const mixedPayments = [
    { methodId: 1, currency: 'VES', amountBsS: 500, amountUsd: 10 },
    { methodId: 3, currency: 'USD', amountUsd: 5, amountBsS: 0 },
  ];

  it('1. filters cash methods from change distribution when locked', () => {
    const unlocked = filterChangeMethods({
      methods: METHODS,
      payments: mixedPayments,
      localCurrencyCode: 'VES',
      cashOperationsLocked: false,
    });
    assert.deepStrictEqual(unlocked.map((method) => method.id), [1, 2, 3, 4, 5]);

    const locked = filterChangeMethods({
      methods: METHODS,
      payments: mixedPayments,
      localCurrencyCode: 'VES',
      cashOperationsLocked: true,
    });
    assert.deepStrictEqual(locked.map((method) => method.id), [2, 4, 5]);
    assert.ok(locked.every((method) => method.isCash !== true));
  });

  it('2. renders only electronic change methods and the lock note', () => {
    const html = visibleText(renderToString(
      <ChangeDistributionModal
        isOpen
        onClose={() => {}}
        onConfirm={() => {}}
        changeDueBsS={8460}
        changeDueUsd={1}
        exchangeRate={8460}
        methods={METHODS}
        payments={mixedPayments}
        localCurrencyCode="VES"
        cashDisabled
        cashDisabledReason={CASH_LOCK_MESSAGE}
      />
    ));

    assert.match(html, /Pago Móvil/);
    assert.match(html, /Transferencia/);
    assert.match(html, /Zelle/);
    assert.doesNotMatch(html, /Efectivo Bs\.S/);
    assert.doesNotMatch(html, /Efectivo USD/);
    assert.match(html, /data-testid="chm-cash-lock-note"/);
    assert.ok(html.includes(CASH_LOCK_MESSAGE));
    assert.match(html, /Solo se permite vuelto por métodos electrónicos/);
  });
});

describe('CheckoutModal SSR + wiring under operational locks [S11]', () => {
  it('1. sales lock shows the sales banner and disables finalizing the sale', () => {
    const html = renderCheckout({
      sessionId: 12,
      isSalesLocked: true,
      isCashOperationsLocked: false,
    });

    assert.match(html, /data-testid="checkout-sales-lock-banner"/);
    assert.match(html, /Ventas cerradas desde Cierre/);
    assert.ok(html.includes(SALES_LOCK_MESSAGE));
    assert.doesNotMatch(html, /data-testid="checkout-cash-lock-banner"/);

    const button = html.match(/<button[^>]*chk-cta[^>]*>[\s\S]*?<\/button>/)?.[0];
    assert.ok(button, 'finalize button must render');
    assert.match(button, /disabled=""/);
  });

  it('2. cash-only lock shows the cash banner while sales actions stay available', () => {
    const html = renderCheckout({
      sessionId: 12,
      isSalesLocked: false,
      isCashOperationsLocked: true,
    });

    assert.match(html, /data-testid="checkout-cash-lock-banner"/);
    assert.match(html, /Operaciones en efectivo bloqueadas desde Cierre — solo pagos electrónicos/);
    assert.ok(html.includes(CASH_LOCK_MESSAGE));
    assert.doesNotMatch(html, /data-testid="checkout-sales-lock-banner"/);
    assert.doesNotMatch(html, /Las ventas están cerradas temporalmente/);
  });

  it('3. wires lock flags into payment filtering, change distribution, handlers and error surfacing', () => {
    assert.match(source, /useShiftOperationalLocks\(\{ initialLocks: initialOperationalLocks \}\)/);
    assert.match(source, /<ShiftLockBanners\s+locks=\{operationalLocks\}/);
    assert.match(source, /cashDisabled=\{isCashOperationsLocked\}/);
    assert.match(source, /cashDisabledReason=\{SHIFT_LOCK_MESSAGES\.cashLocked\}/);
    assert.match(source, /disabled=\{isSalesLocked\}/);

    assert.match(source, /if \(isSalesLocked\) \{\s*\n\s*setError\(SHIFT_LOCK_MESSAGES\.salesLocked\);/);
    assert.match(source, /if \(isCashOperationsLocked && newPayment\?\.isCash === true\) \{/);
    assert.match(source, /if \(isCashOperationsLocked && payments\.some\(\(p\) => p\?\.isCash === true\)\) \{/);
    assert.match(source, /prev\.filter\(\(p\) => p\?\.isCash !== true\)/);
    assert.match(source, /legsUsePhysicalCash/);
    assert.match(source, /const finalizeDisabled = isProcessing\s*\n\s*\|\| isSalesLocked/);
    assert.match(source, /setError\(resolveCheckoutServerError\(err, 'Ocurrió un error al procesar la transacción\.'\)\)/);
  });
});
