import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import OrderDetailModal from '../components/shared/OrderDetailModal.jsx';

/**
 * Retiros Pendientes keeps a single list action ("Ver detalle", eye icon) and moves the
 * custody operations into the detail modal footer.
 */
const __dirname = path.dirname(fileURLToPath(import.meta.url));
const pickupsSource = fs.readFileSync(path.resolve(__dirname, './PendingPickupsPage.jsx'), 'utf-8');

describe('Retiros Pendientes — single row action and detail actions', () => {
  it('exposes only the eye detail action in the list', () => {
    assert.doesNotMatch(pickupsSource, /RowActionsMenu/, 'the row overflow menu must not exist');
    assert.match(pickupsSource, /Ver detalle/);
    assert.match(pickupsSource, /Eye size=/);
    assert.doesNotMatch(
      pickupsSource,
      /onClick=\{\(\) => handleConfirmPickupClick\(pickup\)\}/,
      'the row must not open the delivery modal directly'
    );
  });

  it('renders only the purchase date in the Pedido / Fecha cell', () => {
    const dateCell = pickupsSource.match(
      /<span className="ent-cell-meta">[\s\S]*?<\/span>/
    )?.[0] ?? '';

    assert.match(dateCell, /formatPickupDate\(pickup\.date\)/);
    assert.doesNotMatch(dateCell, /formatPickupTime\(pickup\.date\)/);
    assert.doesNotMatch(dateCell, /getCustodyAgeLabel/);
  });

  it('wires every custody action from the detail modal footer', () => {
    assert.match(pickupsSource, /footerActions=/);
    assert.match(pickupsSource, /Retiro Completo \(100%\)/);
    assert.match(pickupsSource, /Entrega Parcial/);
  });

  it('renders the footer actions passed to the detail modal', () => {
    const html = renderToString(
      React.createElement(OrderDetailModal, {
        isOpen: true,
        onClose: () => {},
        detail: {
          title: 'Factura N° 1',
          customerName: 'Cliente',
          items: [{ id: 1, productName: 'Producto', quantity: 2 }],
          primaryTotal: 10,
          localTotal: 10,
        },
        footerActions: React.createElement(
          React.Fragment,
          null,
          React.createElement('button', { type: 'button' }, 'Entrega Parcial'),
          React.createElement('button', { type: 'button' }, 'Retiro Completo (100%)')
        ),
      })
    );

    assert.match(html, /Entrega Parcial/);
    assert.match(html, /Retiro Completo \(100%\)/);
  });
});
