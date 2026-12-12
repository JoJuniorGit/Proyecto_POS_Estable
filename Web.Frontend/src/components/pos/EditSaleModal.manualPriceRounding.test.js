// Edición de pedidos guardados: las líneas con Precio Manual NO pasan por el helper de redondeo
// de efectivo (enteros/psicológicos). Se respeta el valor exacto USD × tasa a 2dp, desde la
// vista previa hasta el guardado; las líneas Detal/Mayor conservan su snapshot redondeado.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import EditSaleModal, {
  buildEditableItems,
  computeEditSaleSummary,
  resolveEditUnitPriceBsS,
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

const RATE = 939.56;

// La línea manual trae el Bs.S que dejó el helper de enteros (940) y la regla activa: el modal
// debe ignorarlos y proyectar 1,00 × 939,56 = 939,56 exactos.
const manualItem = {
  id: 10,
  productId: 7,
  productName: 'Harina Manual',
  quantity: 5,
  unitPrice: 1,
  unitPriceBsS: 940,
  retailUnitPrice: 1,
  isCustomPrice: true,
  roundingRuleCashBs: 'VesCashFriendlyInteger',
  isFractional: false,
};

// Línea de catálogo: conserva la regla configurada (2,00 × 939,56 = 1.879,12 → entero 1.880).
const catalogItem = {
  id: 11,
  productId: 8,
  productName: 'Arroz Detal',
  quantity: 1,
  unitPrice: 2,
  unitPriceBsS: 1880,
  retailUnitPrice: 2,
  isCustomPrice: false,
  roundingRuleCashBs: 'VesCashFriendlyInteger',
  isFractional: false,
};

function buildSale(items) {
  return {
    id: 90,
    status: 'OnHold',
    priceListType: 'Retail',
    appliedRate: RATE,
    totalUSD: items.reduce((acc, i) => acc + i.quantity * i.unitPrice, 0),
    totalBsS: items.reduce((acc, i) => acc + i.quantity * i.unitPriceBsS, 0),
    effectiveTotalUSD: 0,
    totalPaidUSD: 0,
    payments: [],
    items,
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

describe('EditSaleModal — Precio Manual sin helper de redondeo', () => {
  it('1. resolveEditUnitPriceBsS ignora el snapshot entero (940) y usa USD × tasa exacto', () => {
    const unitBsS = resolveEditUnitPriceBsS({ ...manualItem, isManualPrice: true }, RATE);

    assert.strictEqual(unitBsS, 939.56);
    assert.notStrictEqual(unitBsS, 940);
  });

  it('2. Línea manual $1,00 × 5 a 939,56: P.UNIT 939,56 y SUBTOTAL 4.697,80', () => {
    const [item] = buildEditableItems(buildSale([manualItem]), RATE);

    assert.strictEqual(item.unitPriceBsS, 939.56);
    assert.strictEqual(item.subtotalBsS, 4697.8);

    const summary = computeEditSaleSummary({ items: [item], sale: buildSale([manualItem]), exchangeRate: RATE });
    assert.strictEqual(summary.newTotalBsS, 4697.8);
    assert.strictEqual(summary.newTotalEffectiveUsd, 5);
    assert.notStrictEqual(summary.newTotalBsS, 4700);
  });

  it('3. Pedido mixto: solo la línea de catálogo pasa por el helper de enteros', () => {
    const [manual, catalog] = buildEditableItems(buildSale([manualItem, catalogItem]), RATE);

    assert.strictEqual(manual.unitPriceBsS, 939.56);
    assert.strictEqual(manual.subtotalBsS, 4697.8);

    // 2,00 × 939,56 = 1.879,12 con regla de enteros (nunca hacia abajo) → 1.880.
    assert.strictEqual(catalog.unitPriceBsS, 1880);
    assert.strictEqual(catalog.subtotalBsS, 1880);

    const summary = computeEditSaleSummary({
      items: [manual, catalog],
      sale: buildSale([manualItem, catalogItem]),
      exchangeRate: RATE,
    });
    assert.strictEqual(summary.newTotalBsS, 6577.8);
  });

  it('4. SSR: la fila manual muestra 939,56 y 4.697,80, nunca 940 ni 4.700', () => {
    const html = renderSale(buildSale([manualItem]));

    assert.match(html, /939,56/);
    assert.match(html, /4\.697,80/);
    assert.doesNotMatch(html, /940,00/);
    assert.doesNotMatch(html, /4\.700,00/);
  });

  it('5. Una línea de catálogo sin snapshot conserva el techo canónico', () => {
    const item = { ...catalogItem, unitPriceBsS: 0, unitPrice: 1, retailUnitPrice: 1, quantity: 1 };
    const [built] = buildEditableItems(buildSale([item]), RATE);

    // 1,00 × 939,56 = 939,56 con techo canónico (sin regla cash en el payload del modal).
    assert.strictEqual(built.unitPriceBsS, 939.56);
  });
});
