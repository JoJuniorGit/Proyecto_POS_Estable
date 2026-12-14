// Regresión de presentación del modal de edición: las sugerencias de búsqueda y las columnas
// P. UNIT./SUBTOTAL muestran únicamente el monto local; el TOTAL general conserva el
// equivalente USD solo en modo Dual.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import EditSaleModal from './EditSaleModal.jsx';
import SuggestionList from './SuggestionList.jsx';
import { MONETARY_PROFILE_STORAGE_KEY } from '../../context/MonetaryProfileContext';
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

const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

const SINGLE_VES = {
  mode: 'Single',
  primaryCurrencyCode: 'VES',
  primaryCurrencySymbol: 'Bs.S',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

const sale = {
  id: 90,
  status: 'OnHold',
  priceListType: 'Retail',
  appliedRate: RATE,
  totalUSD: 4,
  totalBsS: 200,
  effectiveTotalUSD: 0,
  totalPaidUSD: 0,
  payments: [],
  items: [
    {
      id: 1,
      productId: 5,
      productName: 'Harina PAN 1Kg',
      quantity: 2,
      unitPrice: 2,
      unitPriceBsS: 100,
      retailUnitPrice: 2,
      isFractional: false,
    },
  ],
};

function setProfile(profile) {
  storage.set(MONETARY_PROFILE_STORAGE_KEY, JSON.stringify(profile));
}

function renderModal() {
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

describe('EditSaleModal — montos por moneda', () => {
  it('1. Dual: P. UNIT. y SUBTOTAL muestran solo Bs.S y el TOTAL conserva el USD', () => {
    setProfile(DUAL_USD_VES);
    const html = renderModal();
    const row = rowMarkup(html, 'Harina PAN');

    assert.doesNotMatch(row, /\$|USD/, 'la fila no debe mostrar el equivalente USD');
    assert.match(row, /100,00/, 'P. UNIT. debe mostrar 100,00 en Bs.S');
    assert.match(row, /200,00/, 'SUBTOTAL debe mostrar 200,00 en Bs.S');
    assert.match(html, /es-footer-total-secondary/);
    assert.match(html, /\(\$ 4,00\)/, 'el TOTAL general conserva el equivalente USD');
  });

  it('2. Single: el TOTAL general oculta el equivalente USD', () => {
    setProfile(SINGLE_VES);
    const html = renderModal();

    assert.doesNotMatch(html, /es-footer-total-secondary/);
    assert.match(html, /Bs\.S 200,00/);
  });

  it('3. Dual: el desplegable de búsqueda muestra solo el precio local', () => {
    setProfile(DUAL_USD_VES);
    const html = renderToString(
      React.createElement(SuggestionList, {
        suggestions: [
          {
            id: 5,
            name: 'Harina PAN 1Kg',
            sku: 'PAN-1',
            priceUSD: 2,
            priceBsS: 100,
            effectivePriceBsS: 100,
            availableQuantity: 12,
          },
        ],
        isLoading: false,
        onSelectSuggestion: () => {},
        exchangeRate: RATE,
      })
    ).replace(/<!-- -->/g, '');

    assert.match(html, /price-currency-symbol">Bs\.S <\/span>100,00/);
    assert.doesNotMatch(html, /\$|USD/, 'la sugerencia no debe mostrar el precio USD');
  });
});
