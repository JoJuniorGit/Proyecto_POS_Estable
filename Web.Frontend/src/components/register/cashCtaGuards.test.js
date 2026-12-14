// S9 (24/25/27): guardas compartidas del CTA. Prueban la lógica pura, el SSR del formulario
// vacío (botón `disabled`) y el wiring de fuente para que un refactor no rehabilite los CTAs.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CashInModal from './CashInModal.jsx';
import CashOutModal from './CashOutModal.jsx';
import PettyCashExpenseModal from './PettyCashExpenseModal.jsx';
import { AuthorizationProvider } from '../authorization/AuthorizationProvider.jsx';
import {
  isCashTransactionDraftValid,
  isPettyCashExpenseDraftComplete,
} from './registerFormLogic.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const cashInSource = fs.readFileSync(path.resolve(__dirname, 'CashInModal.jsx'), 'utf-8');
const cashOutSource = fs.readFileSync(path.resolve(__dirname, 'CashOutModal.jsx'), 'utf-8');
const pettyCashSource = fs.readFileSync(path.resolve(__dirname, 'PettyCashExpenseModal.jsx'), 'utf-8');

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

const DUAL_PROFILE = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

function useProfile(profile = DUAL_PROFILE) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function buttonTag(html, testId) {
  const tag = html.match(new RegExp(`<button[^>]*data-testid="${testId}"[^>]*>`));
  assert.ok(tag, `el botón ${testId} debe renderizarse`);
  return tag[0];
}

function assertDisabled(html, testId) {
  const tag = buttonTag(html, testId);
  assert.match(
    tag,
    /\sdisabled(?:=""|\s|>)/,
    `${testId} debe iniciar deshabilitado con el formulario vacío`
  );
}

function renderCashIn() {
  return visibleText(renderToString(
    React.createElement(CashInModal, {
      isOpen: true,
      onClose: () => {},
      sessionId: 1,
      exchangeRate: 50,
      user: { id: 1, name: 'Admin' },
      onSuccess: () => {},
    })
  ));
}

function renderCashOut() {
  return visibleText(renderToString(
    React.createElement(CashOutModal, {
      isOpen: true,
      onClose: () => {},
      sessionId: 1,
      availableCashBsS: 2000,
      exchangeRate: 50,
      user: { id: 1, name: 'Admin' },
      onSuccess: () => {},
    })
  ));
}

function renderPettyCashExpense() {
  return visibleText(renderToString(
    React.createElement(
      AuthorizationProvider,
      null,
      React.createElement(PettyCashExpenseModal, {
        isOpen: true,
        onClose: () => {},
        sessionId: 42,
        exchangeRate: 36.5,
        role: 'Admin',
        onSuccess: () => {},
      })
    )
  ));
}

describe('isCashTransactionDraftValid — guard de 24/25 [S1/S2]', () => {
  it('1. rechaza monto vacío, cero o negativo', () => {
    assert.strictEqual(isCashTransactionDraftValid({ amountText: '', reason: 'Reposición' }), false);
    assert.strictEqual(isCashTransactionDraftValid({ amountText: '   ', reason: 'Reposición' }), false);
    assert.strictEqual(isCashTransactionDraftValid({ amountText: '0', reason: 'Reposición' }), false);
    assert.strictEqual(isCashTransactionDraftValid({ amountText: '-10', reason: 'Reposición' }), false);
  });

  it('2. rechaza concepto vacío, solo espacios o ausente', () => {
    assert.strictEqual(isCashTransactionDraftValid({ amountText: '10', reason: '' }), false);
    assert.strictEqual(isCashTransactionDraftValid({ amountText: '10', reason: '   ' }), false);
    assert.strictEqual(isCashTransactionDraftValid({ amountText: '10' }), false);
  });

  it('3. exige entero cuando requiresIntegerCash está activo', () => {
    assert.strictEqual(
      isCashTransactionDraftValid({ amountText: '10.5', reason: 'Reposición', requiresIntegerCash: true }),
      false
    );
    assert.strictEqual(
      isCashTransactionDraftValid({ amountText: '10', reason: 'Reposición', requiresIntegerCash: true }),
      true
    );
  });

  it('4. acepta un monto positivo con concepto no vacío (trim a la razón)', () => {
    assert.strictEqual(isCashTransactionDraftValid({ amountText: '10', reason: 'Reposición' }), true);
    assert.strictEqual(isCashTransactionDraftValid({ amountText: '10', reason: '  Reposición  ' }), true);
  });

  it('5. acepta decimales cuando la moneda local no exige enteros', () => {
    assert.strictEqual(
      isCashTransactionDraftValid({ amountText: '10.5', reason: 'Reposición', requiresIntegerCash: false }),
      true
    );
  });
});

describe('isPettyCashExpenseDraftComplete — guard de 27 [S3]', () => {
  const validDraft = {
    amount: 15.5,
    category: 2,
    concept: 'Compra de insumos',
    beneficiary: 'Proveedor C.A.',
    referenceNumber: 'FAC-001',
  };

  it('6. rechaza monto cero o negativo', () => {
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, amount: 0 }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, amount: -3 }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, amount: undefined }), false);
  });

  it('7. rechaza categoría ausente o inválida', () => {
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, category: '' }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, category: '   ' }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, category: undefined }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, category: 6 }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, category: 1.5 }), false);
  });

  it('8. rechaza concepto, beneficiario o referencia vacíos', () => {
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, concept: '   ' }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, beneficiary: '   ' }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, referenceNumber: '   ' }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, concept: undefined }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, beneficiary: undefined }), false);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, referenceNumber: undefined }), false);
  });

  it('9. acepta el borrador completo con categoría numérica o string', () => {
    assert.strictEqual(isPettyCashExpenseDraftComplete(validDraft), true);
    assert.strictEqual(isPettyCashExpenseDraftComplete({ ...validDraft, category: '3' }), true);
  });
});

describe('CTAs deshabilitados con formulario vacío [S1/S2/S3]', () => {
  beforeEach(() => storage.clear());

  it('10. CashInModal mantiene Confirmar ingreso deshabilitado', () => {
    useProfile();
    const html = renderCashIn();

    assert.match(html, /Confirmar ingreso/);
    assertDisabled(html, 'cash-in-submit');
  });

  it('11. CashOutModal mantiene Confirmar retiro deshabilitado', () => {
    useProfile();
    const html = renderCashOut();

    assert.match(html, /Confirmar retiro/);
    assertDisabled(html, 'cash-out-submit');
  });

  it('12. PettyCashExpenseModal mantiene Confirmar gasto deshabilitado', () => {
    useProfile();
    const html = renderPettyCashExpense();

    assert.match(html, /Confirmar gasto/);
    assertDisabled(html, 'petty-cash-expense-submit');
  });
});

describe('wiring de fuente de los CTAs [S1/S2/S3]', () => {
  it('13. CashInModal importa el guard y bloquea el submit con loading o borrador inválido', () => {
    assert.match(
      cashInSource,
      /import \{[\s\S]*?isCashTransactionDraftValid[\s\S]*?\} from '\.\/registerFormLogic'/
    );
    assert.match(cashInSource, /const canSubmit = isCashTransactionDraftValid\(/);
    assert.match(cashInSource, /disabled=\{loading \|\| !canSubmit\}/);
  });

  it('14. CashOutModal importa el guard y bloquea el submit con loading o borrador inválido', () => {
    assert.match(
      cashOutSource,
      /import \{[\s\S]*?isCashTransactionDraftValid[\s\S]*?\} from '\.\/registerFormLogic'/
    );
    assert.match(cashOutSource, /const canSubmit = isCashTransactionDraftValid\(/);
    assert.match(cashOutSource, /disabled=\{loading \|\| !canSubmit\}/);
  });

  it('15. PettyCashExpenseModal importa el guard y bloquea el submit con loading o borrador incompleto', () => {
    assert.match(
      pettyCashSource,
      /import \{[\s\S]*?isPettyCashExpenseDraftComplete[\s\S]*?\} from '\.\/registerFormLogic'/
    );
    assert.match(pettyCashSource, /const canSubmit = isPettyCashExpenseDraftComplete\(/);
    assert.match(pettyCashSource, /disabled=\{loading \|\| !canSubmit\}/);
  });
});
