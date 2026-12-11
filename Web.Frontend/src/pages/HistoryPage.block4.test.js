// Bloque 4 / S1-S2 (09-historial-ventas): el vacío por período usa trato formal, las etiquetas
// de fecha van en sentence case y el pie de la tabla queda anclado incluso sin filas, con
// pluralización 1 venta / {n} ventas.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import HistoryPage from './HistoryPage.jsx';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import { AuthProvider } from '../context/AuthContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';

globalThis.sessionStorage = {
  getItem: () => JSON.stringify({ id: 1, name: 'Cajero Test', cedula: 'V-1', role: 'Cashier' }),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

const withProviders = (children) => (
  <AuthProvider>
    <ExchangeRateProvider>
      {children}
    </ExchangeRateProvider>
  </AuthProvider>
);

// React intercala marcadores de comentario entre nodos de texto en SSR.
function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

// Texto plano para comparar frases que cruzan nodos/etiquetas del footer.
function plainText(html) {
  return visibleText(html).replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ').trim();
}

describe('HistoryPage — Bloque 4 (09): copy formal y pie anclado [S1/S2]', () => {
  it('1. renders the formal empty-period copy and sentence-case date labels', () => {
    const html = visibleText(renderToString(withProviders(<HistoryPage />)));

    assert.match(html, /Pruebe con otro rango de fechas o limpie los filtros aplicados\./);
    assert.match(html, />Fecha inicio</);
    assert.match(html, />Fecha fin</);
  });

  it('2. keeps the pagination footer visible with zero results', () => {
    const html = visibleText(renderToString(withProviders(<HistoryPage />)));

    assert.match(html, /ent-pagination/);
    assert.match(html, /ent-pagination-sep/);
    assert.match(plainText(html), /0 ventas · Página 1 de 1/);
    // El total monetario del período solo aparece cuando hay filas.
    assert.doesNotMatch(html, /Total del período/);
  });

  it('3. pluralizes the footer count: 1 venta vs 3 ventas', () => {
    const single = plainText(renderToString(
      <EnterprisePagination
        currentPage={1}
        totalPages={1}
        totalCount={1}
        pageSize={25}
        itemLabel="ventas"
        itemLabelSingular="venta"
      />
    ));
    assert.match(single, /Mostrando 1-1 de 1 venta/);
    assert.doesNotMatch(single, /1 ventas/);

    const many = plainText(renderToString(
      <EnterprisePagination
        currentPage={1}
        totalPages={1}
        totalCount={3}
        pageSize={25}
        itemLabel="ventas"
        itemLabelSingular="venta"
      />
    ));
    assert.match(many, /Mostrando 1-3 de 3 ventas/);
  });

  it('4. renders the zero-count footer without data (not gated by totalCount > 0)', () => {
    const text = plainText(renderToString(
      <EnterprisePagination
        currentPage={1}
        totalPages={1}
        totalCount={0}
        pageSize={25}
        itemLabel="ventas"
        itemLabelSingular="venta"
      />
    ));

    assert.match(text, /0 ventas · Página 1 de 1/);
  });
});
