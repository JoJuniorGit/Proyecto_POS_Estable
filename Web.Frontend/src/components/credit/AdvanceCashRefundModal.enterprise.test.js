// Enterprise pass: la devolución en efectivo de anticipo muestra la proyección del bolsillo desde
// el primer render y no dispara el error de monto antes de que el operador escriba.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import AdvanceCashRefundModal, {
  computeAdvanceRefundProjection,
  filterAdvanceRefundMethods,
  getAdvanceRefundReasonCounter,
} from './AdvanceCashRefundModal.jsx';

const detail = {
  customerId: 1,
  customerName: 'María Rodríguez',
  cedulaOrRif: 'V-12.345.678',
  isDual: true,
  balanceLocal: 1250,
  balanceUsd: 25,
  localCurrencySymbol: 'Bs.S',
  primaryCurrencySymbol: '$',
  primaryCurrencyCode: 'USD',
};

function render(props = {}) {
  return renderToString(
    React.createElement(AdvanceCashRefundModal, {
      isOpen: true,
      onClose: () => {},
      detail,
      isAdmin: true,
      onSuccess: () => {},
      ...props,
    })
  );
}

describe('AdvanceCashRefundModal enterprise layout', () => {
  it('1. renders the pocket projection without a premature validation error', () => {
    const html = render();

    assert.doesNotMatch(html, /regmod-alert--danger/);
    assert.doesNotMatch(html, /Ingrese el monto a devolver en efectivo\./);
    assert.match(html, /Devolución en efectivo de anticipo/);
    assert.match(html, /DISPONIBLE EN BOLSILLO/);
    assert.ok(html.includes('Bs.S 1.250,00'));
    assert.match(html, /SALDO RESTANTE/);
    assert.ok(html.includes('0 / 5 mín.'));
    assert.match(html, /Confirmar retiro/);
  });
});

describe('AdvanceCashRefundModal projection helpers', () => {
  it('2. computes the remaining pocket balance and flags overspending', () => {
    assert.deepStrictEqual(
      computeAdvanceRefundProjection(1250, 0),
      { remaining: 1250, exceeds: false }
    );
    assert.deepStrictEqual(
      computeAdvanceRefundProjection(1250, 500),
      { remaining: 750, exceeds: false }
    );
    assert.deepStrictEqual(
      computeAdvanceRefundProjection(1250, 1500),
      { remaining: -250, exceeds: true }
    );
  });

  it('3. keeps only active cash methods enabled for refunds (missing field = true)', () => {
    const methods = [
      { id: 1, name: 'Efectivo', isCash: true, isActive: true, allowForRefund: true },
      { id: 2, name: 'Efectivo bloqueado', isCash: true, isActive: true, allowForRefund: false },
      { id: 3, name: 'Legacy sin campo', isCash: true, isActive: true },
      { id: 4, name: 'Tarjeta', isCash: false, isActive: true },
      { id: 5, name: 'Inactivo', isCash: true, isActive: false },
    ];
    assert.deepStrictEqual(filterAdvanceRefundMethods(methods).map((m) => m.id), [1, 3]);
    assert.deepStrictEqual(filterAdvanceRefundMethods(null), []);
  });

  it('4. maps the trimmed reason length to counter text and tone', () => {
    assert.deepStrictEqual(
      getAdvanceRefundReasonCounter(''),
      { text: '0 / 5 mín.', tone: 'neutral' }
    );
    assert.deepStrictEqual(
      getAdvanceRefundReasonCounter('abc'),
      { text: '3 / 5 mín.', tone: 'amber' }
    );
    assert.deepStrictEqual(
      getAdvanceRefundReasonCounter('abcde'),
      { text: '✓ 5 caracteres', tone: 'emerald' }
    );
  });
});
