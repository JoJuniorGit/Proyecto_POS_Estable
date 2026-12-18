// Detalle de Pedidos Guardados: cliente/teléfono, pagos previos y acciones centralizadas.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import OrderDetailModal from './OrderDetailModal.jsx';
import { buildPendingDetailModel } from '../../pages/PendingOrdersPage.jsx';
import { buildPendingSale } from '../../../test/pendingSaleFixture';
import { orderDetail } from '../../dev/modalGalleryFixtures.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const orderDetailCss = fs.readFileSync(path.resolve(__dirname, 'OrderDetailModal.css'), 'utf-8');

function stripSsrComments(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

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
    assert.doesNotMatch(html, /Tasa vigente|Tasa aplicada/);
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

describe('OrderDetailModal — 12 order-detail (S2)', () => {
  beforeEach(() => storage.clear());

  function renderFixture() {
    return renderToString(
      React.createElement(OrderDetailModal, {
        isOpen: true,
        onClose: () => {},
        detail: orderDetail,
      })
    );
  }

  it('1. renders the visible left-aligned title, document pill and status pill', () => {
    useProfile(DUAL_USD_VES);
    const html = stripSsrComments(renderFixture());

    assert.match(html, /<h2 class="odm-title">Detalle de pedido<\/h2>/);
    assert.match(html, /<span class="odm-document-pill">F-00279<\/span>/);
    assert.match(html, /<span class="odm-status-pill is-warning">Parcial<\/span>/);
    assert.match(orderDetailCss, /\.odm-title\s*\{[\s\S]*?text-align:\s*left/);
    assert.match(orderDetailCss, /\.odm-document-pill\s*\{[\s\S]*?font-variant-numeric:\s*tabular-nums/);
  });

  it('2. renders the exact CLIENTE and CAJERO micro-labels', () => {
    useProfile(DUAL_USD_VES);
    const html = renderFixture();

    assert.match(html, /<span class="odm-context-label">CLIENTE<\/span>/);
    assert.match(html, /<span class="odm-context-label">CAJERO<\/span>/);
    assert.match(html, /María Rodríguez/);
    assert.match(html, /Administrador/);
  });

  it('3. renders real non-zero unit prices, subtotals, equivalents and totals from the fixture', () => {
    useProfile(DUAL_USD_VES);
    const html = stripSsrComments(renderFixture());

    assert.match(html, /Bs\.S 75,00/);
    assert.match(html, /Bs\.S 150,00/);
    assert.match(html, /Bs\.S 65,00/);
    assert.doesNotMatch(html, /Tasa aplicada|Tasa vigente/);
    assert.doesNotMatch(html, /Total equivalente/);

    const totalRow = html.slice(html.indexOf('odm-total-row'), html.indexOf('odm-footer-actions'));
    assert.match(totalRow, /odm-total-secondary[^>]*>\$ 10,00/);
    assert.match(totalRow, /Bs\.S 500,00/);

    assert.match(html, /Total Factura/);
    assert.doesNotMatch(html, />0,00</, 'las celdas no deben renderizar 0,00');
    assert.doesNotMatch(html, /Bs\.S 0,00/, 'P. UNIT./SUBTOTAL no deben renderizar 0,00');
    assert.doesNotMatch(html, /\$ 0,00/, 'los totales no deben renderizar 0,00');
  });

  it('4. renders the `Esc para cerrar` hint and the right-aligned Cerrar footer', () => {
    useProfile(DUAL_USD_VES);
    const html = stripSsrComments(renderFixture());
    const hintIndex = html.indexOf('odm-footer-hint');
    const actionGroupIndex = html.indexOf('odm-footer-action-group');

    assert.match(html, /<span class="odm-footer-hint">Esc para cerrar<\/span>/);
    assert.match(html, /class="ent-btn ent-btn-secondary"[^>]*>Cerrar<\/button>/);
    assert.ok(hintIndex !== -1 && actionGroupIndex !== -1 && hintIndex < actionGroupIndex);
    assert.match(orderDetailCss, /\.odm-footer-actions\s*\{[\s\S]*?justify-content:\s*space-between/);
    assert.match(orderDetailCss, /\.odm-footer-action-group\s*\{[\s\S]*?margin-left:\s*auto/);
  });

  it('5. keeps a single edge-to-edge surface: header border-bottom and footer border-top', () => {
    useProfile(DUAL_USD_VES);
    const html = renderFixture();

    assert.match(html, /class="modal-container card odm-modal"/);
    assert.match(orderDetailCss, /\.odm-modal \.modal-body\s*\{[\s\S]*?padding:\s*0/);
    assert.match(orderDetailCss, /\.odm-header\s*\{[\s\S]*?border-bottom:\s*1px solid/);
    assert.match(orderDetailCss, /\.odm-footer\s*\{[\s\S]*?border-top:\s*1px solid/);
  });

  it('6. el cuerpo no comprime la tabla: conserva la altura de sus hijos y scrollea', () => {
    assert.match(orderDetailCss, /\.odm-body\s*>\s*\*\s*\{[^}]*?flex-shrink:\s*0/);
    assert.match(orderDetailCss, /\.odm-body\s*\{[\s\S]*?overflow-y:\s*auto/);
  });

  it('7. muestra Ajuste de redondeo y Pago final solo cuando el ajuste es distinto de cero', () => {
    useProfile(DUAL_USD_VES);
    const detail = {
      title: 'Factura N° 000315',
      items: [],
      payments: [],
      salesReturns: [],
      customerName: 'Consumidor Final',
      operatorName: 'Cajero Test',
      statusLabel: 'Completada',
      statusTone: 'success',
      localTotal: 763,
      primaryTotal: 0.8117,
      primaryTotalLabel: 'Total Factura',
      roundingAdjustment: -6,
      hasRoundingAdjustment: true,
      roundingAdjustmentLabel: 'Ajuste de redondeo',
      finalPaidAmountBsS: 757,
      finalPaidAmountLabel: 'Pago final',
    };

    const html = stripSsrComments(renderDetail(detail));
    assert.match(html, /data-testid="order-detail-rounding-summary"/);
    assert.match(html, /Ajuste de redondeo/);
    assert.match(html, /Pago final/);
    assert.match(html, /-Bs\.S 6,00/);
    assert.match(html, /Bs\.S 757,00/);

    const without = stripSsrComments(renderDetail({
      ...detail,
      roundingAdjustment: 0,
      hasRoundingAdjustment: false,
    }));
    assert.doesNotMatch(without, /order-detail-rounding-summary/);
    assert.doesNotMatch(without, /Ajuste de redondeo/);

    const credit = stripSsrComments(renderDetail({
      ...detail,
      isCredit: true,
      creditBadgeLabel: 'Crédito',
    }));
    assert.doesNotMatch(credit, /order-detail-rounding-summary/);
    assert.doesNotMatch(credit, /Ajuste de redondeo/);
  });
});
