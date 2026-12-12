// Cierre de la brecha de precio preferencial al mayor en la edición de pedidos: la fila
// recalcula en vivo con la MISMA regla del backend (Mayor solo con pedido al mayor, producto
// con Mayor y cantidad >= mínimo) y avisa cuando la línea vuelve a Detal.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import EditSaleModal, {
  computeEditSaleSummary,
  resolveLinePrice,
  showsRetailFallback,
  updateItemQuantity,
} from './EditSaleModal.jsx';
import { ExchangeRateProvider } from '../../context/ExchangeRateContext';
import { AuthProvider } from '../../context/AuthContext';

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};
globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

const RATE = 50;
const RETAIL = 10;
const WHOLESALE = 8;
const MIN_WHOLESALE = 6;

function wholesaleLine(overrides = {}) {
  return {
    productId: 7,
    productName: 'Harina Mayorista',
    quantity: 6,
    unitPrice: WHOLESALE,
    unitPriceBsS: WHOLESALE * RATE,
    retailUnitPrice: RETAIL,
    wholesaleUnitPrice: WHOLESALE,
    minWholesaleQuantity: MIN_WHOLESALE,
    hasWholesale: true,
    isCustomPrice: false,
    isWholesaleSale: true,
    isFractional: false,
    unitOfMeasure: 'Und',
    ...overrides,
  };
}

function wholesaleSale(items) {
  return {
    id: 90,
    status: 'OnHold',
    priceListType: 'Wholesale',
    appliedRate: RATE,
    totalUSD: 48,
    totalBsS: 2400,
    effectiveTotalUSD: 48,
    totalPaidUSD: 0,
    payments: [],
    items: items.map((item, index) => ({
      id: index + 1,
      productId: item.productId,
      productName: item.productName,
      quantity: item.quantity,
      unitPrice: item.unitPrice,
      unitPriceBsS: item.unitPriceBsS,
      retailUnitPrice: item.retailUnitPrice,
      wholesaleUnitPrice: item.wholesaleUnitPrice,
      minWholesaleQuantity: item.minWholesaleQuantity,
      hasWholesale: item.hasWholesale,
      isCustomPrice: item.isCustomPrice,
      isFractional: false,
    })),
  };
}

function renderSale(sale) {
  return renderToString(
    React.createElement(
      AuthProvider,
      null,
      React.createElement(
        ExchangeRateProvider,
        null,
        React.createElement(EditSaleModal, {
          isOpen: true,
          onClose: () => {},
          sale,
          exchangeRate: RATE,
          onSuccess: () => {},
        })
      )
    )
  ).replace(/<!-- -->/g, '');
}

describe('EditSaleModal — recálculo en vivo de la tarifa al mayor', () => {
  it('1. Bajar del mínimo revierte el precio unitario a Detal y actualiza subtotal y Total', () => {
    const items = updateItemQuantity([wholesaleLine()], 0, 2, RATE);
    const item = items[0];

    assert.strictEqual(resolveLinePrice(item).priceSource, 'Retail');
    assert.strictEqual(item.unitPrice, RETAIL);
    assert.strictEqual(item.unitPriceBsS, RETAIL * RATE);
    assert.strictEqual(item.subtotal, RETAIL * 2);
    assert.strictEqual(item.subtotalBsS, RETAIL * 2 * RATE);
    assert.strictEqual(showsRetailFallback(item), true);

    const summary = computeEditSaleSummary({ items, sale: wholesaleSale([item]), exchangeRate: RATE });
    assert.strictEqual(summary.newTotalUSD, RETAIL * 2);
    assert.strictEqual(summary.newTotalBsS, RETAIL * 2 * RATE);
  });

  it('2. Volver al mínimo reaplica Mayor y retira el indicador', () => {
    const items = updateItemQuantity([wholesaleLine({ quantity: 2, unitPrice: RETAIL, unitPriceBsS: RETAIL * RATE })], 0, MIN_WHOLESALE, RATE);
    const item = items[0];

    assert.strictEqual(resolveLinePrice(item).priceSource, 'Wholesale');
    assert.strictEqual(item.unitPrice, WHOLESALE);
    assert.strictEqual(item.unitPriceBsS, WHOLESALE * RATE);
    assert.strictEqual(item.subtotal, WHOLESALE * MIN_WHOLESALE);
    assert.strictEqual(showsRetailFallback(item), false);

    const summary = computeEditSaleSummary({ items, sale: wholesaleSale([item]), exchangeRate: RATE });
    assert.strictEqual(summary.newTotalUSD, WHOLESALE * MIN_WHOLESALE);
    assert.strictEqual(summary.newTotalBsS, WHOLESALE * MIN_WHOLESALE * RATE);
  });

  it('3. Una línea con precio manual ignora el cambio de cantidad (cantidad bloqueada)', () => {
    const manual = wholesaleLine({ quantity: 6, unitPrice: 7, unitPriceBsS: 7 * RATE, isCustomPrice: true, isManualPrice: true });
    const result = updateItemQuantity([manual], 0, 2, RATE);

    assert.strictEqual(result[0], manual);
    assert.strictEqual(result[0].quantity, 6);
    assert.strictEqual(result[0].unitPrice, 7);
    assert.strictEqual(showsRetailFallback(result[0]), false);
  });

  it('4. Sin referencias de catálogo (payload previo) la línea conserva su precio', () => {
    const legacy = wholesaleLine({
      retailUnitPrice: 0,
      wholesaleUnitPrice: 0,
      minWholesaleQuantity: 0,
      hasWholesale: false,
      quantity: 6,
      unitPrice: 9,
      unitPriceBsS: 9 * RATE,
    });
    const items = updateItemQuantity([legacy], 0, 2, RATE);

    assert.strictEqual(items[0].unitPrice, 9);
    assert.strictEqual(items[0].subtotal, 18);
  });

  it('5. SSR: la fila bajo el mínimo muestra "Aplicó Detal · mín. mayor: 6"', () => {
    const html = renderSale(wholesaleSale([wholesaleLine({ quantity: 2, unitPrice: RETAIL, unitPriceBsS: RETAIL * RATE })]));

    assert.match(html, /es-price-source/);
    assert.match(html, /Aplicó Detal · mín\. mayor: 6/);
  });

  it('6. SSR: una línea que alcanza el mínimo no muestra el indicador', () => {
    const html = renderSale(wholesaleSale([wholesaleLine()]));

    assert.doesNotMatch(html, /es-price-source/);
    assert.doesNotMatch(html, /Aplicó Detal/);
  });

  it('7. SSR: un pedido Detal nunca muestra el indicador aunque el producto tenga Mayor', () => {
    const sale = { ...wholesaleSale([wholesaleLine({ quantity: 2 })]), priceListType: 'Retail' };
    const html = renderSale(sale);

    assert.doesNotMatch(html, /Aplicó Detal/);
  });
});
