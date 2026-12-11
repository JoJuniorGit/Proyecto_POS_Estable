// 8.211-T4b2b2b (S9): el filtro de moneda del catálogo arranca en la moneda local del perfil
// (secundaria en `Dual`, primaria en `Single`) y ofrece únicamente las monedas del perfil. Sin
// aritmética nueva: los precios se formatean con formatPrimary/formatSecondary.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CatalogPage, {
  buildCatalogCurrencyOptions,
  buildProductsQuery,
  resolveCatalogCurrencySelection,
  resolveCatalogSearchUpdate,
  resolveStockTone,
} from './CatalogPage.jsx';
import { AuthProvider } from '../context/AuthContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const catalogSource = fs.readFileSync(path.resolve(__dirname, 'CatalogPage.jsx'), 'utf-8');
const normalizedCatalogSource = catalogSource.replace(/\s+/g, ' ');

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

const DUAL_USD_COP = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'COP',
  secondaryCurrencySymbol: 'COP',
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

const SINGLE_COP = {
  mode: 'Single',
  primaryCurrencyCode: 'COP',
  primaryCurrencySymbol: 'COP',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

function useProfile(profile) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function renderCatalog() {
  return visibleText(renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <CatalogPage />
      </ExchangeRateProvider>
    </AuthProvider>
  ));
}

describe('8.211-T4b2b2b — catalog currency filter', () => {
  beforeEach(() => storage.clear());

  it('1. builds the primary/secondary options and defaults to the local currency', () => {
    assert.deepStrictEqual(buildCatalogCurrencyOptions(DUAL_USD_COP), [
      { value: 'USD', label: 'USD' },
      { value: 'COP', label: 'COP' },
    ]);
    assert.strictEqual(resolveCatalogCurrencySelection(DUAL_USD_COP), 'COP');
    assert.strictEqual(resolveCatalogCurrencySelection(SINGLE_COP), 'COP');
    assert.deepStrictEqual(buildCatalogCurrencyOptions(DUAL_USD_VES), [
      { value: 'USD', label: 'USD' },
      { value: 'VES', label: 'Bs.S' },
    ]);
  });

  it('2. renders the Dual USD/COP options and selects the COP local currency', () => {
    useProfile(DUAL_USD_COP);
    const html = renderCatalog();

    assert.match(html, /<option value="USD">USD<\/option>/);
    assert.match(html, /<option value="COP" selected="">COP<\/option>/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('3. hides the currency selector in Single COP', () => {
    useProfile(SINGLE_COP);
    const html = renderCatalog();

    // S5: en Single no existe selector de moneda (sólo se muestra en Dual).
    assert.doesNotMatch(html, /Moneda:/);
    assert.doesNotMatch(html, /value="USD"/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('4. keeps the USD/Bs.S options in Dual USD/VES', () => {
    useProfile(DUAL_USD_VES);
    const html = renderCatalog();

    assert.match(html, /<option value="USD">USD<\/option>/);
    assert.match(html, /<option value="VES" selected="">Bs\.S<\/option>/);
  });
});

describe('CatalogPage — search resets pagination to page 1', () => {
  it('1. returns null on initial mount or when the search term did not change', () => {
    assert.strictEqual(resolveCatalogSearchUpdate('', ''), null);
    assert.strictEqual(resolveCatalogSearchUpdate('harina', 'harina'), null);
    assert.strictEqual(resolveCatalogSearchUpdate(undefined, ''), null);
  });

  it('2. resets page to 1 when searching while on page > 1 or clearing an active search', () => {
    let currentPage = 3;
    const appliedSearch = '';

    const nextFromPage3 = resolveCatalogSearchUpdate('harina', appliedSearch);
    assert.deepStrictEqual(nextFromPage3, { debouncedSearch: 'harina', page: 1 });

    currentPage = nextFromPage3.page;
    assert.strictEqual(currentPage, 1);
    assert.strictEqual(
      buildProductsQuery({
        page: currentPage,
        pageSize: 25,
        filter: nextFromPage3.debouncedSearch,
        sortBy: 'name',
        isDescending: false,
        categoryId: '',
      }),
      '/api/products?page=1&pageSize=25&filter=harina&sortBy=name&isDescending=false'
    );

    const clearedFromPage2 = resolveCatalogSearchUpdate('', 'harina');
    assert.deepStrictEqual(clearedFromPage2, { debouncedSearch: '', page: 1 });
  });

  it('3. applies debounced search together with setCurrentPage(1) without extra mount resets', () => {
    assert.ok(
      normalizedCatalogSource.includes(
        'const next = resolveCatalogSearchUpdate(search, debouncedSearchRef.current); if (!next) return undefined;'
      ),
      'initial mount or unchanged search must short-circuit without resetting pagination'
    );
    assert.ok(
      normalizedCatalogSource.includes(
        'setDebouncedSearch(next.debouncedSearch); setCurrentPage(next.page);'
      ),
      'search debounce must batch debouncedSearch and page=1 together'
    );
    assert.ok(
      normalizedCatalogSource.includes(
        'clearTimeout(searchTimerRef.current); searchTimerRef.current = null; } setDebouncedSearch(search); setCurrentPage(1);'
      ),
      'form submit must cancel any pending timer and immediately apply search at page 1'
    );
  });
});

describe('CatalogPage — stock tone (S6)', () => {
  it('resolves ok/low/out with the product threshold and the 5-unit fallback', () => {
    assert.strictEqual(resolveStockTone(0, 5), 'out');
    assert.strictEqual(resolveStockTone(-3, 5), 'out');
    assert.strictEqual(resolveStockTone(1, 5), 'low');
    assert.strictEqual(resolveStockTone(5, 5), 'low');
    assert.strictEqual(resolveStockTone(6, 5), 'ok');
    assert.strictEqual(resolveStockTone(4), 'low', 'sin umbral usa el fallback 5');
    assert.strictEqual(resolveStockTone(5, 0), 'low', 'umbral <= 0 usa el fallback 5');
    assert.strictEqual(resolveStockTone(10, undefined), 'ok');
  });
});
