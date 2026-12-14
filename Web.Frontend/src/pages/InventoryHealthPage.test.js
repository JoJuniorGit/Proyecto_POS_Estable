import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import {
  InventoryHealthDashboard,
  clampHealthPercent,
  formatCategoryCount,
  formatHealthMoney,
  formatHealthPercent,
  inventoryHealthEmpty,
  isPromotionAvailable,
} from './InventoryHealthPage.jsx';
import {
  buildDeadStockPromotionRequest,
  buildInventoryHealthQuery,
} from '../services/inventoryHealthApi.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'InventoryHealthPage.jsx'), 'utf-8');

const REPORT = {
  summary: {
    totalProducts: 4,
    highRotationCount: 1,
    mediumRotationCount: 1,
    lowRotationCount: 1,
    deadStockCount: 1,
    highRotationPercent: 25,
    mediumRotationPercent: 25,
    lowRotationPercent: 25,
    deadStockPercent: 25,
    totalInventoryValueUsd: 400,
    immobilizedCapitalUsd: 100,
    immobilizedCapitalPercent: 25,
  },
  products: [
    {
      productId: 7,
      name: 'Queso añejo',
      sku: 'QUESO-7',
      categoryName: 'Lacteos',
      stockQuantity: 10,
      inventoryValueUsd: 100,
      unitsSold: 0,
      salesVelocityPerDay: 0,
      averageInventoryDays: null,
      lastSaleDateUtc: null,
      daysSinceLastSale: 90,
      rotationClass: 'DeadStock',
      rotationClassLabel: 'Muerto',
    },
  ],
  categories: [
    {
      categoryId: 3,
      categoryName: 'Lacteos',
      productCount: 1,
      stockQuantity: 10,
      inventoryValueUsd: 100,
      unitsSold: 0,
      averageInventoryDays: null,
      deadStockCount: 1,
      immobilizedCapitalUsd: 100,
      rotationClass: 'Low',
      rotationClassLabel: 'Baja',
    },
  ],
  page: 1,
  totalPages: 1,
  totalCount: 1,
};

describe('InventoryHealthPage (Paso 15)', () => {
  it('builds a server-side query with the selected window and dead-stock threshold', () => {
    const query = buildInventoryHealthQuery({
      salesWindowDays: 60,
      deadStockDays: 45,
      categoryId: 9,
      searchText: 'queso añejo',
      rotationClass: 'DeadStock',
      page: 2,
      pageSize: 20,
    });

    assert.match(query, /salesWindowDays=60/);
    assert.match(query, /deadStockDays=45/);
    assert.match(query, /categoryId=9/);
    assert.match(query, /searchText=queso\+a%C3%B1ejo/);
    assert.match(query, /rotationClass=DeadStock/);
    assert.match(query, /page=2/);
  });

  it('maps a dead-stock selection to the Paso 9 bulk price contract', () => {
    const request = buildDeadStockPromotionRequest([3, 8], 15);

    assert.deepEqual(request.productIds, [3, 8]);
    assert.equal(request.selectAllFiltered, false);
    assert.deepEqual(request.operations, [
      { field: 0, mode: 2, value: 15 },
    ]);
    assert.throws(() => buildDeadStockPromotionRequest([], 10), /No hay productos/);
    assert.throws(() => buildDeadStockPromotionRequest([3], 0), /porcentaje/);
  });

  it('formats executive amounts and clamps chart bars', () => {
    assert.equal(formatHealthMoney(1234.5), '$ 1.234,50');
    assert.equal(formatHealthMoney(1234.5, 'Bs.S'), 'Bs.S 1.234,50');
    assert.equal(formatHealthPercent(25), '25,0 %');
    assert.equal(clampHealthPercent(-5), 0);
    assert.equal(clampHealthPercent(140), 100);
    assert.equal(inventoryHealthEmpty({ products: [] }), true);
  });

  it('renders KPIs, dead-stock badge and the category table with accented copy', () => {
    const html = renderToString(
      React.createElement(InventoryHealthDashboard, {
        report: REPORT,
        loading: false,
        error: '',
        filters: {
          salesWindowDays: 90,
          deadStockDays: 60,
          categoryId: '',
          searchText: '',
          rotationClass: '',
        },
        onFilterChange: () => {},
        categories: [],
        onPreviousPage: () => {},
        onNextPage: () => {},
      })
    );

    assert.match(html, /Rotación/);
    assert.match(html, /ALTA ROTACIÓN/);
    assert.match(html, /Distribución del inventario/);
    assert.match(html, /CAPITAL INMOVILIZADO/);
    assert.match(html, /Queso añejo/);
    assert.match(html, /ih-badge-dead/);
    assert.match(html, /Lacteos/);
    assert.match(html, /Categoría/);
  });
});

describe('Bloque 6 — 15 salud de inventario: categorías, pie y CTA (S9)', () => {
  function renderDashboard(report = REPORT) {
    return renderToString(
      React.createElement(InventoryHealthDashboard, {
        report,
        loading: false,
        error: '',
        filters: {
          salesWindowDays: 90,
          deadStockDays: 60,
          categoryId: '',
          searchText: '',
          rotationClass: '',
        },
        onFilterChange: () => {},
        categories: [],
        onPreviousPage: () => {},
        onNextPage: () => {},
      })
    );
  }

  it('pluraliza el conteo de categorías con las formas exactas', () => {
    assert.strictEqual(formatCategoryCount(0), '0 categorías');
    assert.strictEqual(formatCategoryCount(1), '1 categoría');
    assert.strictEqual(formatCategoryCount(2), '2 categorías');
    assert.strictEqual(formatCategoryCount(5), '5 categorías');
  });

  it('usa la tilde en Categorías y deja un único Agregado del universo filtrado', () => {
    assert.match(source, /Categorías/);
    assert.doesNotMatch(source, /Categorias/i);
    assert.strictEqual(
      (source.match(/Agregado del universo filtrado/g) || []).length,
      1
    );
  });

  it('renderiza en SSR el estado vacío de categorías aunque el panel esté oculto', () => {
    const html = renderDashboard({ ...REPORT, categories: [] });

    assert.match(html, /Sin categorías para los filtros seleccionados/);
    assert.ok(html.includes(
      'El reporte no encontró categorías con productos dentro del universo filtrado.'
    ));
  });

  it('expone isPromotionAvailable y el CTA del Topbar con su gate accesible', () => {
    assert.strictEqual(isPromotionAvailable({ deadStockCount: 0 }), false);
    assert.strictEqual(isPromotionAvailable({ deadStockCount: 1 }), true);
    assert.strictEqual(isPromotionAvailable(null), false);

    assert.match(source, /Aplicar promoción \/ descuento/);
    assert.match(source, /ih-promotion-cta/);
    assert.match(source, /aria-disabled=\{loading \|\| !promotionAvailable\}/);
  });

  it('elimina el pie global duplicado y mantiene el paginador dentro de ih-table-card', () => {
    assert.doesNotMatch(source, /ih-global-footer|pageSummary|ih-footer-note/);

    const cardStart = source.indexOf('ih-table-card');
    const paginationStart = source.indexOf('<EnterprisePagination', cardStart);
    const cardEnd = source.indexOf('</section>', cardStart);

    assert.ok(cardStart >= 0, 'debe existir la tarjeta del reporte');
    assert.ok(paginationStart > cardStart, 'el paginador debe ir dentro de la tarjeta');
    assert.ok(cardEnd > paginationStart, 'el paginador no debe salir de la tarjeta');
  });
});
