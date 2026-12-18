// Bloque 5 (13-rentabilidad): S4 encabezado único/Topbar/exportaciones, S5 copy y
// contraste, S6 grilla sin huecos, Single y estado vacío. El runner no tiene DOM, por lo
// que se usa montaje SSR y lectura de las fuentes para Topbar y CSS.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import ProfitabilityPage, {
  ProfitabilityDashboard,
  kpiSpanClass,
} from './ProfitabilityPage.jsx';
import { AuthProvider } from '../context/AuthContext';

const here = path.dirname(fileURLToPath(import.meta.url));
const pageSource = fs.readFileSync(path.resolve(here, 'ProfitabilityPage.jsx'), 'utf-8');
const pageCss = fs.readFileSync(path.resolve(here, 'ProfitabilityPage.css'), 'utf-8');
const apiSource = fs.readFileSync(path.resolve(here, '../services/profitabilityApi.js'), 'utf-8');

globalThis.sessionStorage = {
  getItem: () => JSON.stringify({ id: 1, name: 'Test User', cedula: 'V-1', role: 'Admin' }),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

const SUMMARY = {
  reportCurrencyCode: 'USD',
  reportCurrencySymbol: '$',
  isSingleCurrency: false,
  accrued: {
    netSales: 1850,
    cogs: 900,
    grossProfit: 600,
    grossMarginPercent: 40,
    serviceCommissions: 120,
    fxDifferenceInformational: 30,
    pettyCashExpenses: 45,
    paymentMethodFees: 25,
    operatingExpenses: 60,
    netProfit: 590,
    netMarginPercent: 31.89,
  },
  realized: {
    netProfit: 505,
  },
  coverage: {
    costCoveragePercent: 81.08,
    feeCoveragePercent: 92.5,
    unknownCostRevenue: 350,
    unknownCostLinesCount: 4,
    unknownFeePaymentAmount: 120,
    unknownFeePaymentsCount: 2,
  },
  breakdown: {
    series: [
      {
        label: '01/11',
        accruedNetProfit: 300,
        realizedNetProfit: 250,
        accruedNetSales: 900,
        realizedCollectedRevenue: 800,
      },
    ],
    paymentMethods: [
      {
        paymentMethodId: 1,
        paymentMethodName: 'Punto de Venta',
        collectedAmount: 1200,
        feeAmount: 18,
        feeCoveragePercent: 100,
      },
    ],
    categories: [],
    products: [],
    sellers: [],
    alerts: [],
  },
  alerts: [],
};

const EMPTY_SUMMARY = {
  ...SUMMARY,
  breakdown: {
    series: [],
    paymentMethods: [],
    categories: [],
    products: [],
    sellers: [],
    alerts: [],
  },
};

function renderPage() {
  return renderToString(
    <AuthProvider>
      <ProfitabilityPage />
    </AuthProvider>
  );
}

function renderDashboard(summary = SUMMARY) {
  return renderToString(
    <ProfitabilityDashboard
      summary={summary}
      viewMode="both"
      onViewModeChange={() => {}}
    />
  );
}

describe('S4 — encabezado único y Topbar', () => {
  it('1. elimina EnterprisePageHeader y registra el título/refresh en el Topbar', () => {
    assert.doesNotMatch(pageSource, /EnterprisePageHeader/);
    assert.match(pageSource, /useTopbarConfig/);
    assert.match(pageSource, /title: 'Rentabilidad'/);
    assert.match(pageSource, /'Estado de Resultados devengado y percibido'/);
    assert.match(pageSource, /Actualizar rentabilidad/);
  });

  it('2. no pinta un <h1> duplicado en el cuerpo de la página', () => {
    const html = renderPage();
    assert.doesNotMatch(html, /<h1/i);
    assert.match(html, /Vista de rentabilidad/);
  });
});

describe('S4 — exportaciones unificadas', () => {
  it('3. expone un único toolbar CSV/Excel/PDF y nunca rotula XLSX', () => {
    const html = renderPage();

    assert.match(html, /profitability-export-toolbar/);
    assert.match(html, /Exportar CSV/);
    assert.match(html, /Exportar Excel/);
    assert.match(html, /Exportar PDF/);
    assert.doesNotMatch(html, /XLSX/);
    assert.strictEqual((html.match(/profitability-export-btn/g) || []).length, 3);
  });

  it('4. conserva xlsx como formato interno del cliente API', () => {
    assert.match(pageSource, /EXPORT_FORMATS = Object\.freeze\(\['csv', 'xlsx', 'pdf'\]\)/);
    assert.match(apiSource, /EXPORT_FORMATS = Object\.freeze\(\['csv', 'xlsx', 'pdf'\]\)/);
  });
});

describe('S5 — copy y contraste', () => {
  it('5. renombra fee a comisión en la cobertura y en métodos de pago', () => {
    const html = renderDashboard();

    assert.match(html, /Cobros sin comisión:/);
    assert.match(html, /Cobertura comisión/);
    assert.doesNotMatch(html, /Cobros sin fee/);
    assert.doesNotMatch(html, /Cobertura fee/);
  });

  it('6. usa la paleta AA en KPIs y el tab activo violeta sin sombra', () => {
    for (const color of ['#047857', '#B45309', '#1D4ED8', '#34D399', '#FBBF24', '#60A5FA']) {
      assert.match(pageCss, new RegExp(color, 'i'), `missing ${color}`);
    }

    assert.doesNotMatch(pageCss, /#10B981/i);
    assert.doesNotMatch(pageCss, /#3B82F6/i);

    const activeTab = pageCss.match(/\.profitability-view-toggle \.ent-tab\.is-active\s*\{[^}]*\}/s);
    assert.ok(activeTab, 'missing .profitability-view-toggle .ent-tab.is-active rule');
    assert.match(activeTab[0], /#7C3AED/i);
    assert.match(activeTab[0], /#FFFFFF/i);
    assert.match(activeTab[0], /font-weight:\s*600/);
    assert.match(activeTab[0], /box-shadow:\s*none/);
  });
});

describe('S6 — grilla sin huecos, Single y estado vacío', () => {
  it('7. reparte los spans de los KPIs sin dejar filas huérfanas', () => {
    assert.strictEqual(kpiSpanClass(0, 11), 'kpi-span-3');
    assert.strictEqual(kpiSpanClass(7, 11), 'kpi-span-3');
    assert.strictEqual(kpiSpanClass(8, 11), 'kpi-span-4');
    assert.strictEqual(kpiSpanClass(10, 11), 'kpi-span-4');

    assert.strictEqual(kpiSpanClass(7, 10), 'kpi-span-3');
    assert.strictEqual(kpiSpanClass(8, 10), 'kpi-span-6');
    assert.strictEqual(kpiSpanClass(9, 10), 'kpi-span-6');

    for (let index = 0; index < 8; index += 1) {
      assert.strictEqual(kpiSpanClass(index, 8), 'kpi-span-3');
    }

    assert.match(pageCss, /\.profitability-kpis\s*\{[^}]*repeat\(12/s);
    assert.match(pageCss, /@media \(max-width: 1100px\)[\s\S]*?grid-template-columns: repeat\(2/);
    assert.match(pageCss, /@media \(max-width: 640px\)[\s\S]*?grid-template-columns: 1fr/);
  });

  it('8. oculta DIFERENCIA FX en Single y reajusta la última fila', () => {
    const single = renderDashboard({ ...SUMMARY, isSingleCurrency: true });
    assert.doesNotMatch(single, /DIFERENCIA FX/);
    assert.match(single, /UTILIDAD DEVENGADA/);
    assert.match(single, /MARGEN NETO/);
    assert.match(single, /AJUSTES DE REDONDEO/);
    // 11 detail KPIs in Single -> 8 span-3 + 3 span-4 remainder, never orphan spans.
    assert.strictEqual((single.match(/kpi-span-4/g) || []).length, 3);
    assert.doesNotMatch(single, /kpi-span-6/);

    const dual = renderDashboard();
    assert.match(dual, /DIFERENCIA FX \(INFORMATIVA\)/);
    // 12 detail KPIs in Dual -> every card spans 3 columns (four full rows).
    assert.strictEqual((dual.match(/kpi-span-3/g) || []).length, 12);
    assert.doesNotMatch(dual, /kpi-span-4/);
    assert.doesNotMatch(dual, /kpi-span-6/);
  });

  it('9. envuelve el estado vacío en una tarjeta plana de 1px', () => {
    const html = renderDashboard(EMPTY_SUMMARY);

    assert.match(html, /profitability-empty-card/);
    assert.match(html, /Sin movimientos para el período seleccionado/);
    assert.match(html, /Ajuste el rango de fechas o los filtros/);
  });

  it('10. elimina sombras de tarjetas, KPIs y tablas sin tocar focus rings', () => {
    assert.match(pageCss, /\.profitability-page \.ent-card[^{]*\{[^}]*box-shadow:\s*none/s);
    assert.match(pageCss, /\.profitability-page \.ent-table-card[^{]*\{[^}]*box-shadow:\s*none/s);
    assert.match(pageCss, /\.profitability-page \.ent-kpi-card[^{]*\{[^}]*box-shadow:\s*none/s);
    assert.match(pageCss, /\.profitability-empty-card\s*\{[^}]*box-shadow:\s*none/s);
    assert.doesNotMatch(pageCss, /:focus[^{]*\{[^}]*box-shadow:\s*none/i);
  });
});
