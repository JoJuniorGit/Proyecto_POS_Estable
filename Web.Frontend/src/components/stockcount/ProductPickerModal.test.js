import { describe, it } from 'node:test';
import assert from 'node:assert';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import ProductPickerModal, {
  MAX_SCOPE_PRODUCTS,
  formatScopeCounter,
  isCountablePickerProduct,
  toggleScopeProduct,
} from './ProductPickerModal.jsx';

const baseProduct = (overrides = {}) => ({
  id: 10,
  sku: 'SKU-1',
  name: 'Harina',
  isActive: true,
  isDeleted: false,
  isCashAdvance: false,
  isGroupHeader: false,
  isStockShared: false,
  parentProductId: null,
  parentIsStockShared: false,
  ...overrides,
});

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

describe('ProductPickerModal — WU3 product scope', () => {
  it('1. only countable, active products can be selected', () => {
    assert.strictEqual(isCountablePickerProduct(baseProduct()), true);
    assert.strictEqual(isCountablePickerProduct(baseProduct({ isActive: false })), false);
    assert.strictEqual(isCountablePickerProduct(baseProduct({ isDeleted: true })), false);
    assert.strictEqual(isCountablePickerProduct(baseProduct({ isCashAdvance: true })), false);
    assert.strictEqual(isCountablePickerProduct(baseProduct({ isGroupHeader: true, isStockShared: false })), false);
    assert.strictEqual(
      isCountablePickerProduct(baseProduct({ parentProductId: 1, parentIsStockShared: true })),
      false
    );
    assert.strictEqual(isCountablePickerProduct(null), false);
  });

  it('2. toggles selection, removes duplicates and enforces the max', () => {
    const product = baseProduct();
    const first = toggleScopeProduct([], product);
    assert.deepStrictEqual(first.selected, [{ id: 10, sku: 'SKU-1', name: 'Harina' }]);
    assert.strictEqual(first.error, null);

    const removed = toggleScopeProduct(first.selected, product);
    assert.deepStrictEqual(removed.selected, []);

    const atMax = Array.from({ length: 2 }, (_, index) => ({
      id: index + 1,
      sku: `SKU-${index + 1}`,
      name: `Producto ${index + 1}`,
    }));
    const blocked = toggleScopeProduct(atMax, product, 2);
    assert.strictEqual(blocked.selected.length, 2);
    assert.match(blocked.error, /Máximo 2/);
    assert.strictEqual(formatScopeCounter(blocked.selected.length, 2), '2 / 2');
  });

  it('3. renders the counter and selected chips without stock or cost fields', () => {
    const html = renderToString(
      <ProductPickerModal
        categories={[{ id: 1, name: 'Alimentos', path: 'Alimentos' }]}
        selectedProducts={[{ id: 10, sku: 'SKU-1', name: 'Harina' }]}
        onClose={() => {}}
        onConfirm={() => {}}
      />
    );

    assert.match(html, /Seleccionar productos/);
    assert.match(
      html,
      /Solo se podrán escanear los productos seleccionados\. El conteo permanece ciego: no se muestran existencias ni costos\./
    );
    assert.match(html, /Buscar por nombre o SKU\.\.\./);
    assert.match(html, /1 \/ 1000/);
    assert.strictEqual(
      (html.match(/1 \/ 1000/g) || []).length,
      1,
      'the selection counter must render exactly once (Seleccionados head)'
    );
    assert.match(html, /Harina/);
    assert.match(html, /SKU-1/);
    assert.match(
      visibleText(html),
      /<button[^>]*class="pp-btn pp-btn-primary"[^>]*>Confirmar selección \(1\)<\/button>/
    );
    const confirmTag = visibleText(html).match(/<button[^>]*class="pp-btn pp-btn-primary"[^>]*>/)?.[0] || '';
    assert.ok(confirmTag, 'the confirm CTA must render');
    assert.doesNotMatch(confirmTag, /disabled/, 'the confirm CTA must be enabled with one selection');
    assert.match(html, /pagination-container/);
    assert.match(html, /Página/);
    assert.match(html, /Ir a:/);
    assert.doesNotMatch(html, /stockQuantity|costPriceUSD|priceUSD/i);
    assert.strictEqual(MAX_SCOPE_PRODUCTS, 1000);
  });

  it('4. keeps the confirm CTA disabled and the formal empty copy at zero selected', () => {
    const html = renderToString(
      <ProductPickerModal
        categories={[]}
        selectedProducts={[]}
        onClose={() => {}}
        onConfirm={() => {}}
      />
    );

    assert.match(html, /Aún no ha seleccionado productos\./);
    assert.match(visibleText(html), /<button[^>]*disabled[^>]*>Confirmar selección \(0\)<\/button>/);
    assert.strictEqual((html.match(/0 \/ 1000/g) || []).length, 1);
  });

  it('5. uses the enterprise single surface, styled checkbox and flat pagination', () => {
    const cssPath = join(dirname(fileURLToPath(import.meta.url)), 'ProductPickerModal.css');
    const css = readFileSync(cssPath, 'utf8');
    const jsx = readFileSync(join(dirname(fileURLToPath(import.meta.url)), 'ProductPickerModal.jsx'), 'utf8');

    assert.match(jsx, /type="checkbox"[\s\S]{0,80}className="pp-checkbox"/);
    assert.match(jsx, /<label className=\{`pp-row\$\{checked \? ' is-selected' : ''\}`\}>/);
    assert.match(css, /\.pp-checkbox\s*\{[\s\S]*?appearance:\s*none/);
    assert.match(css, /\.pp-checkbox:checked\s*\{[\s\S]*?background-color:\s*#7C3AED/);
    assert.match(css, /\.pp-modal-shell\.modal-container\s*\{[\s\S]*?background:\s*#FFFFFF/);
    assert.match(css, /:root\[data-theme="dark"\] \.pp-modal-shell\.modal-container\s*\{[\s\S]*?background:\s*#151C2C/);
    assert.match(css, /\.pp-row:hover\s*\{[\s\S]*?background:\s*#F8FAFC/);
    assert.match(css, /\.pp-row\.is-selected\s*\{[\s\S]*?background:\s*#F5F3FF/);
    assert.match(css, /:root\[data-theme="dark"\] \.pp-row\.is-selected/);
    assert.match(css, /\.pp-modal-shell \.pagination-number-btn\.active[\s\S]*?box-shadow:\s*none/);
    assert.match(css, /\.pp-btn-primary:disabled\s*\{[\s\S]*?background:\s*#E2E8F0/);
    assert.doesNotMatch(css, /background:\s*var\(--bg-card/);
  });

  it('6. aligns toolbar and content on the same column grid and horizontal gap', () => {
    const cssPath = join(dirname(fileURLToPath(import.meta.url)), 'ProductPickerModal.css');
    const css = readFileSync(cssPath, 'utf8');

    const blockOf = (selector) => css.match(new RegExp(`${selector}\\s*\\{([\\s\\S]*?)\\}`))?.[1] || '';
    const declaredValue = (block, property) =>
      block.match(new RegExp(`${property}:\\s*([^;]+);`))?.[1].trim() || null;

    const toolbar = blockOf('\\.pp-toolbar');
    const content = blockOf('\\.pp-content');

    assert.ok(toolbar, '.pp-toolbar block must exist');
    assert.ok(content, '.pp-content block must exist');
    assert.strictEqual(
      declaredValue(toolbar, 'grid-template-columns'),
      declaredValue(content, 'grid-template-columns'),
      'filter and panel columns must share the same track template'
    );
    assert.strictEqual(
      declaredValue(toolbar, 'column-gap'),
      declaredValue(content, 'column-gap'),
      'filter and panel columns must share the same horizontal gap'
    );
    assert.strictEqual(declaredValue(toolbar, 'column-gap'), '12px');
  });
});
