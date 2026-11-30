import { describe, test } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import PendingOrderDesktopRow from './PendingOrderDesktopRow.jsx';
import { getLockInfo } from '../../utils/holdLock';
import { buildPendingSale } from '../../../test/pendingSaleFixture';

function render(overrides) {
  const sale = buildPendingSale(overrides);
  const lockInfo = getLockInfo(sale, 1);
  return renderToString(
    React.createElement(PendingOrderDesktopRow, {
      sale,
      isSelected: false,
      lockInfo,
      onViewDetail: () => {},
    })
  ).replace(/<!-- -->/g, '');
}

describe('PendingOrderDesktopRow renderToString', () => {
  test('solo expone el ojo como acción de fila', () => {
    const html = render();

    assert.match(html, /aria-label="Ver detalle del pedido"/);
    assert.match(html, /data-testid="PendingOrders_ViewDetailButton"/);
    assert.match(html, /Pedido #1/);
    assert.match(html, /Juan Pérez/);

    assert.doesNotMatch(html, /Cobrar/);
    assert.doesNotMatch(html, /Editar/);
    assert.doesNotMatch(html, /Anular/);
    assert.doesNotMatch(html, /Más opciones/);
    assert.doesNotMatch(html, /Ver productos/);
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

  test('no renderiza expansión inline ni chevrons', () => {
    const html = render();

    assert.doesNotMatch(html, /chevron/i);
    assert.doesNotMatch(html, /Historial de Abonos/);
    assert.doesNotMatch(html, /Productos del Pedido/);
    assert.doesNotMatch(html, /ppo-detail-row/);
  });
});
