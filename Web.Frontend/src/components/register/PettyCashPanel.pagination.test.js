// Caja chica del turno: paginación estándar del sistema (25 por página) sobre el listado filtrado.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import PettyCashPanel from './PettyCashPanel.jsx';

function buildExpenses(count) {
  return Array.from({ length: count }, (_, index) => ({
    id: index + 1,
    voucherNumber: index + 1,
    voucherCode: `VCC-${String(index + 1).padStart(6, '0')}`,
    sessionId: 42,
    category: 0,
    currency: 0,
    amountBsS: 100,
    amountUsd: 2.5,
    historicalRate: 40,
    concept: `Gasto ${index + 1}`,
    beneficiary: 'Proveedor',
    referenceNumber: `REF-${index + 1}`,
    createdByUserId: 7,
    createdAtUtc: '2026-10-18T14:30:00Z',
    authorizedByUserId: 7,
    status: 0,
  }));
}

function render(expenses) {
  return renderToString(
    React.createElement(PettyCashPanel, {
      expenses,
      balances: null,
      canViewBalances: false,
      loading: false,
      onRegister: () => {},
      onCancelExpense: () => {},
      onDownloadVoucher: () => {},
    })
  ).replace(/<!--[\s\S]*?-->/g, '');
}

describe('PettyCashPanel — paginación estándar', () => {
  it('1. renderiza solo la página visible (25 de 30) y su pie estándar', () => {
    const html = render(buildExpenses(30));

    assert.strictEqual((html.match(/Descargar vale/g) || []).length, 25);
    assert.match(html, /Mostrando 1-25 de 30 gastos/);
    assert.match(html, /Página 1 de 2/);
  });

  it('2. mantiene el pie visible sin gastos (0 gastos, página 1 de 1)', () => {
    const html = render([]);

    assert.match(html, /No hay gastos de caja chica registrados en este turno\./);
    assert.match(html, /0 gastos/);
    assert.match(html, /Página 1 de 1/);
  });
});
