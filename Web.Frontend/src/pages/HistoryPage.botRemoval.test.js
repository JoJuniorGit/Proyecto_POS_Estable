import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import HistoryPage from './HistoryPage.jsx';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';
import { AuthProvider } from '../context/AuthContext';
import { filterHistorySales, areSecondaryFiltersActive, applySecondaryFilterDrafts } from '../utils/historyFilters.js';

globalThis.sessionStorage = {
  getItem: () => JSON.stringify({ id: 1, name: 'Cajero Test', cedula: 'V-1', role: 'Cashier' }),
  setItem: () => {}, removeItem: () => {}, clear: () => {},
};
const here = path.dirname(fileURLToPath(import.meta.url));

describe('regression: bot filter removed [8.108]', () => {
  it('filter util is cashier-only and ignores the removed hideTestSales key', () => {
    const rows = [{ id: 1, cashierName: 'BOT_STRESS_TEST' }, { id: 2, cashierName: 'Ana' }];
    const { visibleSales, hiddenCount } = filterHistorySales(rows, { hideTestSales: true });
    assert.deepStrictEqual(visibleSales.map((s) => s.id), [1, 2]);
    assert.strictEqual(hiddenCount, 0);
    assert.strictEqual(areSecondaryFiltersActive({ hideTestSales: true }), false);
    assert.deepStrictEqual(
      applySecondaryFilterDrafts({ cashierFilter: 'ana', hideTestSales: true }, { cashierFilter: '', hideTestSales: false }),
      { cashierFilter: '' },
    );
  });

  it('rendered page has no toggle, bot copy or removed identifiers', () => {
    const html = renderToString(<AuthProvider><ExchangeRateProvider><HistoryPage /></ExchangeRateProvider></AuthProvider>);
    assert.doesNotMatch(html, /hideTestSales|draftHideTestSales|TEST_CASHIER_NAME|BOT_STRESS_TEST|Ocultar transacciones|transacciones de prueba/i);
    assert.doesNotMatch(html, /type="checkbox"/);
    assert.match(html, /aria-label="Filtros secundarios: cajero"/);
  });

  it('flyout theme rules use ent tokens and keep structural rules', () => {
    const src = fs.readFileSync(path.join(here, 'HistoryPage.jsx'), 'utf8');
    const utils = fs.readFileSync(path.join(here, '../utils/historyFilters.js'), 'utf8');
    assert.doesNotMatch(src + utils, /hideTestSales|TEST_CASHIER_NAME|BOT_STRESS_TEST|transacciones de prueba/i);
    const css = fs.readFileSync(path.join(here, 'HistoryPage.css'), 'utf8');
    const flyout = css.slice(css.indexOf('.history-filter-row-secondary {'), css.indexOf('.hist-table-card'));
    assert.match(flyout, /background:\s*var\(--ent-surface-muted\)/);
    assert.match(flyout, /border:\s*1px solid var\(--ent-border\)/);
    assert.doesNotMatch(flyout, /#[0-9a-f]{3,8}\b/i);
    assert.match(css, /\.history-filter-row-secondary\s*\{[^}]*display:\s*none/);
    assert.match(css, /\.history-filter-row-secondary\.open\s*\{[^}]*display:\s*flex/);
  });
});
