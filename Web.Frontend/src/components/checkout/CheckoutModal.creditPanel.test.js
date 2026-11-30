// Paridad visual del panel de crédito del checkout web con el card WPF de
// Finalizar Cobro: encabezado con cliente + "Cambiar cliente" y cuatro métricas
// (disponible, financiado, vencimiento y estado) en una sola fila.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import { CheckoutCreditPanel } from './CheckoutModal.jsx';
import { CREDIT_STATUS } from '../credit/creditLogic.js';

const profile = {
  customerId: 7,
  isActive: true,
  isCreditEnabled: true,
  creditStatus: CREDIT_STATUS.ACTIVE,
  overdueCount: 0,
  creditLimitUSD: 1000,
  currentDebtUSD: 300,
  availableCreditUSD: 30.5,
  paymentTermDays: 30,
  creditGraceDays: 0,
};

const creditView = {
  financedUSD: 0.81,
  financedBsS: 810,
  dueDate: new Date(2026, 11, 29),
  profileBlockMessage: null,
  isOverLimit: false,
  overLimitMessage: null,
  canFinalize: true,
};

const formatPrimary = (value) => `$ ${Number(value).toFixed(2)}`;
const formatSecondary = (value) => `Bs.S ${Number(value).toFixed(2)}`;

function render(overrides = {}) {
  return renderToString(
    <CheckoutCreditPanel
      customerName="DIO ni"
      creditProfile={profile}
      creditView={creditView}
      isCreditProfileLoading={false}
      isDual
      formatPrimary={formatPrimary}
      formatSecondary={formatSecondary}
      onChangeCustomer={() => {}}
      hasValidPayments={false}
      {...overrides}
    />
  ).replace(/<!-- -->/g, '');
}

describe('CheckoutModal — panel de crédito con paridad WPF', () => {
  it('1. shows the customer header and the four credit metrics in WPF order', () => {
    const html = render();

    assert.match(html, /aria-label="Crédito del cliente"/);
    assert.match(html, /DIO ni/);
    assert.match(html, /Cambiar cliente/);

    const labels = ['CRÉDITO DISPONIBLE', 'MONTO FINANCIADO', 'VENCIMIENTO', 'ESTADO CREDITICIO'];
    let previousIndex = -1;
    for (const label of labels) {
      const index = html.indexOf(label);
      assert.ok(index > previousIndex, `${label} must render after the previous metric`);
      previousIndex = index;
    }

    assert.match(html, /\$ 30\.50/);
    assert.match(html, /\$ 0\.81/);
    assert.match(html, /Bs\.S 810\.00/);
    assert.match(html, /29\/12\/2026/);
    assert.match(html, /Activo/);
    assert.match(html, /Plazo \/ gracia: 30 días \/ 0 días/);
  });

  it('2. keeps the loading note without duplicating the loading validation warning', () => {
    const loadingView = {
      ...creditView,
      profileBlockMessage: 'Consultando el perfil crediticio del cliente...',
    };
    const html = render({
      creditProfile: null,
      creditView: loadingView,
      isCreditProfileLoading: true,
    });

    assert.match(html, /Consultando perfil crediticio\.\.\./);
    assert.doesNotMatch(html, /Consultando el perfil crediticio del cliente\.\.\./);
  });

  it('3. renders the over-limit authorization warning from the credit view', () => {
    const html = render({
      creditView: {
        ...creditView,
        isOverLimit: true,
        overLimitMessage: 'El monto financiado excede el crédito disponible. Se requiere autorización.',
      },
    });

    assert.match(html, /Se requiere autorización/);
    assert.match(html, /alert-warning/);
  });

  it('4. hides the full-credit note once an initial payment exists', () => {
    assert.match(render(), /Crédito total: se financia el 100% de la venta/);
    assert.doesNotMatch(
      render({ hasValidPayments: true }),
      /Crédito total: se financia el 100% de la venta/
    );
  });
});
