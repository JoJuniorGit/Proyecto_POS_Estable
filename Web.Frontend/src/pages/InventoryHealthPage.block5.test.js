// Bloque 5 — 14 salud de inventario (S7/S8/S9): tildes, trato formal, leyenda única,
// CTA del Topbar, paginador integrado en la tarjeta y símbolo monetario dinámico.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import {
  InventoryHealthDashboard,
  formatHealthMoney,
  isPromotionAvailable,
} from './InventoryHealthPage.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'InventoryHealthPage.jsx'), 'utf-8');
const css = fs.readFileSync(path.resolve(__dirname, 'InventoryHealthPage.css'), 'utf-8');

const FILTERS = {
  salesWindowDays: 90,
  deadStockDays: 60,
  categoryId: '',
  searchText: '',
  rotationClass: '',
};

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
      categoryName: 'Lácteos',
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
      categoryName: 'Lácteos',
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

function renderDashboard(props = {}) {
  return renderToString(
    React.createElement(InventoryHealthDashboard, {
      report: REPORT,
      loading: false,
      error: '',
      filters: FILTERS,
      appliedFilters: FILTERS,
      onFilterChange: () => {},
      categories: [],
      ...props,
    })
  );
}

describe('Bloque 5 — 14 salud de inventario: ortografía y trato formal', () => {
  it('a. restaura tildes en KPIs, distribución, filtros y cabeceras', () => {
    const html = renderDashboard();

    assert.match(html, /Rotación/);
    assert.match(html, /ALTA ROTACIÓN/);
    assert.match(html, /MEDIA ROTACIÓN/);
    assert.match(html, /Distribución/);
    assert.match(html, /Categoría/);
    assert.match(html, /días/);

    assert.doesNotMatch(html, /Rotacion/);
    assert.doesNotMatch(html, /ALTA ROTACION/);
    assert.doesNotMatch(html, /Distribucion/);
    assert.doesNotMatch(html, /Categoria/);
    assert.doesNotMatch(html, /dias/);
  });

  it('b. usa el trato formal exacto en ambos estados vacíos', () => {
    const productsEmpty = renderDashboard({
      report: { ...REPORT, products: [], totalCount: 0, totalPages: 0 },
    });
    assert.ok(productsEmpty.includes(
      'Ajuste la categoría, la ventana de ventas o el umbral de stock muerto, o limpie la búsqueda para ampliar el universo analizado.'
    ));
    assert.doesNotMatch(productsEmpty, /Ajusta la categoria/);

    const categoriesEmpty = renderDashboard({
      report: { ...REPORT, categories: [] },
    });
    assert.ok(categoriesEmpty.includes(
      'El reporte no encontró categorías con productos dentro del universo filtrado.'
    ));
  });
});

describe('Bloque 5 — 14 salud de inventario: encabezado, leyenda y CTA', () => {
  it('c. muestra la leyenda de ventana una sola vez dentro de FILTROS DEL REPORTE', () => {
    const html = renderDashboard();
    const legend = 'Ventana: 90 días · Stock muerto ≥ 60 días';

    assert.strictEqual(html.split(legend).length - 1, 1);
    assert.doesNotMatch(html, /ih-footer-note/);
    assert.doesNotMatch(source, /ih-footer-note|pageSummary/);
  });

  it('d. expone isPromotionAvailable y el botón del Topbar usa la clase propia', () => {
    assert.strictEqual(isPromotionAvailable({ deadStockCount: 0 }), false);
    assert.strictEqual(isPromotionAvailable({ deadStockCount: 0, totalCount: 3 }), false);
    assert.strictEqual(isPromotionAvailable({ deadStockCount: 1 }), true);
    assert.strictEqual(isPromotionAvailable(null), false);

    assert.match(source, /className="ent-btn[^"]*ih-promotion-cta[^"]*"/);
    assert.match(source, /deadStockCount/);
    assert.match(source, /Aplicar promoción \/ descuento/);
    assert.match(source, /aria-disabled=\{/);
  });

  it('g. registra título y acciones en el Topbar y elimina EnterprisePageHeader', () => {
    assert.doesNotMatch(source, /EnterprisePageHeader/);
    assert.match(source, /useTopbarConfig/);
    assert.match(source, /title: 'Salud de inventario'/);
    assert.match(source, /Rotación comercial, stock muerto y capital inmovilizado/);
  });
});

describe('Bloque 5 — 14 salud de inventario: paginador y símbolo', () => {
  it('e. integra el paginador en el pie de la tarjeta y pluraliza 1 producto / {n} productos', () => {
    const one = renderDashboard();
    assert.match(one, /Mostrando 1-1 de 1 producto/);

    const two = renderDashboard({
      report: { ...REPORT, totalCount: 2, totalPages: 1 },
    });
    assert.match(two, /Mostrando 1-2 de 2 productos/);

    const cardStart = one.indexOf('ih-table-card');
    const paginationStart = one.indexOf('ent-pagination');
    const cardEnd = one.indexOf('</section>', cardStart);
    assert.ok(cardStart >= 0, 'debe existir la tarjeta de tabla');
    assert.ok(paginationStart > cardStart, 'el paginador debe quedar dentro de la tarjeta');
    assert.ok(paginationStart < cardEnd, 'el paginador no debe salir de la tarjeta');

    assert.doesNotMatch(one, /ih-global-footer/);
    assert.doesNotMatch(source, /ih-global-footer/);
    assert.doesNotMatch(css, /ih-global-footer/);
    assert.match(css, /\.ih-table-card \.ent-pagination\s*\{[\s\S]*?border-top:\s*1px solid var\(--ent-border-soft\)/);
    assert.match(css, /\.ih-table-card \.ent-pagination\s*\{[\s\S]*?border-radius:\s*0/);
  });

  it('f. respeta el símbolo monetario dinámico con default $', () => {
    assert.strictEqual(formatHealthMoney(1234.5), '$ 1.234,50');
    assert.strictEqual(formatHealthMoney(1234.5, 'Bs.S'), 'Bs.S 1.234,50');
  });

  it('deja planas las superficies y corrige el contraste de los porcentajes', () => {
    for (const selector of [
      'ih-filters-card',
      'ih-kpi-card',
      'ih-distribution-card',
      'ih-table-card',
      'ih-loading-block',
      'ih-notice',
    ]) {
      assert.match(
        css,
        new RegExp(`\\.${selector}[^{}]*\\{[^{}]*box-shadow:\\s*none`),
        `${selector} debe quedar sin sombra`
      );
    }

    assert.match(css, /\.ih-kpi-percent\.is-high\s*\{[^}]*color:\s*#15803D/i);
    assert.match(css, /\.ih-kpi-percent\.is-medium\s*\{[^}]*color:\s*#B45309/i);
    assert.match(css, /\.ih-kpi-percent\.is-dead\s*\{[^}]*color:\s*#B91C1C/i);
  });
});
