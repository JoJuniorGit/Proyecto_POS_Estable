// Bloqueo de cantidad en líneas con Precio Manual al editar pedidos (13-edit-sale): la fila
// muestra la cantidad fija con candado y el badge "Precio manual", el stepper desaparece, la
// eliminación sigue disponible y re-agregar el mismo SKU crea una línea nueva a catálogo.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import EditSaleModal, {
  addOrIncrementProduct,
  buildEditableItems,
  hasEditSaleChanges,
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
const MANUAL = 7;

const manualSaleItem = {
  id: 11,
  productId: 7,
  productName: 'Harina Mayorista',
  quantity: 3,
  unitPrice: MANUAL,
  unitPriceBsS: 350,
  retailUnitPrice: RETAIL,
  wholesaleUnitPrice: 8,
  minWholesaleQuantity: 6,
  hasWholesale: true,
  isCustomPrice: true,
  isFractional: false,
};

const catalogSaleItem = {
  id: 12,
  productId: 8,
  productName: 'Arroz Primor',
  quantity: 2,
  unitPrice: RETAIL,
  unitPriceBsS: RETAIL * RATE,
  retailUnitPrice: RETAIL,
  wholesaleUnitPrice: 8,
  minWholesaleQuantity: 6,
  hasWholesale: true,
  isCustomPrice: false,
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

function rowMarkup(html, productName) {
  const nameIndex = html.indexOf(productName);
  assert.notStrictEqual(nameIndex, -1, `No se encontró la fila de "${productName}"`);
  const start = html.lastIndexOf('<tr', nameIndex);
  const end = html.indexOf('</tr>', nameIndex);
  return html.slice(start, end + '</tr>'.length);
}

describe('EditSaleModal — bloqueo de cantidad por Precio Manual', () => {
  it('1. buildEditableItems conserva el id de línea y marca el precio manual', () => {
    const [manual, catalog] = buildEditableItems(buildSale([manualSaleItem, catalogSaleItem]), RATE);

    assert.strictEqual(manual.saleItemId, 11);
    assert.strictEqual(manual.isManualPrice, true);
    assert.strictEqual(catalog.isManualPrice, false);
  });

  it('2. SSR: la fila manual muestra candado, badge y no renderiza el stepper', () => {
    const html = renderSale(buildSale([manualSaleItem, catalogSaleItem]));
    const manualRow = rowMarkup(html, 'Harina Mayorista');

    assert.match(manualRow, /Precio manual/);
    assert.match(manualRow, /es-qty-locked/);
    assert.match(manualRow, /Cantidad bloqueada por precio manual autorizado/);
    assert.doesNotMatch(manualRow, /qty-controls/);
    assert.doesNotMatch(manualRow, /qty-btn/);
    // El botón de eliminar la fila sigue activo.
    assert.match(manualRow, /delete-btn/);
    assert.match(manualRow, /title="Eliminar producto"/);
  });

  it('3. SSR: una fila a catálogo conserva el stepper y no muestra el bloqueo', () => {
    const html = renderSale(buildSale([manualSaleItem, catalogSaleItem]));
    const catalogRow = rowMarkup(html, 'Arroz Primor');

    assert.doesNotMatch(catalogRow, /es-qty-locked/);
    assert.doesNotMatch(catalogRow, /Precio manual/);
    assert.match(catalogRow, /qty-controls/);
  });

  it('4. Cambiar la cantidad de una línea manual no muta la lista (defensa de UI)', () => {
    const items = buildEditableItems(buildSale([manualSaleItem]), RATE);
    const result = updateItemQuantity(items, 0, 9, RATE);

    assert.strictEqual(result[0].quantity, 3);
    assert.strictEqual(result[0].unitPrice, MANUAL);
  });

  it('5. Re-agregar el mismo SKU sobre una línea manual crea una línea nueva a catálogo', () => {
    const items = buildEditableItems(buildSale([manualSaleItem]), RATE);
    const result = addOrIncrementProduct(items, {
      id: 7,
      name: 'Harina Mayorista',
      priceRetailUSD: RETAIL,
      priceWholesaleUSD: 8,
      minWholesaleQuantity: 6,
      hasWholesale: true,
    }, RATE, false);

    assert.strictEqual(result.length, 2);
    assert.strictEqual(result[0].saleItemId, 11);
    assert.strictEqual(result[0].quantity, 3);
    assert.strictEqual(result[0].unitPrice, MANUAL);
    assert.strictEqual(result[1].saleItemId, 0);
    assert.strictEqual(result[1].isManualPrice, false);
    assert.strictEqual(result[1].unitPrice, RETAIL);
  });

  it('6. Re-agregar el mismo SKU sobre una línea de catálogo sí incrementa la cantidad', () => {
    const items = buildEditableItems(buildSale([catalogSaleItem]), RATE);
    const result = addOrIncrementProduct(items, {
      id: 8,
      name: 'Arroz Primor',
      priceRetailUSD: RETAIL,
      priceWholesaleUSD: 8,
      minWholesaleQuantity: 6,
      hasWholesale: true,
    }, RATE, false);

    assert.strictEqual(result.length, 1);
    assert.strictEqual(result[0].quantity, 3);
  });

  it('7. "Guardar cambios" detecta la eliminación de la línea manual aunque el SKU vuelva a catálogo', () => {
    const sale = buildSale([manualSaleItem]);
    const original = buildEditableItems(sale, RATE);
    assert.strictEqual(hasEditSaleChanges(original, sale, RATE), false);

    const replacedByCatalog = [{ ...original[0], saleItemId: 0, isManualPrice: false, isCustomPrice: false, unitPrice: RETAIL }];
    assert.strictEqual(replacedByCatalog[0].quantity, 3);
    assert.strictEqual(hasEditSaleChanges(replacedByCatalog, sale, RATE), true);

    // Conservar la manual y agregar la línea a catálogo también es un cambio real.
    const both = addOrIncrementProduct(original, {
      id: 7,
      name: 'Harina Mayorista',
      priceRetailUSD: RETAIL,
      priceWholesaleUSD: 8,
      minWholesaleQuantity: 6,
      hasWholesale: true,
    }, RATE, false);
    assert.strictEqual(hasEditSaleChanges(both, sale, RATE), true);
  });
});
