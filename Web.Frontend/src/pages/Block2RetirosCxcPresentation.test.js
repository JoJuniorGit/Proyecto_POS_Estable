// Bloque 2 — Frente 3 (S6): presentación de 03/04/05 sin cambiar contratos de backend.
// 03/04/05 se validan por fuente (copys y estructura); 05 además por SSR (chip activo,
// orden del switch y pie singular/plural) y el perfil Single (sin equivalentes ocultos).
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CreditReceivablesPaidSection from '../components/credit/CreditReceivablesPaidSection.jsx';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const read = (relativePath) => fs.readFileSync(path.resolve(__dirname, relativePath), 'utf-8');

const pickupsSource = read('./PendingPickupsPage.jsx');
const creditSource = read('./CreditReceivablesPage.jsx');
const paidSource = read('../components/credit/CreditReceivablesPaidSection.jsx');
const paidCss = read('../components/credit/credit-paid.css');

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

const SINGLE_COP = {
  mode: 'Single',
  primaryCurrencyCode: 'COP',
  primaryCurrencySymbol: 'COP',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

// React intercala marcadores de comentario entre nodos de texto adyacentes en SSR.
function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

const pendingKpiBlock = creditSource.slice(
  creditSource.indexOf("{activeSection === 'pending' && ("),
  creditSource.indexOf('{successMessage && (')
);

describe('S6 — 03 Retiros Pendientes (fuente)', () => {
  it('1. pluraliza pedidos/parciales/retiros y usa "Actualizar" en lugar de "Refrescar"', () => {
    assert.ok(pickupsSource.includes("Resultados: {totalCount} {totalCount === 1 ? 'pedido' : 'pedidos'}"));
    assert.ok(pickupsSource.includes("partialPickupsCount === 1 ? 'parcial' : 'parciales'"));
    assert.ok(pickupsSource.includes('itemLabelSingular="retiro"'));
    assert.ok(pickupsSource.includes('{formatQuantity(metrics.pending)} de {formatQuantity(metrics.total)} pend.'));
    assert.ok(pickupsSource.includes('Actualizar'));
    assert.ok(!pickupsSource.includes('Refrescar'));
  });
});

describe('S6 — 04 Cuentas por Cobrar pendientes (fuente)', () => {
  it('2. pie singular "deuda" y KPIs apilados con el equivalente local solo en Dual', () => {
    assert.ok(creditSource.includes('itemLabelSingular="deuda"'));
    assert.ok(pendingKpiBlock.length > 0);
    assert.ok(!pendingKpiBlock.includes('cxc-kpi-inline'));
    assert.ok(pendingKpiBlock.includes('<div className="ent-kpi-body">'));
    assert.ok(pendingKpiBlock.includes("{isDual ? `${formatSecondary(totalOpenLocal)} · ` : ''}"));
  });
});

describe('S6 — 05 Deudas Pagadas (fuente y CSS)', () => {
  it('3. chips de período con estado activo, Aplicar/Limpiar juntos y sin date picker externo', () => {
    assert.ok(paidSource.includes("{['Hoy', 'Esta semana', 'Mes actual', 'Todo'].map((option) => ("));
    assert.ok(paidSource.includes('aria-pressed={preset === option}'));
    assert.ok(paidSource.includes("cxc-paid-chip${preset === option ? ' is-active' : ''}"));
    assert.ok(paidSource.includes("background: '#7C3AED'"));
    assert.match(paidSource, />\s*Aplicar\s*<\/button>\s*<button[^>]*onClick=\{clearFilters\}>Limpiar<\/button>/);
    assert.ok(paidSource.includes("itemLabelSingular={mode === 'invoice' ? 'deuda' : 'abono'}"));
    assert.ok(!paidSource.includes('<Calendar'));
  });

  it('4. filtros sin wrap, fecha de 160px y color-scheme claro/oscuro', () => {
    assert.match(paidCss, /\.cxc-paid-filters\s*\{[^}]*flex-wrap:\s*nowrap/);
    assert.match(paidCss, /\.cxc-paid-date-input\s*\{[^}]*width:\s*160px/);
    assert.match(paidCss, /\.cxc-paid-date-input\s*\{[^}]*color-scheme:\s*light/);
    assert.match(paidCss, /:root\[data-theme="dark"\]\s*\.cxc-paid-date-input\s*\{[^}]*color-scheme:\s*dark/);
  });
});

describe('S6 — 05 Deudas Pagadas (SSR)', () => {
  beforeEach(() => storage.clear());

  it('5. el chip Todo inicia activo, el switch va antes del buscador y el pie pluraliza', () => {
    const html = visibleText(renderToString(<CreditReceivablesPaidSection />));

    const todoButton = html.match(/<button[^>]*>Todo<\/button>/);
    assert.ok(todoButton);
    assert.match(todoButton[0], /aria-pressed="true"/);
    assert.match(todoButton[0], /cxc-paid-chip is-active/);

    for (const chip of ['Hoy', 'Esta semana', 'Mes actual']) {
      const chipButton = html.match(new RegExp(`<button[^>]*>${chip}</button>`));
      assert.ok(chipButton, `${chip} chip rendered`);
      assert.match(chipButton[0], /aria-pressed="false"/);
    }

    const switchIndex = html.indexOf('Por factura');
    const searchIndex = html.indexOf('aria-label="Buscar en deudas pagadas"');
    assert.ok(switchIndex >= 0 && searchIndex >= 0 && switchIndex < searchIndex);

    const singular = visibleText(renderToString(
      <EnterprisePagination
        currentPage={1}
        totalPages={1}
        totalCount={1}
        pageSize={25}
        itemLabel="deudas"
        itemLabelSingular="deuda"
      />
    ));
    assert.match(singular, /Mostrando 1-1 de 1 deuda/);

    const plural = visibleText(renderToString(
      <EnterprisePagination
        currentPage={1}
        totalPages={1}
        totalCount={2}
        pageSize={25}
        itemLabel="deudas"
        itemLabelSingular="deuda"
      />
    ));
    assert.match(plural, /Mostrando 1-2 de 2 deudas/);
  });

  it('6. en Single COP los KPIs muestran COP y ningún equivalente Bs.S/USD/$', () => {
    storage.set('monetary_profile_client', JSON.stringify(SINGLE_COP));
    const html = visibleText(renderToString(<CreditReceivablesPaidSection />));
    const kpiBlock = html.slice(html.indexOf('cxc-paid-kpis'), html.indexOf('cxc-paid-card'));

    assert.ok(kpiBlock.length > 0);
    assert.match(kpiBlock, /COBRADO REAL \(COP\)/);
    assert.match(kpiBlock, /COP 0,00/);
    assert.doesNotMatch(kpiBlock, /Bs\.S/);
    assert.doesNotMatch(kpiBlock, /USD/);
    assert.doesNotMatch(kpiBlock, /\$/);
  });
});
