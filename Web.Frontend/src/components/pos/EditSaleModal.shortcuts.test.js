// Paridad de atajos del modal de edición (13-edit-sale): F2/F4/F8, ↑/↓, +/− y Supr sin
// secuestrar el texto editable ni filtrar eventos al POS de fondo. El runner no tiene DOM:
// el contrato se prueba con el resolver puro y el markup SSR.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import EditSaleModal, {
  findActiveIndexForProduct,
  nextActiveIndexAfterRemoval,
  resolveEditSaleShortcut,
  resolveItemStep,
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
const catalogItem = {
  id: 21,
  productId: 5,
  productName: 'Arroz Primor',
  quantity: 1,
  unitPrice: 10,
  unitPriceBsS: 500,
  retailUnitPrice: 10,
  isCustomPrice: false,
  isFractional: false,
};
const manualItem = {
  id: 22,
  productId: 7,
  productName: 'Harina Manual',
  quantity: 3,
  unitPrice: 7,
  unitPriceBsS: 350,
  retailUnitPrice: 10,
  isCustomPrice: true,
  isFractional: false,
};

function buildSale(items = [catalogItem, manualItem]) {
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

function renderSale() {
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
          sale: buildSale(),
          exchangeRate: RATE,
          onSuccess: () => {},
        })
      )
    )
  ).replace(/<!-- -->/g, '');
}

function resolve(state = {}) {
  return resolveEditSaleShortcut({
    key: '',
    itemCount: 2,
    activeIndex: 0,
    canSave: true,
    ...state,
  });
}

describe('EditSaleModal — atajos de teclado', () => {
  it('1. F2 enfoca/selects el buscador y se consume siempre', () => {
    const shortcut = resolve({ key: 'F2', isEditableTarget: true });

    assert.strictEqual(shortcut.action, 'focusSearch');
    assert.strictEqual(shortcut.preventDefault, true);
    assert.strictEqual(shortcut.stopPropagation, true);
  });

  it('2. F4 guarda solo con cambios válidos y nunca deja pasar la tecla', () => {
    assert.strictEqual(resolve({ key: 'F4', canSave: true }).action, 'save');

    const disabled = resolve({ key: 'F4', canSave: false });
    assert.strictEqual(disabled.action, null);
    assert.strictEqual(disabled.preventDefault, true);
    assert.strictEqual(disabled.stopPropagation, true);
  });

  it('3. F8 cancela (también al escribir) y corta la propagación al POS', () => {
    const shortcut = resolve({ key: 'F8', isEditableTarget: true });

    assert.strictEqual(shortcut.action, 'cancel');
    assert.strictEqual(shortcut.stopPropagation, true);
  });

  it('4. Supr/+/- no tocan las filas mientras se escribe en el buscador o un input', () => {
    for (const key of ['Delete', 'Del', '+', 'Add', '-', 'Subtract']) {
      assert.strictEqual(resolve({ key, isEditableTarget: true }), null, key);
    }
  });

  it('5. + y - ajustan la fila activa y respetan el bloqueo por Precio Manual', () => {
    assert.strictEqual(resolve({ key: '+' }).action, 'increaseQuantity');
    assert.strictEqual(resolve({ key: 'Add' }).action, 'increaseQuantity');
    assert.strictEqual(resolve({ key: '-', code: 'NumpadSubtract' }).action, 'decreaseQuantity');

    const lockedPlus = resolve({ key: '+', isQuantityLocked: true });
    const lockedMinus = resolve({ key: '-', isQuantityLocked: true });
    assert.strictEqual(lockedPlus.action, null);
    assert.strictEqual(lockedMinus.action, null);
    assert.strictEqual(lockedPlus.preventDefault, true);
  });

  it('6. updateItemQuantity ignora una línea con Precio Manual', () => {
    const items = [catalogItem, manualItem];

    const updated = updateItemQuantity(items, 1, 99, RATE);

    assert.strictEqual(updated[1].quantity, 3);
    assert.strictEqual(updated[1].unitPrice, 7);
  });

  it('7. Supr elimina la fila activa y reajusta la selección a la adyacente', () => {
    assert.strictEqual(resolve({ key: 'Delete' }).action, 'removeItem');
    assert.strictEqual(nextActiveIndexAfterRemoval(2, 2), 1);
    assert.strictEqual(nextActiveIndexAfterRemoval(0, 2), 0);
    assert.strictEqual(nextActiveIndexAfterRemoval(0, 0), -1);
  });

  it('8. ↑/↓ navegan solo con el desplegable cerrado', () => {
    const down = resolve({ key: 'ArrowDown', isDropdownOpen: false });
    const up = resolve({ key: 'ArrowUp', isDropdownOpen: false });

    assert.strictEqual(down.action, 'moveSelection');
    assert.strictEqual(down.delta, 1);
    assert.strictEqual(up.delta, -1);
    assert.strictEqual(resolve({ key: 'ArrowDown', isDropdownOpen: true }), null);
  });

  it('9. El paso es el mismo del stepper y la fila activa sigue al producto agregado', () => {
    assert.strictEqual(resolveItemStep({ isFractional: false }), 1);
    assert.strictEqual(resolveItemStep({ unitOfMeasure: 'Oz', isFractional: true }), 1);
    assert.strictEqual(resolveItemStep({ unitOfMeasure: 'Und', isFractional: true }), 1);
    assert.strictEqual(resolveItemStep({ unitOfMeasure: 'Kg', isFractional: true }), 0.1);
    assert.strictEqual(resolveItemStep({ unitOfMeasure: 'Lt', isFractional: true }), 0.1);
    assert.strictEqual(resolveItemStep({ unitOfMeasure: 'Ml', isFractional: true }), 100);
    assert.strictEqual(resolveItemStep({ unitOfMeasure: 'Grs' }), 100);
    assert.strictEqual(resolveItemStep({ unitOfMeasure: 'Lb' }), 0.25);

    const appended = [{ productId: 1 }, { productId: 2 }];
    assert.strictEqual(findActiveIndexForProduct(appended, 2, 1), 1);

    const incremented = [{ productId: 1 }, { productId: 2 }];
    assert.strictEqual(findActiveIndexForProduct(incremented, 1, 2), 0);
  });

  it('10. SSR: hints compactos y primera fila activa sin romper la tabla', () => {
    const html = renderSale();

    assert.match(html, /Buscar producto por nombre o código \(F2\)/);
    assert.match(html, /Cancelar \(F8\)/);
    assert.match(html, /Guardar cambios \(F4\)/);
    assert.match(html, /↑\/↓ · \+\/− · Supr/);
    assert.match(html, /cart-row selected/);
    assert.match(html, /aria-selected="true"/);
    assert.match(html, /<thead/);
  });
});
