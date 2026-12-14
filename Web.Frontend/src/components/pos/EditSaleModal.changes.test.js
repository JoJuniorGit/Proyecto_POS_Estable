// 13-edit-sale: "Guardar cambios" solo se habilita cuando la lista editada difiere de verdad
// del pedido persistido. Comparar por producto (productId + cantidad sumada) evita falsos
// negativos cuando el orden de las líneas cambia y falsos positivos por ruido de coma flotante.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import EditSaleModal, { hasEditSaleChanges } from './EditSaleModal.jsx';
import { ExchangeRateProvider } from '../../context/ExchangeRateContext';
import { AuthProvider } from '../../context/AuthContext';

globalThis.window = {};

function stripSsrComments(html) {
  return html.replace(/<!-- -->/g, '');
}

function buttonMarkup(html, label) {
  const labelIndex = html.indexOf(label);
  assert.notStrictEqual(labelIndex, -1, `No se encontró el botón "${label}" en el markup`);
  const start = html.lastIndexOf('<button', labelIndex);
  const end = html.indexOf('</button>', labelIndex);
  return html.slice(start, end + '</button>'.length);
}

const RATE = 50;

const sale = {
  id: 77,
  status: 'Pending',
  appliedRate: RATE,
  totalBsS: 215,
  totalUSD: 4.3,
  effectiveTotalUSD: 4.3,
  totalPaidUSD: 0,
  payments: [],
  items: [
    {
      id: 1,
      productId: 1,
      productName: 'Harina PAN 1kg',
      quantity: 2,
      unitPrice: 1.5,
      unitPriceBsS: 75,
      isFractional: false,
    },
    {
      id: 2,
      productId: 2,
      productName: 'Arroz Primor 1kg',
      quantity: 1,
      unitPrice: 1.3,
      unitPriceBsS: 65,
      isFractional: false,
    },
  ],
};

const identicalItems = [
  { productId: 1, quantity: 2 },
  { productId: 2, quantity: 1 },
];

function renderSale(currentSale) {
  return stripSsrComments(
    renderToString(
      <AuthProvider>
        <ExchangeRateProvider>
          <EditSaleModal
            isOpen
            onClose={() => {}}
            sale={currentSale}
            exchangeRate={RATE}
            onSuccess={() => {}}
          />
        </ExchangeRateProvider>
      </AuthProvider>
    )
  );
}

describe('EditSaleModal — cambios reales habilitan "Guardar cambios"', () => {
  it('1. Una lista idéntica no cuenta como cambio (incluye cantidad fraccionaria 0,25)', () => {
    const fractionalSale = {
      id: 78,
      appliedRate: RATE,
      totalPaidUSD: 0,
      payments: [],
      items: [
        {
          id: 3,
          productId: 3,
          productName: 'Queso Llanero',
          quantity: 0.25,
          unitPrice: 4,
          unitPriceBsS: 200,
          isFractional: true,
        },
      ],
    };

    assert.strictEqual(hasEditSaleChanges(identicalItems, sale, RATE), false);
    assert.strictEqual(
      hasEditSaleChanges([{ productId: 3, quantity: 0.25 }], fractionalSale, RATE),
      false
    );
  });

  it('2. Agregar un producto cuenta como cambio', () => {
    const withNewProduct = [...identicalItems, { productId: 99, quantity: 1 }];

    assert.strictEqual(hasEditSaleChanges(withNewProduct, sale, RATE), true);
  });

  it('3. Quitar un producto cuenta como cambio', () => {
    const withoutProduct = identicalItems.filter((item) => item.productId !== 2);

    assert.strictEqual(hasEditSaleChanges(withoutProduct, sale, RATE), true);
  });

  it('4. Cambiar una cantidad cuenta como cambio', () => {
    const changedItems = identicalItems.map((item) =>
      item.productId === 1 ? { ...item, quantity: 3 } : item
    );

    assert.strictEqual(hasEditSaleChanges(changedItems, sale, RATE), true);
  });

  it('5. SSR: una venta sin cambios renderiza "Guardar cambios" deshabilitado', () => {
    const html = renderSale(sale);

    assert.match(html, /es-footer-total/);
    assert.match(html, />Total</);
    assert.doesNotMatch(html, /Total anterior|Saldo restante/);
    assert.match(buttonMarkup(html, 'Guardar cambios'), /disabled/);
  });

  it('6. SSR: una venta sin ítems renderiza "Guardar cambios" deshabilitado', () => {
    const emptySale = { ...sale, items: [] };
    const html = renderSale(emptySale);

    assert.match(buttonMarkup(html, 'Guardar cambios'), /disabled/);
  });

  it('7. SSR: el pie muestra productos y unidades del pedido como el modal WPF', () => {
    const countedSale = {
      ...sale,
      items: [
        { ...sale.items[0], quantity: 1 },
        { ...sale.items[1], quantity: 7 },
      ],
    };

    assert.match(renderSale(countedSale), /2 productos · 8 unidades/);

    const singleItemSale = { ...sale, items: [{ ...sale.items[0], quantity: 1 }] };
    assert.match(renderSale(singleItemSale), /1 producto · 1 unidad/);
  });
});
