// Bloque 8 — 21 tasa de cambio: shell en Topbar, ecuación con gap, borrador de 4 decimales,
// CTA gateado y pluralización exacta del historial.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import React from 'react';
import { renderToString } from 'react-dom/server';
import ExchangeRatePage, {
  EXCHANGE_RATE_LIMIT_MESSAGE,
  ExchangeRateHistory,
  MAX_RATE_DECIMALS,
  buildHistoryRows,
  evaluateExchangeRateDraft,
  formatExchangeRateInput,
} from './ExchangeRatePage.jsx';
import { AuthProvider } from '../context/AuthContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const PAGE_SOURCE = fs.readFileSync(path.resolve(__dirname, 'ExchangeRatePage.jsx'), 'utf-8');
const PAGE_CSS = fs.readFileSync(path.resolve(__dirname, 'ExchangeRatePage.css'), 'utf-8');

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };
globalThis.sessionStorage = {
  getItem: () => JSON.stringify({ id: 1, name: 'Admin', cedula: 'V-1', role: 'Admin' }),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

const SINGLE_COP = {
  mode: 'Single',
  primaryCurrencyCode: 'COP',
  primaryCurrencySymbol: 'COP',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

const COHERENT_HISTORY = [
  { date: '2026-11-25', rate: 50, updatedAtLocal: '2026-11-25T10:30:00' },
];

function seedProfile(profile) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function renderPage() {
  return renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <ExchangeRatePage />
      </ExchangeRateProvider>
    </AuthProvider>
  ).replace(/<!--[\s\S]*?-->/g, '');
}

function buttonFor(html, label) {
  const matcher = new RegExp(
    `<button[^>]*>(?:(?!</button>)[\\s\\S])*?${label}(?:(?!</button>)[\\s\\S])*?</button>`,
  );
  return html.match(matcher)?.[0] ?? '';
}

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

describe('Bloque 8 — 21 tasa de cambio: shell y tipografía', () => {
  beforeEach(() => storage.clear());

  it('1. elimina el h1 duplicado y Volver al POS; el título vive en el Topbar', () => {
    assert.doesNotMatch(PAGE_SOURCE, /<h1/);
    assert.doesNotMatch(PAGE_SOURCE, /Volver al POS/);
    assert.doesNotMatch(PAGE_SOURCE, /EnterprisePageHeader/);
    assert.match(PAGE_SOURCE, /useTopbarConfig/);
    assert.match(PAGE_SOURCE, /title: 'Tasa de Cambio'/);
    assert.match(PAGE_SOURCE, /Modo Híbrido/);
    assert.match(PAGE_SOURCE, /Actualizar/);
  });

  it('2. la ecuación usa inline-flex, baseline, gap y tabular-nums sin espacios literales', () => {
    seedProfile(DUAL_USD_VES);
    const html = renderPage();

    assert.match(PAGE_CSS, /\.xr-rate-equation[\s\S]*?display: inline-flex/);
    assert.match(PAGE_CSS, /\.xr-rate-equation[\s\S]*?align-items: baseline/);
    assert.match(PAGE_CSS, /\.xr-rate-equation[\s\S]*?gap: 8px/);
    assert.match(PAGE_CSS, /\.xr-rate-equation[\s\S]*?font-variant-numeric: tabular-nums/);
    assert.match(
      html,
      /<span class="xr-eq-unit" aria-hidden="true">1 USD =<\/span><span class="xr-eq-value" aria-hidden="true">0,0000<\/span><span class="xr-eq-unit" aria-hidden="true">Bs\.S<\/span>/,
    );
  });

  it('3. el input compuesto es Enterprise: marco recortado, ring y control interno sin bordes', () => {
    assert.match(PAGE_CSS, /\.xr-rate-frame[\s\S]*?overflow: hidden/);
    assert.match(PAGE_CSS, /\.xr-rate-frame:focus-within[\s\S]*?box-shadow: 0 0 0 2px/);
    assert.match(PAGE_CSS, /\.xr-rate-input[\s\S]*?border: 0/);
    assert.match(PAGE_CSS, /\.xr-frame-affix[\s\S]*?border-right: 1px solid/);
    assert.match(PAGE_CSS, /\.xr-frame-affix:last-child[\s\S]*?border-left: 1px solid/);
    assert.match(PAGE_CSS, /\.xr-card,[\s\S]*?box-shadow: none/);
  });
});

describe('Bloque 8 — 21 tasa de cambio: lógica de borrador y formato', () => {
  it('4. Guardar queda deshabilitado sin cambios, con cero o con una tasa inválida', () => {
    seedProfile(DUAL_USD_VES);
    const html = renderPage();
    assert.match(buttonFor(html, 'Guardar'), /disabled/);

    assert.deepStrictEqual(evaluateExchangeRateDraft('', 50), { valid: false, dirty: false, value: 0 });
    assert.deepStrictEqual(evaluateExchangeRateDraft('0', 50), { valid: false, dirty: false, value: 0 });
    assert.deepStrictEqual(evaluateExchangeRateDraft('abc', 50), { valid: false, dirty: false, value: 0 });
    assert.deepStrictEqual(evaluateExchangeRateDraft('50,0000', 50), { valid: true, dirty: false, value: 50 });
    assert.deepStrictEqual(evaluateExchangeRateDraft('50,0001', 50), { valid: true, dirty: true, value: 50.0001 });
    assert.deepStrictEqual(evaluateExchangeRateDraft('50,00001', 50), { valid: false, dirty: false, value: 0 });
    assert.deepStrictEqual(evaluateExchangeRateDraft('36.500', 36), { valid: true, dirty: true, value: 36.5 });
  });

  it('4b. rechaza la tasa cuya techo a 2 decimales es >= 1.000.000 y acepta 999999.99', () => {
    const atLimit = evaluateExchangeRateDraft('1000000', 50);
    assert.equal(atLimit.valid, false);
    assert.equal(atLimit.dirty, false);
    assert.equal(atLimit.error, EXCHANGE_RATE_LIMIT_MESSAGE);
    assert.match(atLimit.error, /1\.000\.000/);

    const ceilingToLimit = evaluateExchangeRateDraft('999999.999', 50);
    assert.equal(ceilingToLimit.valid, false);
    assert.equal(ceilingToLimit.dirty, false);
    assert.equal(ceilingToLimit.error, EXCHANGE_RATE_LIMIT_MESSAGE);

    assert.deepStrictEqual(
      evaluateExchangeRateDraft('999999.99', 50),
      { valid: true, dirty: true, value: 999999.99 },
    );
  });

  it('4c. el guardado manual envía solo { value } y omite el campo date sin uso', () => {
    assert.doesNotMatch(PAGE_SOURCE, /date:\s*today/);
    assert.match(PAGE_SOURCE, /api\.post\('\/api\/exchange-rate', \{ value: draft\.value \}\)/);
  });

  it('5. conserva hasta 4 decimales sin truncar a 2', () => {
    assert.equal(MAX_RATE_DECIMALS, 4);
    assert.equal(formatExchangeRateInput(50), '50,0000');
    assert.equal(formatExchangeRateInput(50.125), '50,1250');
    assert.equal(formatExchangeRateInput(924.3654), '924,3654');
    assert.equal(formatExchangeRateInput(0), '');
  });

  it('6. modo Single queda limpio, sin Bs.S ni controles de tasa', () => {
    seedProfile(SINGLE_COP);
    const html = renderPage();

    assert.match(html, /El régimen monetario Single no utiliza tasa de cambio/);
    assert.doesNotMatch(html, /Bs\.S/);
    assert.doesNotMatch(html, /TASA VIGENTE/);
    assert.doesNotMatch(html, /Sincronizar BCV/);
  });
});

describe('Bloque 8 — 21 tasa de cambio: pluralización y fixture coherente', () => {
  it('7. pluraliza 1 registro / {n} registros y el paginador acompaña', () => {
    const singleRow = buildHistoryRows(COHERENT_HISTORY);
    const singleHtml = visibleText(renderToString(<ExchangeRateHistory rows={singleRow} />));
    assert.match(singleHtml, />1 registro</);
    assert.doesNotMatch(singleHtml, /1 registros/);
    assert.match(singleHtml, /Mostrando 1-1 de 1 registro/);

    const threeRows = buildHistoryRows([
      ...COHERENT_HISTORY,
      { date: '2026-11-24', rate: 49, updatedAtLocal: '2026-11-24T10:30:00' },
      { date: '2026-11-23', rate: 48, updatedAtLocal: '2026-11-23T10:30:00' },
    ]);
    const threeHtml = visibleText(renderToString(<ExchangeRateHistory rows={threeRows} />));
    assert.match(threeHtml, />3 registros</);
    assert.match(threeHtml, /Mostrando 1-3 de 3 registros/);
  });

  it('8. la fecha del fixture coincide con el registro mostrado', () => {
    const rows = buildHistoryRows(COHERENT_HISTORY);
    assert.equal(rows.length, 1);
    assert.equal(rows[0].dateDisplay, '25/11/2026');
    assert.equal(rows[0].updatedAtDisplay, '25/11/2026 10:30');
    assert.equal(rows[0].statusLabel, 'Vigente');

    const html = visibleText(renderToString(<ExchangeRateHistory rows={rows} />));
    assert.match(html, /25\/11\/2026/);
    assert.match(html, />1 registro</);
  });
});
