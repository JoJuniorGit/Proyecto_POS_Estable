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
  buildAuthorizationCardModel,
  buildAuthorizationDetail,
  buildAuthorizationNotificationMessage,
  enqueueAuthorizationNotification,
  formatAuthAmount,
  getCountdownProgressPercent,
  getCountdownUrgency,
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
        + ' Producto: Café molido × 2. Precio USD: $ 1.50. Precio Bs.S: 55,50'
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
      'Producto: Café molido × 2. Precio USD: $ 1.50. Precio Bs.S: 55,50'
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
      'Producto: Café molido × 2. Precio USD: $ 1.50. Precio COP: 6.000,00'
    );
    assert.strictEqual(
      buildAuthorizationDetail(
        { sessionId: 42, amountBsS: 1825, amountUsd: 50, category: 2 },
        DUAL_USD_COP
      ),
      'Sesión #42. Mantenimiento y Reparaciones. COP 1825.00 / $ 50.00'
    );

    const queue = enqueueAuthorizationNotification([], REQUEST_A, DUAL_USD_COP);
    assert.match(queue[0].message, /Precio COP: 55,50/);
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
    assert.match(html, /Motivo \/ observación \(opcional\)/);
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

describe('AuthorizationNotifications — structured card model, formatting and semaphore (1:1 WPF parity)', () => {
  it('14. formats amounts with Venezuelan thousands separator and 2 decimals', () => {
    assert.strictEqual(formatAuthAmount(3000), '3.000,00');
    assert.strictEqual(formatAuthAmount(3.2), '3,20');
    assert.strictEqual(formatAuthAmount(1234567.89), '1.234.567,89');
  });

  it('15. classifies countdown urgency and computes progress percentage within 0..100', () => {
    assert.strictEqual(getCountdownUrgency(60), 'normal');
    assert.strictEqual(getCountdownUrgency(31), 'normal');
    assert.strictEqual(getCountdownUrgency(30), 'warning');
    assert.strictEqual(getCountdownUrgency(15), 'warning');
    assert.strictEqual(getCountdownUrgency(14), 'critical');
    assert.strictEqual(getCountdownUrgency(0.9), 'critical');
    assert.strictEqual(getCountdownUrgency(0), 'critical');

    assert.strictEqual(getCountdownProgressPercent(60, 60), 100);
    assert.strictEqual(getCountdownProgressPercent(30, 60), 50);
    assert.strictEqual(getCountdownProgressPercent(0, 60), 0);
    assert.strictEqual(getCountdownProgressPercent(90, 60), 100);
    assert.strictEqual(getCountdownProgressPercent(-5, 60), 0);
    assert.strictEqual(getCountdownProgressPercent(30, 0), 50);
  });

  it('16. builds ManualPriceOverride card with quantity > 1, lineTotal and Single vs Dual mode', () => {
    const notification = {
      requestId: 10,
      actionType: 'ManualPriceOverride',
      saleId: 445,
      requestedByName: 'Cajero 01',
      terminal: 'Caja-01',
      context: {
        productName: 'Aceite 1L',
        quantity: 3,
        customUnitPriceUsd: 3.2,
        customUnitPriceLocal: 3000,
      },
    };

    const dualCard = buildAuthorizationCardModel(notification);
    assert.strictEqual(dualCard.actionTitle, 'Precio Manual');
    assert.strictEqual(dualCard.tone, 'violet');
    assert.strictEqual(dualCard.reference, 'Factura #445');
    assert.strictEqual(dualCard.detail.kind, 'ManualPriceOverride');
    assert.strictEqual(dualCard.detail.productName, 'Aceite 1L');
    assert.strictEqual(dualCard.detail.quantityBadge, '× 3');
    assert.deepStrictEqual(dualCard.detail.metrics, [
      { label: 'PRECIO USD', value: '$ 3,20' },
      { label: 'PRECIO BS.S', value: 'Bs.S 3.000,00' },
    ]);
    assert.deepStrictEqual(dualCard.detail.lineTotal, {
      label: 'Total línea (× 3)',
      value: '$ 9,60 · Bs.S 9.000,00',
    });

    const singleCard = buildAuthorizationCardModel(notification, SINGLE_COP);
    assert.deepStrictEqual(singleCard.detail.metrics, [
      { label: 'PRECIO COP', value: 'COP 3,20' },
    ]);
    assert.deepStrictEqual(singleCard.detail.lineTotal, {
      label: 'Total línea (× 3)',
      value: 'COP 9,60',
    });
  });

  it('17. builds CreditOverLimit card with excess badge', () => {
    const card = buildAuthorizationCardModel({
      requestId: 11,
      actionType: 'CreditOverLimit',
      saleId: 500,
      requestedByName: 'Cajero 02',
      terminal: 'Caja-02',
      context: {
        customerName: 'Comercial Los Andes',
        financedUSD: 1250.5,
        availableCreditUSD: 250.25,
      },
    });

    assert.strictEqual(card.actionTitle, 'Sobregiro de Crédito');
    assert.strictEqual(card.tone, 'amber');
    assert.strictEqual(card.detail.kind, 'CreditOverLimit');
    assert.strictEqual(card.detail.customerName, 'Comercial Los Andes');
    assert.strictEqual(card.detail.excessBadge, 'Exceso +$ 1.000,25');
    assert.deepStrictEqual(card.detail.metrics, [
      { label: 'MONTO FINANCIADO', value: '$ 1.250,50' },
      { label: 'CRÉDITO DISPONIBLE', value: '$ 250,25' },
    ]);
  });

  it('18. builds PettyCashExpense card for normal, cancellation, Dual and Single modes', () => {
    const base = {
      requestId: 12,
      actionType: 'PettyCashExpense',
      requestedByName: 'Cajero 03',
      terminal: 'Caja-03',
      context: {
        sessionId: 42,
        expenseId: 18,
        category: 2,
        beneficiary: 'Ferretería Central',
        concept: 'Cerradura',
        isCancellation: true,
        amountBsS: 3000,
        amountUsd: 82.5,
      },
    };

    const dualCard = buildAuthorizationCardModel(base);
    assert.strictEqual(dualCard.actionTitle, 'Gasto de Caja Chica');
    assert.strictEqual(dualCard.tone, 'terracotta');
    assert.strictEqual(dualCard.reference, 'Sesión #42');
    assert.strictEqual(dualCard.detail.kind, 'PettyCashExpense');
    assert.strictEqual(dualCard.detail.categoryLabel, 'Mantenimiento y Reparaciones');
    assert.strictEqual(dualCard.detail.isCancellation, true);
    assert.strictEqual(dualCard.detail.expenseRef, '#18');
    assert.strictEqual(dualCard.detail.beneficiary, 'Ferretería Central');
    assert.strictEqual(dualCard.detail.concept, 'Cerradura');
    assert.deepStrictEqual(dualCard.detail.metrics, [
      { label: 'MONTO BS.S', value: 'Bs.S 3.000,00' },
      { label: 'MONTO USD', value: '$ 82,50' },
    ]);

    const singleCard = buildAuthorizationCardModel(base, SINGLE_COP);
    assert.deepStrictEqual(singleCard.detail.metrics, [
      { label: 'MONTO COP', value: 'COP 3.000,00' },
    ]);
  });

  it('19. builds SalesReturn card with returnLines breakdown and exchangeCustomPrices', () => {
    const card = buildAuthorizationCardModel({
      requestId: 13,
      actionType: 'SalesReturn',
      saleId: 777,
      requestedByName: 'Cajero 04',
      terminal: 'Caja-04',
      context: {
        customerName: 'Pedro Díaz',
        totalReturnedBsS: 3000.5,
        resolutionType: 1,
        exchangePriceListType: 'Wholesale',
        returnLines: [
          { originalOrderItemId: 7, goodConditionQty: 1, damagedMermaQty: 2, custodyReleasedQty: 0.5 },
        ],
        exchangeCustomPrices: [
          { productId: 9, quantity: 1 },
          { productId: 10, quantity: 2 },
        ],
      },
    });

    assert.strictEqual(card.actionTitle, 'Devolución / Cambio');
    assert.strictEqual(card.tone, 'blue');
    assert.strictEqual(card.detail.kind, 'SalesReturn');
    assert.strictEqual(card.detail.resolutionLabel, 'Cambio por Mercancía');
    assert.strictEqual(card.detail.customerName, 'Pedro Díaz');
    assert.strictEqual(card.detail.priceListLabel, 'Mayorista');
    assert.deepStrictEqual(card.detail.metrics, [
      { label: 'TOTAL DEVUELTO BS.S', value: 'Bs.S 3.000,50' },
    ]);
    assert.deepStrictEqual(card.detail.lineBreakdown, [
      { key: 'good', label: '1 buen estado' },
      { key: 'merma', label: '2 merma' },
      { key: 'custody', label: '0,5 custodia' },
    ]);
    assert.strictEqual(card.detail.exchangeCustomPricesCount, 2);
  });

  it('20. builds CustomerAdvanceRefund card and Fallback without context', () => {
    const refundCard = buildAuthorizationCardModel({
      requestId: 14,
      actionType: 'CustomerAdvanceRefund',
      requestedByName: 'Cajero 05',
      terminal: 'Caja-05',
      context: {
        customerName: 'María Gómez',
        currency: 'USD',
        amount: 1250.75,
      },
    });

    assert.strictEqual(refundCard.actionTitle, 'Reembolso de Anticipo');
    assert.strictEqual(refundCard.tone, 'crimson');
    assert.strictEqual(refundCard.reference, null);
    assert.strictEqual(refundCard.detail.kind, 'CustomerAdvanceRefund');
    assert.strictEqual(refundCard.detail.customerName, 'María Gómez');
    assert.strictEqual(refundCard.detail.currencyBadge, 'USD');
    assert.deepStrictEqual(refundCard.detail.metrics, [
      { label: 'MONTO A REEMBOLSAR', value: '$ 1.250,75' },
    ]);

    const fallbackCard = buildAuthorizationCardModel({
      requestId: 15,
      actionType: 'CustomProtectedAction',
      message: 'Mensaje plano de respaldo.',
    });
    assert.strictEqual(fallbackCard.actionTitle, 'Autorización');
    assert.strictEqual(fallbackCard.tone, 'neutral');
    assert.strictEqual(fallbackCard.detail.kind, 'Fallback');
    assert.strictEqual(fallbackCard.detail.message, 'Mensaje plano de respaldo.');
  });

  it('21. SSR renders semaphore, progress bar, 1 de 3 nav, structured card, footer hint and submitting state', () => {
    const structuredHtml = renderToString(React.createElement(AuthorizationNotificationModal, {
      notification: {
        ...REQUEST_A,
        context: {
          productName: 'Aceite 1L',
          quantity: 3,
          customUnitPriceUsd: 3.2,
          customUnitPriceLocal: 3000,
        },
      },
      queuedCount: 3,
      activeIndex: 0,
      remainingSeconds: 30,
      isSubmitting: false,
      onApprove: () => {},
      onReject: () => {},
      onSelectPrev: () => {},
      onSelectNext: () => {},
    }));

    assert.match(structuredHtml, /an-tone-violet/);
    assert.match(structuredHtml, /Precio Manual/);
    assert.match(structuredHtml, /1 de 3/);
    assert.match(structuredHtml, /Solicitud anterior/);
    assert.match(structuredHtml, /Solicitud siguiente/);
    assert.match(structuredHtml, /an-countdown-pill an-urgency-warning/);
    assert.match(structuredHtml, /an-progress-fill an-urgency-warning/);
    assert.match(structuredHtml, /width:50%/);
    assert.match(structuredHtml, /Cajero:/);
    assert.match(structuredHtml, /Cajero 01/);
    assert.match(structuredHtml, /Terminal:/);
    assert.match(structuredHtml, /Caja-01/);
    assert.match(structuredHtml, /Ref\.:/);
    assert.match(structuredHtml, /Factura #445/);
    assert.match(structuredHtml, /Aceite 1L/);
    assert.match(structuredHtml, /Bs\.S 3\.000,00/);
    assert.match(structuredHtml, /\$ 3,20/);
    assert.match(structuredHtml, /Total línea \(× 3\)/);
    assert.match(structuredHtml, /Visible hasta que un supervisor resuelva\./);

    const submittingHtml = renderToString(React.createElement(AuthorizationNotificationModal, {
      notification: REQUEST_A,
      queuedCount: 2,
      activeIndex: 0,
      remainingSeconds: 10,
      isSubmitting: true,
      onApprove: () => {},
      onReject: () => {},
      onSelectPrev: () => {},
      onSelectNext: () => {},
    }));

    assert.match(submittingHtml, /an-urgency-critical/);
    assert.match(submittingHtml, /Procesando\.\.\./);
    assert.match(submittingHtml, /an-btn-spinner/);
    assert.match(submittingHtml, /class="an-btn an-btn-reject"[^>]*disabled=""/);
    assert.match(submittingHtml, /class="an-btn an-btn-approve"[^>]*disabled=""/);
    assert.match(submittingHtml, /class="an-input"[^>]*disabled=""/);
  });
});

describe('AuthorizationNotifications — manual price base vs. new comparison (Frente 2)', () => {
  const COMPARISON_CONTEXT = {
    productName: 'Harina PAN 1kg',
    sku: 'HAR-001',
    quantity: 2,
    basePriceUsd: 1.5,
    basePriceLocal: 75,
    customUnitPriceUsd: 3.5,
    customUnitPriceLocal: 175,
    exchangeRate: 50,
  };

  function renderManualPrice(context, monetaryProfile = null) {
    return renderToString(React.createElement(AuthorizationNotificationModal, {
      notification: {
        requestId: 40,
        actionType: 'ManualPriceOverride',
        saleId: 445,
        requestedByName: 'Cajero 01',
        terminal: 'Caja-01',
        context,
      },
      queuedCount: 1,
      remainingSeconds: 0,
      monetaryProfile,
      onApprove: () => {},
      onReject: () => {},
    }));
  }

  it('25. builds the base/new comparison model with signed USD variation', () => {
    const card = buildAuthorizationCardModel({
      requestId: 40,
      actionType: 'ManualPriceOverride',
      saleId: 445,
      requestedByName: 'Cajero 01',
      terminal: 'Caja-01',
      context: COMPARISON_CONTEXT,
    });

    assert.strictEqual(card.detail.kind, 'ManualPriceOverride');
    assert.strictEqual(card.detail.productName, 'Harina PAN 1kg');
    assert.strictEqual(card.detail.quantityBadge, '× 2');
    assert.deepStrictEqual(card.detail.comparison, {
      productName: 'Harina PAN 1kg',
      sku: 'HAR-001',
      quantityBadge: '× 2',
      baseUsd: '$ 1,50',
      baseLocal: 'Bs.S 75,00',
      newUsd: '$ 3,50',
      newLocal: 'Bs.S 175,00',
      variation: '+133%',
      variationTone: 'higher',
    });
  });

  it('26. renders the product header, crossed base price and highlighted new price', () => {
    const html = renderManualPrice(COMPARISON_CONTEXT);

    assert.match(html, /data-testid="authorization-price-comparison"/);
    assert.match(html, /PRECIO BASE/);
    assert.match(html, /PRECIO NUEVO/);
    assert.match(html, /class="mpc-base-usd" data-testid="authorization-price-base-usd"/);
    assert.match(html, /\$ 1,50/);
    assert.match(html, /Bs\.S 75,00/);
    assert.match(html, /\$ 3,50/);
    assert.match(html, /Bs\.S 175,00/);
    assert.match(html, /\+133%/);
    assert.match(html, /SKU: HAR-001/);
    assert.match(html, /× 2/);
  });

  it('27. keeps the legacy key-value rows for historical requests without base price', () => {
    const legacyContext = {
      productName: 'Café molido',
      quantity: 2,
      customUnitPriceUsd: 1.5,
      customUnitPriceLocal: 55.5,
    };
    const card = buildAuthorizationCardModel({
      requestId: 41,
      actionType: 'ManualPriceOverride',
      context: legacyContext,
    });

    assert.strictEqual(card.detail.comparison, null);
    const html = renderManualPrice(legacyContext);
    assert.match(html, /PRECIO USD/);
    assert.match(html, /PRECIO BS\.S/);
    assert.doesNotMatch(html, /PRECIO BASE|PRECIO NUEVO|authorization-price-comparison/);
  });

  it('28. shows only the active currency in Single mode', () => {
    const card = buildAuthorizationCardModel({
      requestId: 42,
      actionType: 'ManualPriceOverride',
      context: COMPARISON_CONTEXT,
    }, SINGLE_COP);

    assert.strictEqual(card.detail.comparison.baseUsd, 'COP 1,50');
    assert.strictEqual(card.detail.comparison.newUsd, 'COP 3,50');
    assert.strictEqual(card.detail.comparison.baseLocal, null);
    assert.strictEqual(card.detail.comparison.newLocal, null);

    const html = renderManualPrice(COMPARISON_CONTEXT, SINGLE_COP);
    assert.match(html, /PRECIO BASE/);
    assert.match(html, /COP 1,50/);
    assert.match(html, /COP 3,50/);
    assert.doesNotMatch(html, /Bs\.S|PRECIO BS\.S/);
  });

  it('29. suppresses the variation pill when the requested price equals the base', () => {
    const card = buildAuthorizationCardModel({
      requestId: 43,
      actionType: 'ManualPriceOverride',
      context: {
        ...COMPARISON_CONTEXT,
        customUnitPriceUsd: 1.5,
        customUnitPriceLocal: 75,
      },
    });

    assert.strictEqual(card.detail.comparison.variation, null);
    const html = renderManualPrice({
      ...COMPARISON_CONTEXT,
      customUnitPriceUsd: 1.5,
      customUnitPriceLocal: 75,
    });
    assert.doesNotMatch(html, /mpc-variation/);
  });
});

describe('AuthorizationNotifications — WPF-parity header, structured cards and web footer', () => {
  it('22. renders the five action types with title, metadata, card metrics and no duplicated Bs.S prefix', () => {
    const cases = [
      {
        notification: {
          requestId: 21,
          actionType: 'ManualPriceOverride',
          saleId: 445,
          requestedByName: 'Cajero 01',
          terminal: 'Caja-01',
          context: {
            productName: 'Café molido',
            quantity: 3,
            customUnitPriceUsd: 1,
            customUnitPriceLocal: 936.36,
          },
        },
        title: 'Precio Manual',
        reference: 'Factura #445',
        expected: [/PRECIO BS\.S/, /Bs\.S 936,36/, /× 3/, /Total línea \(× 3\)/],
      },
      {
        notification: {
          requestId: 22,
          actionType: 'CreditOverLimit',
          saleId: 500,
          requestedByName: 'Cajero 02',
          terminal: 'Caja-02',
          context: {
            customerName: 'Ana Pérez',
            financedUSD: 200.5,
            availableCreditUSD: 50,
          },
        },
        title: 'Sobregiro de Crédito',
        reference: 'Factura #500',
        expected: [/MONTO FINANCIADO/, /\$ 200,50/, /CRÉDITO DISPONIBLE/, /\$ 50,00/],
      },
      {
        notification: {
          requestId: 23,
          actionType: 'PettyCashExpense',
          requestedByName: 'Cajero 03',
          terminal: 'Caja-03',
          context: {
            sessionId: 42,
            category: 2,
            beneficiary: 'Ferretería Central',
            concept: 'Cerradura',
            isCancellation: true,
            amountBsS: 3000,
            amountUsd: 82.5,
          },
        },
        title: 'Gasto de Caja Chica',
        reference: 'Sesión #42',
        expected: [/ANULACIÓN/, /MONTO BS\.S/, /Bs\.S 3\.000,00/, /MONTO USD/, /\$ 82,50/],
      },
      {
        notification: {
          requestId: 24,
          actionType: 'SalesReturn',
          saleId: 777,
          requestedByName: 'Cajero 04',
          terminal: 'Caja-04',
          context: {
            customerName: 'Pedro Díaz',
            totalReturnedBsS: 3000.5,
            resolutionType: 1,
            returnLines: [
              { originalOrderItemId: 7, goodConditionQty: 1, damagedMermaQty: 2, custodyReleasedQty: 0 },
            ],
            exchangeCustomPrices: [{ productId: 9, quantity: 1, customUnitPriceUsd: 10 }],
          },
        },
        title: 'Devolución / Cambio',
        reference: 'Factura #777',
        expected: [/Cambio por Mercancía/, /TOTAL DEVUELTO BS\.S/, /Bs\.S 3\.000,50/, /Precios manuales: 1/],
      },
      {
        notification: {
          requestId: 25,
          actionType: 'CustomerAdvanceRefund',
          requestedByName: 'Cajero 05',
          terminal: 'Caja-05',
          context: {
            customerName: 'María Gómez',
            currency: 'USD',
            amount: 1250.75,
          },
        },
        title: 'Reembolso de Anticipo',
        reference: null,
        expected: [/MONTO A REEMBOLSAR/, /\$ 1\.250,75/],
      },
    ];

    for (const testCase of cases) {
      const html = renderToString(React.createElement(AuthorizationNotificationModal, {
        notification: testCase.notification,
        queuedCount: 1,
        remainingSeconds: 0,
        onApprove: () => {},
        onReject: () => {},
      }));

      assert.ok(html.includes(testCase.title), `missing title ${testCase.title}`);
      assert.match(html, /Solicitud de autorización/);
      assert.match(html, /Cajero:/);
      assert.match(html, /Terminal:/);
      if (testCase.reference) {
        assert.ok(html.includes(testCase.reference), `missing reference ${testCase.reference}`);
      } else {
        assert.ok(!html.includes('Ref.:'), 'reference label must hide when not applicable');
      }
      for (const expected of testCase.expected) {
        assert.match(html, expected);
      }
      assert.doesNotMatch(html, /Bs\.S:\s*Bs\.S/);
      assert.doesNotMatch(html, /Bs\.S\s+Bs\.S/);
    }
  });

  it('23. renders the countdown semaphore and proportional progress bar for normal, warning and critical', () => {
    const baseNotification = {
      requestId: 30,
      actionType: 'ManualPriceOverride',
      saleId: 1,
      requestedByName: 'Cajero',
      terminal: 'Caja',
      context: { productName: 'Producto', quantity: 1, customUnitPriceUsd: 1, customUnitPriceLocal: 1 },
      createdAt: '2026-10-08T11:59:30.000Z',
      expiresAt: EXPIRES_AT,
    };

    const cases = [
      { remaining: 45, urgency: 'normal', width: '75%' },
      { remaining: 30, urgency: 'warning', width: '50%' },
      { remaining: 14, urgency: 'critical', width: /width:23\.33/ },
    ];

    for (const testCase of cases) {
      const html = renderToString(React.createElement(AuthorizationNotificationModal, {
        notification: baseNotification,
        queuedCount: 1,
        remainingSeconds: testCase.remaining,
        onApprove: () => {},
        onReject: () => {},
      }));

      assert.match(html, new RegExp(`an-countdown-pill an-urgency-${testCase.urgency}`));
      assert.match(html, new RegExp(`an-progress-fill an-urgency-${testCase.urgency}`));
      if (testCase.width instanceof RegExp) {
        assert.match(html, testCase.width);
      } else {
        assert.ok(html.includes(`width:${testCase.width}`), `missing width ${testCase.width}`);
      }
    }
  });

  it('24. keeps the web approve/reject buttons in order, with optional reason and disabled double-submit state', () => {
    const html = renderToString(React.createElement(AuthorizationNotificationModal, {
      notification: { ...REQUEST_A, createdAt: '2026-10-08T11:59:30.000Z', expiresAt: EXPIRES_AT },
      queuedCount: 1,
      remainingSeconds: 10,
      onApprove: () => {},
      onReject: () => {},
    }));

    assert.match(html, /data-testid="authorization-approve"/);
    assert.match(html, /data-testid="authorization-reject"/);
    assert.ok(html.indexOf('authorization-approve') < html.indexOf('authorization-reject'));
    assert.ok(html.indexOf('>Aprobar<') < html.indexOf('>Rechazar<'));
    assert.match(html, /class="an-btn an-btn-approve"/);
    assert.match(html, /class="an-btn an-btn-reject"/);
    assert.match(html, /Motivo \/ observación \(opcional\)/);
    assert.match(html, /Opcional para aprobar; recomendable al rechazar\.\.\./);
    assert.match(html, /Visible hasta que un supervisor resuelva\./);

    const submitting = renderToString(React.createElement(AuthorizationNotificationModal, {
      notification: { ...REQUEST_A, createdAt: '2026-10-08T11:59:30.000Z', expiresAt: EXPIRES_AT },
      queuedCount: 1,
      remainingSeconds: 10,
      isSubmitting: true,
      onApprove: () => {},
      onReject: () => {},
    }));

    assert.match(submitting, /data-testid="authorization-approve"[^>]*disabled=""/);
    assert.match(submitting, /data-testid="authorization-reject"[^>]*disabled=""/);
    assert.match(submitting, /Procesando\.\.\./);
    assert.match(submitting, /an-btn-spinner/);
  });
});
