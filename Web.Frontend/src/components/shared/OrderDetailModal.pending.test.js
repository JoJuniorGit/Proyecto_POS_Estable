// Detalle de Pedidos Guardados: cliente/teléfono, pagos previos y acciones centralizadas.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import OrderDetailModal from './OrderDetailModal.jsx';
import { buildPendingDetailModel } from '../../pages/PendingOrdersPage.jsx';
import { buildPendingSale } from '../../../test/pendingSaleFixture';

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};
globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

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

function saleWithContact() {
  return buildPendingSale({
    customer: { name: 'Juan Pérez', cedulaOrRif: 'V-12345678', phone: '0412-1234567' },
    payments: [
      { id: 1, paymentMethodName: 'Efectivo Bs.S', amountBsS: 500, amount: 0.59, exchangeRate: 847.44, createdAt: '2026-09-10T15:00:00Z' },
    ],
  });
}

function renderDetail(model) {
  return renderToString(
    React.createElement(OrderDetailModal, {
      isOpen: true,
      onClose: () => {},
      detail: model,
      footerActions: React.createElement(
        'div',
        null,
        React.createElement('button', { type: 'button', 'data-testid': 'pending-detail-cancel' }, 'Anular'),
        React.createElement('button', { type: 'button', 'data-testid': 'pending-detail-edit' }, 'Editar'),
        React.createElement('button', { type: 'button', 'data-testid': 'pending-detail-checkout' }, 'Cobrar')
      ),
    })
  );
}

describe('OrderDetailModal — Pedidos Guardados', () => {
  beforeEach(() => storage.clear());

  it('1. proyecta cliente, teléfono y pagos previos del pedido', () => {
    useProfile(DUAL_USD_VES);
    const model = buildPendingDetailModel(saleWithContact(), 847.44);
    const html = renderDetail(model);

    assert.match(html, /Pedido #1/);
    assert.match(html, /En espera/);
    assert.match(html, /Juan Pérez/);
    assert.match(html, /V-12345678/);
    assert.match(html, /0412-1234567/);
    assert.match(html, /Pagos \/ Abonos/);
    assert.match(html, /Efectivo Bs\.S/);
    assert.match(html, /Anular/);
    assert.match(html, /Editar/);
    assert.match(html, /Cobrar/);
    assert.match(html, /data-testid="pending-detail-checkout"/);
  });

  it('2. en Single oculta tasa y total equivalente, pero conserva el total principal', () => {
    useProfile(SINGLE_COP);
    const model = buildPendingDetailModel(saleWithContact(), 847.44);
    const html = renderDetail(model);

    assert.match(html, /Total/);
    assert.doesNotMatch(html, /Total estimado/);
    assert.doesNotMatch(html, /Tasa vigente/);
    assert.doesNotMatch(html, /Total equivalente/);
    assert.doesNotMatch(html, /\$/);
  });

  it('3. lee el enum numérico de unidad de medida y muestra Kg junto a la cantidad', () => {
    useProfile(DUAL_USD_VES);
    const sale = buildPendingSale({
      items: [{
        id: 1,
        productName: 'Harina PAN',
        quantity: 1,
        unitPrice: 15,
        unitPriceBsS: 1500,
        subtotal: 15,
        subtotalBsS: 1500,
        unitOfMeasure: 1,
      }],
    });
    const model = buildPendingDetailModel(sale, 50);

    assert.strictEqual(model.items[0].unitLabel, 'Kg');
    assert.match(renderDetail(model), /odm-qty-unit">Kg/);
  });
});
