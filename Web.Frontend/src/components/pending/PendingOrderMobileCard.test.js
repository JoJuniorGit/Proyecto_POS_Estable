import { describe, test } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import PendingOrderMobileCard from './PendingOrderMobileCard.jsx';
import { getLockInfo } from '../../utils/holdLock';
import { buildPendingSale } from '../../../test/pendingSaleFixture';

function render(overrides) {
  const sale = buildPendingSale(overrides);
  const lockInfo = getLockInfo(sale, 1);
  return renderToString(
    React.createElement(PendingOrderMobileCard, {
      sale,
      lockInfo,
      exchangeRate: 847.44,
      onViewDetail: () => {},
    })
  ).replace(/<!-- -->/g, '');
}

describe('PendingOrderMobileCard renderToString', () => {
  test('solo expone el ojo como acción de la tarjeta', () => {
    const html = render();

    assert.match(html, /aria-label="Ver detalle del pedido"/);
    assert.match(html, /data-testid="PendingOrders_ViewDetailButton"/);
    assert.match(html, /Pedido #1/);
    assert.match(html, /Juan Pérez/);

    assert.doesNotMatch(html, /Cobrar/);
    assert.doesNotMatch(html, /Editar/);
    assert.doesNotMatch(html, /Más opciones/);
    assert.doesNotMatch(html, /Ver detalle \(/);
  });

  test('muestra el badge de bloqueo sin deshabilitar la consulta por ojo', () => {
    const html = render({
      claimedByUserId: 99,
      claimedByUserName: 'María Pérez',
      claimAction: 'Checkout',
    });

    assert.match(html, /Bloqueado por María Pérez/);
    assert.match(html, /aria-label="Ver detalle del pedido"/);
    assert.doesNotMatch(html, /disabled/);
  });

  test('no renderiza detalle inline ni acciones de caja', () => {
    const html = render();

    assert.doesNotMatch(html, /Productos del Pedido/);
    assert.doesNotMatch(html, /Historial de Abonos/);
    assert.doesNotMatch(html, /ppo-mobile-detail/);
  });
});
