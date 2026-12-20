import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import PaymentForm from './PaymentForm.jsx';

describe('PaymentForm — 20-payment limit per order', () => {
  it('disables Agregar pago and renders inline notice when limit is reached', () => {
    const html = renderToString(
      React.createElement(PaymentForm, {
        methods: [{ id: 1, name: 'Efectivo Bs.S', isCash: true, currency: 'VES' }],
        remainingBsS: 100,
        remainingUsd: 2,
        exchangeRate: 50,
        onAddPayment: () => {},
        paymentLimitReached: true,
        paymentLimitNotice: 'Este pedido alcanzó el límite máximo de 20 pagos registrados.',
      })
    );

    assert.match(html, /data-testid="pf-payment-limit-notice"/);
    assert.match(html, /Este pedido alcanzó el límite máximo de 20 pagos registrados\./);
    assert.match(html, /<button[^>]*class="pf-add-btn"[^>]*disabled[^>]*>/);
  });
});
