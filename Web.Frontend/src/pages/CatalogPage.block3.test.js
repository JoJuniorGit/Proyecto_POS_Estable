// S8 (Bloque 3 — 07 catálogo): encabezado único en Topbar, selector de moneda solo en Dual,
// plural del paginador, pill de stock y tarjeta enterprise única.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CatalogPage, { resolveStockTone } from './CatalogPage.jsx';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import { AuthProvider } from '../context/AuthContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const catalogSource = fs.readFileSync(path.resolve(__dirname, 'CatalogPage.jsx'), 'utf-8');
const catalogCss = fs.readFileSync(path.resolve(__dirname, 'CatalogPage.css'), 'utf-8');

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
  getItem: () => JSON.stringify({ id: 1, name: 'Admin Test', cedula: 'V-1', role: 'Admin' }),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

const SINGLE_VES = {
  mode: 'Single',
  primaryCurrencyCode: 'VES',
  primaryCurrencySymbol: 'Bs.S',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

function renderCatalog() {
  return renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <CatalogPage />
      </ExchangeRateProvider>
    </AuthProvider>
  ).replace(/<!--[\s\S]*?-->/g, '');
}

const renderPagination = (totalCount) => renderToString(
  <EnterprisePagination
    currentPage={1}
    totalPages={1}
    totalCount={totalCount}
    pageSize={25}
    itemLabel="productos"
    itemLabelSingular="producto"
  />
);

describe('Bloque 3 — 07 catálogo: encabezado único y actualización', () => {
  it('declara el título una sola vez y lo registra en el Topbar', () => {
    assert.strictEqual(
      (catalogSource.match(/Catálogo de Productos/g) || []).length,
      1,
      'el título debe existir solo en la configuración del Topbar',
    );
    assert.doesNotMatch(catalogSource, /catalog-header|catalog-title/);
    assert.match(catalogSource, /useTopbarConfig/);
    assert.match(catalogSource, /Actualizar/);
  });
});

describe('Bloque 3 — 07 catálogo: selector de moneda', () => {
  beforeEach(() => storage.clear());

  it('oculta Moneda: en perfil Single', () => {
    storage.set('monetary_profile_client', JSON.stringify(SINGLE_VES));
    const html = renderCatalog();
    assert.doesNotMatch(html, /Moneda:/);
  });

  it('muestra Moneda: en perfil Dual USD/VES', () => {
    storage.set('monetary_profile_client', JSON.stringify(DUAL_USD_VES));
    const html = renderCatalog();
    assert.match(html, /Moneda:/);
  });
});

describe('Bloque 3 — 07 catálogo: pie, stock y tarjeta', () => {
  it('el paginador pluraliza 1 producto / {n} productos', () => {
    assert.match(renderPagination(1), /Mostrando 1-1 de 1 producto/);
    assert.match(renderPagination(2), /Mostrando 1-2 de 2 productos/);
  });

  it('resolveStockTone cubre ok/low/out y el umbral fallback de 5', () => {
    assert.strictEqual(resolveStockTone(0, 5), 'out');
    assert.strictEqual(resolveStockTone(-1, 5), 'out');
    assert.strictEqual(resolveStockTone(3, 5), 'low');
    assert.strictEqual(resolveStockTone(5, 5), 'low');
    assert.strictEqual(resolveStockTone(6, 5), 'ok');
    assert.strictEqual(resolveStockTone(4), 'low', 'sin umbral usa 5');
    assert.strictEqual(resolveStockTone(5, 0), 'low', 'umbral <= 0 usa 5');
  });

  it('mantiene buscador completo, una sola tarjeta y el paginador dentro de ella', () => {
    assert.match(catalogSource, /placeholder="Buscar por nombre o SKU\.\.\."/);
    assert.match(catalogCss, /min-width: 240px/);
    assert.strictEqual(
      (catalogSource.match(/ent-table-card/g) || []).length,
      1,
      'no debe existir una segunda tarjeta',
    );

    const cardIndex = catalogSource.indexOf('<section className="ent-table-card cat-table-card">');
    const paginationIndex = catalogSource.indexOf('<EnterprisePagination');
    const cardCloseIndex = catalogSource.lastIndexOf('</section>');
    assert.ok(cardIndex >= 0, 'debe existir la tarjeta enterprise');
    assert.ok(paginationIndex > cardIndex, 'el paginador debe ir después del inicio de la tarjeta');
    assert.ok(paginationIndex < cardCloseIndex, 'el paginador debe quedar dentro de la tarjeta');
  });
});
