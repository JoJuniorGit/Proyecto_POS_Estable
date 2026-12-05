import { describe, it } from 'node:test';
import assert from 'node:assert';
import React from 'react';
import { renderToString } from 'react-dom/server';
import {
  AUTHORIZATION_ACTION_LABELS,
  AUTHORIZATION_NOTIFICATION_STRINGS,
  AuthorizationNotificationModal,
  AuthorizationNotificationNotice,
  MAX_OWN_RESOLVED_IDS,
  applyAuthorizationExpiredEvent,
  applyAuthorizationResolvedEvent,
  applyResolveAuthorizationOutcome,
  buildAlreadyResolvedMessage,
  buildAuthorizationDetail,
  buildAuthorizationNotificationMessage,
  enqueueAuthorizationNotification,
  pruneOwnResolvedIds,
  removeAuthorizationNotification,
} from './AuthorizationNotifications.jsx';

const EXPIRES_AT = '2026-10-08T12:00:30.000Z';

const DUAL_USD_COP = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'COP',
  secondaryCurrencySymbol: 'COP',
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

const REQUEST_A = {
  requestId: 1,
  actionType: 'ManualPriceOverride',
  saleId: 445,
  requestedByName: 'Cajero 01',
  terminal: 'Caja-01',
  context: {
    productId: 5,
    productName: 'Café molido',
    quantity: 2,
    customUnitPriceUsd: 1.5,
    customUnitPriceLocal: 55.5,
  },
  createdAt: '2026-10-08T11:59:30.000Z',
  expiresAt: EXPIRES_AT,
};

const REQUEST_B = { ...REQUEST_A, requestId: 2, saleId: 446, requestedByName: 'Cajero 02' };
const REQUEST_C = { ...REQUEST_A, requestId: 3, saleId: 447, requestedByName: 'Cajero 03' };

function buildQueue() {
  let queue = [];
  for (const request of [REQUEST_A, REQUEST_B, REQUEST_C]) {
    queue = enqueueAuthorizationNotification(queue, request);
  }
  return queue;
}

describe('AuthorizationNotifications message builders', () => {
  it('1. builds the enriched D7 message with cashier, action, sale and context detail', () => {
    assert.strictEqual(
      buildAuthorizationNotificationMessage(REQUEST_A),
      'El cajero Cajero 01 solicita autorización para modificar el precio manual en la Factura #445.'
        + ' Producto: Café molido × 2. Precio USD: $ 1.50. Precio Bs.S: Bs.S 55.50'
    );
    assert.strictEqual(AUTHORIZATION_ACTION_LABELS.ManualPriceOverride, 'modificar el precio manual');
  });

  it('1b. labels the petty cash expense action in Spanish (quick win 8.188)', () => {
    assert.strictEqual(AUTHORIZATION_ACTION_LABELS.PettyCashExpense, 'un gasto de caja chica');
    assert.strictEqual(
      buildAuthorizationNotificationMessage({ actionType: 'PettyCashExpense', requestedByName: 'Cajero 01' }),
      'El cajero Cajero 01 solicita autorización para un gasto de caja chica.'
    );
  });

  it('2. degrades gracefully when cashier, sale id or context are missing', () => {
    assert.strictEqual(
      buildAuthorizationNotificationMessage({ actionType: 'ManualPriceOverride' }),
      'Un cajero solicita autorización para modificar el precio manual.'
    );
    assert.strictEqual(
      buildAuthorizationNotificationMessage({ requestedByName: 'Cajero 01', actionType: 'ManualPriceOverride' }),
      'El cajero Cajero 01 solicita autorización para modificar el precio manual.'
    );
    assert.strictEqual(
      buildAuthorizationNotificationMessage({ requestedByName: 'Cajero 01', actionType: 'SaleCancellation', saleId: 12 }),
      'El cajero Cajero 01 solicita autorización para SaleCancellation en la Factura #12.'
    );
  });

  it('3. builds the exact race message from the resolver name', () => {
    assert.strictEqual(
      buildAlreadyResolvedMessage('Admin Uno'),
      'Esta solicitud ya fue resuelta por Admin Uno.'
    );
    assert.strictEqual(
      buildAlreadyResolvedMessage(),
      'Esta solicitud ya fue resuelta por otro usuario.'
    );
  });

  it('4. formats the display context detail from the hub payload', () => {
    assert.strictEqual(
      buildAuthorizationDetail({ productName: 'Café molido', quantity: 2, customUnitPriceUsd: 1.5, customUnitPriceLocal: 55.5 }),
      'Producto: Café molido × 2. Precio USD: $ 1.50. Precio Bs.S: Bs.S 55.50'
    );
    assert.strictEqual(buildAuthorizationDetail(null), '');
  });

  it('4b. formats the petty cash detail of the supervisor queue (residual 3)', () => {
    const context = { sessionId: 42, currency: 1, amountBsS: 1825, amountUsd: 50, category: 2 };

    assert.strictEqual(
      buildAuthorizationDetail(context),
      'Sesión #42. Mantenimiento y Reparaciones. Bs.S 1825.00 / $ 50.00'
    );
    assert.strictEqual(
      buildAuthorizationNotificationMessage({ actionType: 'PettyCashExpense', requestedByName: 'Cajero 01', context }),
      'El cajero Cajero 01 solicita autorización para un gasto de caja chica.'
        + ' Sesión #42. Mantenimiento y Reparaciones. Bs.S 1825.00 / $ 50.00'
    );
  });

  it('4c. formats the authorization context with the active Dual USD/COP labels', () => {
    const context = {
      productName: 'Café molido',
      quantity: 2,
      customUnitPriceUsd: 1.5,
      customUnitPriceLocal: 6000,
    };

    assert.strictEqual(
      buildAuthorizationDetail(context, DUAL_USD_COP),
      'Producto: Café molido × 2. Precio USD: $ 1.50. Precio COP: COP 6000.00'
    );
    assert.strictEqual(
      buildAuthorizationDetail(
        { sessionId: 42, amountBsS: 1825, amountUsd: 50, category: 2 },
        DUAL_USD_COP
      ),
      'Sesión #42. Mantenimiento y Reparaciones. COP 1825.00 / $ 50.00'
    );

    const queue = enqueueAuthorizationNotification([], REQUEST_A, DUAL_USD_COP);
    assert.match(queue[0].message, /Precio COP: COP 55\.50/);
  });

  it('4d. hides the duplicated USD line in Single COP while keeping the context values', () => {
    const context = {
      productName: 'Café molido',
      quantity: 2,
      customUnitPriceUsd: 1.5,
      customUnitPriceLocal: 6000,
    };

    assert.strictEqual(
      buildAuthorizationDetail(context, SINGLE_COP),
      'Producto: Café molido × 2. Precio COP: COP 1.50'
    );
    assert.strictEqual(
      buildAuthorizationDetail(
        { sessionId: 42, amountBsS: 1825, amountUsd: 50, category: 2 },
        SINGLE_COP
      ),
      'Sesión #42. Mantenimiento y Reparaciones. COP 1825.00'
    );

    const queue = enqueueAuthorizationNotification([], REQUEST_A, SINGLE_COP);
    assert.match(queue[0].message, /Precio COP: COP 1\.50/);
    assert.doesNotMatch(queue[0].message, /\$ |USD/);
  });
});

describe('AuthorizationNotifications queue reducer', () => {
  it('5. queues multiple simultaneous requests in arrival order without losing any', () => {
    const queue = buildQueue();

    assert.deepStrictEqual(queue.map((item) => item.requestId), [1, 2, 3]);
    assert.strictEqual(queue[0].message, buildAuthorizationNotificationMessage(REQUEST_A));
    assert.strictEqual(queue[1].terminal, 'Caja-01');
    assert.strictEqual(queue[2].expiresAt, EXPIRES_AT);
  });

  it('6. ignores malformed payloads and dedupes the same request id', () => {
    const empty = [];
    assert.strictEqual(enqueueAuthorizationNotification(empty, null), empty);
    assert.strictEqual(enqueueAuthorizationNotification(empty, { requestId: null }), empty);

    const once = enqueueAuthorizationNotification(empty, REQUEST_A);
    assert.strictEqual(enqueueAuthorizationNotification(once, REQUEST_A), once);
  });

  it('7. removes the resolved request and surfaces the race message for someone else resolution', () => {
    const queue = buildQueue();

    const result = applyAuthorizationResolvedEvent(queue, {
      requestId: 2,
      status: 'Approved',
      resolvedByName: 'Admin Uno',
    });

    assert.deepStrictEqual(result.queue.map((item) => item.requestId), [1, 3]);
    assert.strictEqual(result.notice, 'Esta solicitud ya fue resuelta por Admin Uno.');
  });

  it('8. closes an own resolution silently', () => {
    const queue = buildQueue();

    const ownEvent = applyAuthorizationResolvedEvent(
      queue,
      { requestId: 2, status: 'Approved', resolvedByName: 'Admin Uno' },
      { isOwnResolution: true }
    );
    assert.deepStrictEqual(ownEvent.queue.map((item) => item.requestId), [1, 3]);
    assert.strictEqual(ownEvent.notice, null);

    const ownOutcome = applyResolveAuthorizationOutcome(queue, {
      requestId: 1,
      success: true,
      status: 'Approved',
      resolvedByName: 'Admin Uno',
    });
    assert.deepStrictEqual(ownOutcome.queue.map((item) => item.requestId), [2, 3]);
    assert.strictEqual(ownOutcome.notice, null);
  });

  it('9. ignores resolved events for requests that were never queued', () => {
    const queue = buildQueue();

    const result = applyAuthorizationResolvedEvent(queue, {
      requestId: 99,
      status: 'Approved',
      resolvedByName: 'Admin Uno',
    });

    assert.deepStrictEqual(result.queue.map((item) => item.requestId), [1, 2, 3]);
    assert.strictEqual(result.notice, null);
  });

  it('10. removes expired requests with the expired note', () => {
    const queue = buildQueue();

    const result = applyAuthorizationExpiredEvent(queue, { requestId: 1, status: 'Expired' });

    assert.deepStrictEqual(result.queue.map((item) => item.requestId), [2, 3]);
    assert.strictEqual(result.notice, AUTHORIZATION_NOTIFICATION_STRINGS.expired);

    const unknown = applyAuthorizationExpiredEvent(queue, { requestId: 99, status: 'Expired' });
    assert.deepStrictEqual(unknown.queue.map((item) => item.requestId), [1, 2, 3]);
    assert.strictEqual(unknown.notice, null);
  });

  it('11. prefers the server message when a late resolve loses the race', () => {
    const queue = buildQueue();

    const lost = applyResolveAuthorizationOutcome(queue, {
      requestId: 1,
      success: false,
      status: 'Approved',
      resolvedByName: 'Admin Dos',
      message: 'Esta solicitud ya fue resuelta por Admin Dos.',
    });
    assert.deepStrictEqual(lost.queue.map((item) => item.requestId), [2, 3]);
    assert.strictEqual(lost.notice, 'Esta solicitud ya fue resuelta por Admin Dos.');

    const fallback = applyResolveAuthorizationOutcome(queue, {
      requestId: 1,
      success: false,
      resolvedByName: 'Admin Dos',
    });
    assert.strictEqual(fallback.notice, 'Esta solicitud ya fue resuelta por Admin Dos.');

    const noInfo = applyResolveAuthorizationOutcome(queue, { requestId: 1, success: false });
    assert.deepStrictEqual(noInfo.queue.map((item) => item.requestId), [2, 3]);
    assert.strictEqual(noInfo.notice, null);
  });

  it('12. removes a single request by id', () => {
    const queue = buildQueue();

    assert.deepStrictEqual(removeAuthorizationNotification(queue, 2).map((item) => item.requestId), [1, 3]);
  });

  it('12b. closes a cancelled request with the exact cancellation note, never the race message', () => {
    const queue = buildQueue();

    const result = applyAuthorizationResolvedEvent(queue, {
      requestId: 2,
      status: 'Cancelled',
      resolvedByName: 'Admin Uno',
    });

    assert.deepStrictEqual(result.queue.map((item) => item.requestId), [1, 3]);
    assert.strictEqual(result.notice, 'Solicitud cancelada por el cajero.');
    assert.notStrictEqual(result.notice, buildAlreadyResolvedMessage('Admin Uno'));

    const withoutResolver = applyAuthorizationResolvedEvent(queue, { requestId: 1, status: 'Cancelled' });
    assert.strictEqual(withoutResolver.notice, 'Solicitud cancelada por el cajero.');

    // Nunca se emite la nota de cancelacion por solicitudes que jamas estuvieron en cola.
    assert.strictEqual(
      applyAuthorizationResolvedEvent(queue, { requestId: 99, status: 'Cancelled' }).notice,
      null
    );
  });

  it('12c. keeps the own-resolution guard silent for a cancelled closure', () => {
    const queue = buildQueue();

    const own = applyAuthorizationResolvedEvent(
      queue,
      { requestId: 2, status: 'Cancelled' },
      { isOwnResolution: true }
    );
    assert.deepStrictEqual(own.queue.map((item) => item.requestId), [1, 3]);
    assert.strictEqual(own.notice, null);
  });

  it('12d. prunes the own-resolved id set keeping the most recent entries within the bound', () => {
    const untouched = new Set(['1', '2', '3']);
    assert.deepStrictEqual([...pruneOwnResolvedIds(untouched, 5)], ['1', '2', '3']);

    const bounded = pruneOwnResolvedIds(new Set(['1', '2', '3', '4']), 2);
    assert.deepStrictEqual([...bounded], ['3', '4']);
    assert.strictEqual(bounded.size, 2);

    assert.strictEqual(MAX_OWN_RESOLVED_IDS >= 1, true);
    assert.strictEqual(pruneOwnResolvedIds(new Set(), MAX_OWN_RESOLVED_IDS).size, 0);
  });

  it('12e. exports the exact cancellation note demanded by the spec', () => {
    assert.strictEqual(AUTHORIZATION_NOTIFICATION_STRINGS.cancelled, 'Solicitud cancelada por el cajero.');
  });
});

describe('AuthorizationNotifications components (structural, SSR)', () => {
  it('13. renders the interrupting modal with enriched copy, countdown and approve/reject actions', () => {
    const html = renderToString(React.createElement(AuthorizationNotificationModal, {
      notification: {
        requestId: 1,
        message: buildAuthorizationNotificationMessage(REQUEST_A),
        terminal: 'Caja-01',
        expiresAt: EXPIRES_AT,
      },
      queuedCount: 3,
      remainingSeconds: 30,
      onApprove: () => {},
      onReject: () => {},
    }));

    assert.match(html, /role="dialog"/);
    assert.match(html, /aria-modal="true"/);
    assert.match(html, /Solicitud de autorización/);
    assert.match(html, /El cajero Cajero 01 solicita autorización para modificar el precio manual en la Factura #445\./);
    assert.match(html, /Caja-01/);
    assert.match(html, /00:30/);
    assert.match(html, /3 solicitudes pendientes/);
    assert.match(html, /Aprobar/);
    assert.match(html, /Rechazar/);
    assert.match(html, /Motivo \(opcional\)/);
  });

  it('14. hides the queue badge for a single request and renders nothing when closed', () => {
    const single = renderToString(React.createElement(AuthorizationNotificationModal, {
      notification: { requestId: 1, message: 'El cajero Cajero 01 solicita autorización para modificar el precio manual.', terminal: null, expiresAt: null },
      queuedCount: 1,
      remainingSeconds: 0,
      onApprove: () => {},
      onReject: () => {},
    }));
    assert.ok(!single.includes('solicitudes pendientes'));

    assert.strictEqual(
      renderToString(React.createElement(AuthorizationNotificationModal, { notification: null })),
      ''
    );
  });

  it('15. renders the exact race message in the dismissible notice', () => {
    const html = renderToString(React.createElement(AuthorizationNotificationNotice, {
      notice: 'Esta solicitud ya fue resuelta por Admin Uno.',
      onDismiss: () => {},
    }));

    assert.match(html, /role="alert"/);
    assert.match(html, /Esta solicitud ya fue resuelta por Admin Uno\./);

    assert.strictEqual(
      renderToString(React.createElement(AuthorizationNotificationNotice, { notice: null })),
      ''
    );
  });

  it('16. floors the countdown display instead of showing a ceiling second', () => {
    const html = renderToString(React.createElement(AuthorizationNotificationModal, {
      notification: { requestId: 1, message: 'El cajero Cajero 01 solicita autorización.', terminal: null, expiresAt: EXPIRES_AT },
      queuedCount: 1,
      remainingSeconds: 0.9,
      onApprove: () => {},
      onReject: () => {},
    }));

    assert.match(html, /00:00/);
    assert.ok(!html.includes('00:01'), 'fractional seconds must floor, never ceil');
  });
});

describe('AuthorizationNotifications — Lote 10 contextual rendering', () => {
  it('11. labels CreditOverLimit in Spanish and renders financed and available credit', () => {
    assert.strictEqual(
      AUTHORIZATION_ACTION_LABELS.CreditOverLimit,
      'exceder el crédito disponible del cliente'
    );
    const detail = buildAuthorizationDetail({
      customerName: 'Ana Pérez',
      financedUSD: 120,
      availableCreditUSD: 20,
    });
    assert.strictEqual(
      detail,
      'Cliente: Ana Pérez. Financiado: $ 120.00. Disponible: $ 20.00'
    );
  });

  it('12. renders petty cash beneficiary, concept and cancellation flag', () => {
    const detail = buildAuthorizationDetail({
      sessionId: 42,
      category: 2,
      beneficiary: 'Proveedor X',
      concept: 'Compra de insumos',
      isCancellation: true,
      amountBsS: 1825,
      amountUsd: 50,
    });
    assert.strictEqual(
      detail,
      'Sesión #42. Mantenimiento y Reparaciones. Beneficiario: Proveedor X.'
        + ' Concepto: Compra de insumos. Anulación de gasto. Bs.S 1825.00 / $ 50.00'
    );
  });

  it('13. renders the SalesReturn resolution, line breakdown and price list', () => {
    const detail = buildAuthorizationDetail({
      customerName: 'Pedro Díaz',
      totalReturnedBsS: 320.5,
      resolutionType: 1,
      exchangePriceListType: 'Wholesale',
      returnLines: [
        { originalOrderItemId: 7, goodConditionQty: 1, damagedMermaQty: 2, custodyReleasedQty: 0 },
      ],
      exchangeCustomPrices: [{ productId: 9, quantity: 1, customUnitPriceUsd: 10 }],
    });
    assert.strictEqual(
      detail,
      'Cliente: Pedro Díaz. Devolución (Cambio por Mercancía): Bs.S 320.50. Lista: Mayorista.'
        + ' Línea #7: 1 buena(s), 2 merma. Precios manuales del cambio: 1'
    );
  });
});