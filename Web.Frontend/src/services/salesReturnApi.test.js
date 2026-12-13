import { describe, it } from 'node:test';
import assert from 'node:assert';
import React from 'react';
import { renderToString } from 'react-dom/server';
import {
  RETURN_RESOLUTION_TYPES,
  SALES_RETURN_ACTION,
  executeSalesReturn,
  getReturnWindowDays,
  getReturnableSale,
  previewSalesReturn,
  resolveReturnTicket,
  setReturnWindowDays,
} from './salesReturnApi.js';
import { executeSalesReturnWithAuthorization } from './salesReturnAuthorization.js';
import { createIdempotentAttemptHolder } from '../utils/idempotency.js';
import {
  AUTHORIZATION_ACTION_TYPES,
  buildAuthorizationRequestPayload,
} from './authorizationHub.js';
import { buildAuthorizationNotificationMessage } from '../components/authorization/AuthorizationNotifications.jsx';
import ReturnTicketModal, { formatReturnTicketLines } from '../components/returns/ReturnTicketModal.jsx';
import { buildHistoryDetailModel } from '../pages/HistoryPage.jsx';
import { computeCheckoutExchangeState } from '../components/checkout/CheckoutModal.jsx';

function withMockedFetch(handler, fn) {
  const originalFetch = globalThis.fetch;
  const originalWindow = globalThis.window;
  const originalStorage = globalThis.localStorage;

  const memStore = new Map([['pos_token', 'test-jwt']]);
  globalThis.localStorage = {
    getItem: (k) => (memStore.has(k) ? memStore.get(k) : null),
    setItem: (k, v) => memStore.set(k, String(v)),
    removeItem: (k) => memStore.delete(k),
  };
  globalThis.window = {
    ...(originalWindow || {}),
    localStorage: globalThis.localStorage,
    location: { protocol: 'http:', hostname: 'localhost', port: '5173', origin: 'http://localhost:5173' },
  };
  globalThis.fetch = async (url, init) => handler(String(url), init || {});

  return Promise.resolve()
    .then(fn)
    .finally(() => {
      globalThis.fetch = originalFetch;
      globalThis.window = originalWindow;
      globalThis.localStorage = originalStorage;
    });
}

function jsonResponse(status, body) {
  return {
    ok: status >= 200 && status < 300,
    status,
    headers: { get: () => 'application/json' },
    json: async () => body,
    text: async () => JSON.stringify(body),
  };
}

describe('Fase 2 — Devoluciones, Cambios y Notas de Crédito (Web POS)', () => {
  it('1. executeSalesReturn envía headers de idempotencia, autorización y claim', async () => {
    const captured = [];
    await withMockedFetch(
      (url, init) => {
        captured.push({ url, init });
        return jsonResponse(200, { id: 101, returnNumber: 'DEV-2026-000101' });
      },
      async () => {
        const res = await executeSalesReturn(
          55,
          { resolutionType: RETURN_RESOLUTION_TYPES.StoreCredit, items: [{ originalOrderItemId: 9, goodConditionQty: 1 }] },
          {
            idempotencyKey: 'ret-fixed-key',
            authorizationToken: 'AUTH-JWT',
            claimToken: 'CLAIM-TOK',
            claimSession: 'SESS-1',
            requireActiveClaim: true,
          }
        );

        assert.strictEqual(res.returnNumber, 'DEV-2026-000101');
        assert.strictEqual(captured.length, 1);
        assert.match(captured[0].url, /\/api\/sales-returns\/sales\/55$/);
        assert.strictEqual(captured[0].init.method, 'POST');
        assert.strictEqual(captured[0].init.headers['Idempotency-Key'], 'ret-fixed-key');
        assert.strictEqual(captured[0].init.headers['X-Authorization-Token'], 'AUTH-JWT');
        assert.strictEqual(captured[0].init.headers['X-Claim-Token'], 'CLAIM-TOK');
        assert.strictEqual(captured[0].init.headers['X-Claim-Session'], 'SESS-1');
        assert.strictEqual(captured[0].init.headers['X-Require-Active-Claim'], 'true');
      }
    );
  });

  it('2. getReturnableSale, previewSalesReturn y settings return-window-days usan rutas canónicas', async () => {
    const calls = [];
    await withMockedFetch(
      (url, init) => {
        calls.push({ url, method: init.method, body: init.body ? JSON.parse(init.body) : null });
        if (url.endsWith('/returnable')) return jsonResponse(200, { saleId: 12, isEligible: true, items: [] });
        if (url.endsWith('/preview')) return jsonResponse(200, { availableCreditBsS: 120 });
        if (url.endsWith('/return-window-days') && init.method === 'GET') return jsonResponse(200, { days: 15 });
        return jsonResponse(200, { days: 30 });
      },
      async () => {
        const sale = await getReturnableSale(12);
        const prev = await previewSalesReturn(12, { resolutionType: RETURN_RESOLUTION_TYPES.MerchandiseExchange, items: [] });
        const days = await getReturnWindowDays();
        const saved = await setReturnWindowDays(30);

        assert.strictEqual(sale.saleId, 12);
        assert.strictEqual(prev.availableCreditBsS, 120);
        assert.strictEqual(days, 15);
        assert.strictEqual(saved, 30);
        assert.match(calls[0].url, /\/api\/sales-returns\/sales\/12\/returnable$/);
        assert.match(calls[1].url, /\/api\/sales-returns\/sales\/12\/preview$/);
        assert.strictEqual(calls[1].body.resolutionType, 1);
        assert.strictEqual(calls[3].body.days, 30);
      }
    );
  });

  it('3. executeSalesReturnWithAuthorization reintenta tras 403 SalesReturn manteniendo claim e idempotencia', async () => {
    const requests = [];
    await withMockedFetch(
      (url, init) => {
        requests.push({ url, headers: init.headers, body: JSON.parse(init.body) });
        if (!init.headers['X-Authorization-Token']) {
          return jsonResponse(403, {
            title: 'Autorización requerida',
            detail: 'Se requiere aprobación de Supervisor o Admin.',
            authorizationRequired: true,
            authorizationAction: SALES_RETURN_ACTION,
            authorizationContext: { saleId: 77, returnResolutionType: 0, returnTotalBsS: 450, customerId: 8 },
          });
        }
        return jsonResponse(200, { id: 909, returnNumber: 'DEV-000909', creditNoteGeneratedBsS: 450 });
      },
      async () => {
        // Forma REAL de producción: la clave nace del holder del modal, nunca se inyecta a mano.
        const holder = createIdempotentAttemptHolder();
        const payload = { resolutionType: 0, reasonCategory: 0, items: [{ originalOrderItemId: 5, goodConditionQty: 1 }] };
        const idempotencyKey = holder.getKey(JSON.stringify({ kind: 'sales-return', saleId: 77, payload }));
        let capturedAuthCtx = null;
        let waitCalls = 0;

        const outcome = await executeSalesReturnWithAuthorization({
          saleId: 77,
          payload,
          requestOptions: { idempotencyKey, claimToken: 'c-tok', claimSession: 's-1', requireActiveClaim: true },
          customerName: 'Ana López',
          fallbackTotalBsS: 450,
          startWait: async ({ context, retry }) => {
            waitCalls += 1;
            capturedAuthCtx = context;
            await retry('ADMIN-TOKEN-99');
            return { ok: true };
          },
        });

        assert.strictEqual(outcome.ok, true);
        assert.strictEqual(outcome.result.returnNumber, 'DEV-000909');
        assert.strictEqual(waitCalls, 1);
        assert.strictEqual(capturedAuthCtx.actionType, AUTHORIZATION_ACTION_TYPES.SalesReturn);
        assert.strictEqual(capturedAuthCtx.actionType, 6);
        assert.strictEqual(capturedAuthCtx.returnTotalBsS, 450);
        assert.strictEqual(requests.length, 2);
        assert.strictEqual(requests[0].headers['Idempotency-Key'], idempotencyKey);
        assert.strictEqual(requests[1].headers['Idempotency-Key'], idempotencyKey);
        assert.strictEqual(requests[1].headers['X-Claim-Token'], 'c-tok');
        assert.strictEqual(requests[1].headers['X-Authorization-Token'], 'ADMIN-TOKEN-99');
      }
    );
  });

  it('3c. el reintento autorizado (retryExecution) tras timeout conserva la MISMA Idempotency-Key', async () => {
    const keys = [];
    let tokenAttempts = 0;
    await withMockedFetch(
      (url, init) => {
        keys.push(init.headers['Idempotency-Key']);
        const token = init.headers['X-Authorization-Token'];
        if (!token) {
          return jsonResponse(403, {
            authorizationRequired: true,
            authorizationAction: SALES_RETURN_ACTION,
            authorizationContext: { saleId: 55, returnResolutionType: 0, returnTotalBsS: 120 },
          });
        }
        tokenAttempts += 1;
        // Simula un socket semiabierto que persiste incluso el reintento automático de api.js;
        // el reintento manual del AuthorizationWaitModal vuelve a ejecutar con el mismo token.
        if (tokenAttempts <= 2) {
          throw new TypeError('connection reset');
        }
        return jsonResponse(200, { id: 77, returnNumber: 'DEV-000077' });
      },
      async () => {
        const holder = createIdempotentAttemptHolder();
        const payload = { resolutionType: 0, items: [{ originalOrderItemId: 1, goodConditionQty: 1 }] };
        const idempotencyKey = holder.getKey('return-attempt');

        const outcome = await executeSalesReturnWithAuthorization({
          saleId: 55,
          payload,
          requestOptions: { idempotencyKey },
          startWait: async ({ retry }) => {
            try {
              await retry('TOKEN-FIRST');
            } catch {
              // AuthorizationProvider conserva el token y retryExecution vuelve a ejecutar.
              await retry('TOKEN-FIRST');
            }
            return { ok: true };
          },
        });

        assert.strictEqual(outcome.ok, true);
        assert.strictEqual(keys.length, 4);
        assert.ok(keys.every((key) => key === idempotencyKey), 'todas las llamadas comparten la clave');
      }
    );
  });

  it('3b. executeSalesReturnWithAuthorization envía solo las líneas de cambio con precio manual', async () => {
    await withMockedFetch(
      (url, init) => {
        if (!init.headers['X-Authorization-Token']) {
          return jsonResponse(403, {
            authorizationRequired: true,
            authorizationAction: SALES_RETURN_ACTION,
            authorizationContext: { saleId: 77, returnResolutionType: 1, returnTotalBsS: 450 },
          });
        }
        return jsonResponse(200, { id: 910, returnNumber: 'DEV-000910' });
      },
      async () => {
        let capturedAuthCtx = null;
        const outcome = await executeSalesReturnWithAuthorization({
          saleId: 77,
          payload: {
            resolutionType: 1,
            items: [{ originalOrderItemId: 5, goodConditionQty: 1 }],
            exchangeOrder: {
              priceListType: 'Retail',
              items: [
                { productId: 10, quantity: 1, customUnitPriceUsd: 7, customUnitPriceLocal: 700, isCustomPrice: true },
                { productId: 11, quantity: 2 },
              ],
            },
          },
          requestOptions: { idempotencyKey: createIdempotentAttemptHolder().getKey('exchange-1') },
          startWait: async ({ context: ctx, retry }) => {
            capturedAuthCtx = ctx;
            await retry('ADMIN-TOKEN-99');
            return { ok: true };
          },
        });

        assert.strictEqual(outcome.ok, true);
        assert.deepStrictEqual(capturedAuthCtx.exchangeCustomPrices, [
          { productId: 10, quantity: 1, customUnitPriceUsd: 7, customUnitPriceLocal: 700 },
        ]);
      }
    );
  });

  it('4. executeSalesReturnWithAuthorization informa rechazo o expiración de autorización', async () => {
    await withMockedFetch(
      () => jsonResponse(403, {
        authorizationRequired: true,
        authorizationAction: SALES_RETURN_ACTION,
        authorizationContext: { saleId: 10, returnTotalBsS: 100 },
      }),
      async () => {
        const rejected = await executeSalesReturnWithAuthorization({
          saleId: 10,
          payload: { resolutionType: 0, items: [] },
          requestOptions: { idempotencyKey: 'ret-1' },
          startWait: async () => ({ ok: false, outcome: 'rejected', reason: 'Fuera de política' }),
        });
        assert.strictEqual(rejected.ok, false);
        assert.match(rejected.message, /Fuera de política/);

        const expired = await executeSalesReturnWithAuthorization({
          saleId: 10,
          payload: { resolutionType: 0, items: [] },
          requestOptions: { idempotencyKey: 'ret-1' },
          startWait: async () => ({ ok: false, outcome: 'expired' }),
        });
        assert.strictEqual(expired.ok, false);
        assert.match(expired.message, /expiró/i);
      }
    );
  });

  it('5. authorizationHub & AuthorizationNotifications serializan y formatean SalesReturn (6)', () => {
    assert.strictEqual(AUTHORIZATION_ACTION_TYPES.SalesReturn, 6);
    const payload = buildAuthorizationRequestPayload({
      actionType: AUTHORIZATION_ACTION_TYPES.SalesReturn,
      saleId: 88,
      customerId: 12,
      customerName: 'Pedro Diaz',
      returnResolutionType: 1,
      returnTotalBsS: 320.5,
      exchangeCustomPrices: [{ productId: 9, quantity: 1, customUnitPriceUsd: 10 }],
      terminal: 'Caja Web',
    });
    assert.deepStrictEqual(payload, {
      actionType: 6,
      saleId: 88,
      customerId: 12,
      customerName: 'Pedro Diaz',
      returnResolutionType: 1,
      returnTotalBsS: 320.5,
      returnLines: null,
      exchangePriceListType: null,
      exchangeCustomPrices: [{ productId: 9, quantity: 1, customUnitPriceUsd: 10 }],
      terminal: 'Caja Web',
    });

    const msg = buildAuthorizationNotificationMessage({
      actionType: 'SalesReturn',
      requestedByName: 'Cajero 01',
      saleId: 88,
      context: { customerName: 'Pedro Diaz', totalReturnedBsS: 320.5 },
    });
    assert.match(msg, /procesar una devolución de venta/);
    assert.match(msg, /Bs\.S 320\.50/);
  });

  it('6. formatReturnTicketLines y resolveReturnTicket cubren política cero efectivo y fallback', async () => {
    const ticket = await withMockedFetch(
      () => { throw new Error('offline'); },
      () => resolveReturnTicket({
        id: 42,
        returnNumber: 'DEV-2026-000042',
        originalOrderId: 500,
        originalInvoiceNumber: 123,
        createdAtUtc: '2026-12-11T05:30:57Z',
        createdByUserName: 'Maria',
        authorizedByUserName: 'Admin',
        reasonLabel: 'Producto defectuoso',
        resolutionLabel: 'Saldo a Favor VES',
        totalReturnedBsS: 500,
        totalReturnedUsd: 10,
        cxcDebtReducedUsd: 2.5,
        creditNoteGeneratedBsS: 300,
        creditLotReceiptNumber: 'NC-DEV-2026-000042',
        exchangeInvoiceNumber: 124,
        items: [{ productName: 'Harina', goodConditionQty: 1, damagedMermaQty: 0, custodyReleasedQty: 0, lineTotalBsS: 500 }],
      })
    );

    const text = formatReturnTicketLines(ticket);
    assert.match(text, /DEV-2026-000042/);
    assert.match(text, /Factura origen N° 000123/);
    assert.match(text, /Fecha: \d{2}\/\d{2}\/\d{4}, \d{2}:\d{2}/);
    assert.doesNotMatch(text, /\b(AM|PM)\b/);
    assert.match(text, /Abonado a deuda CxC: Bs\.S 125,00 \(USD 2,50\)/);
    assert.match(text, /Nota de Crédito VES: Bs\.S 300,00/);
    assert.match(text, /Recibo Billetera: NC-DEV-2026-000042/);
    assert.match(text, /Cambio Factura: N° 000124/);
    assert.match(text, /Política: Cero reembolso en efectivo\./);
  });

  it('6b. ReturnTicketModal keeps the DEV pill in the wrapping title row', () => {
    const html = renderToString(React.createElement(ReturnTicketModal, {
      isOpen: true,
      onClose: () => {},
      ticket: {
        returnId: 5,
        returnNumber: 'DEV-000005',
        createdAtUtc: '2026-12-11T05:30:57Z',
        items: [],
      },
    })).replace(/<!--[\s\S]*?-->/g, '');

    assert.match(html, /class="rt-title-row"/);
    assert.match(html, /rt-title-row[\s\S]*?Comprobante de devolución[\s\S]*?DEV-000005[\s\S]*?<\/div>/);
  });

  it('7. buildHistoryDetailModel incluye returnBadgeLabel y lista de devoluciones', () => {
    const partial = buildHistoryDetailModel(
      { id: 10, invoiceNumber: 77, salesReturnsCount: 2, isFullyReturned: false },
      { id: 10, invoiceNumber: 77, salesReturns: [{ id: 1, returnNumber: 'DEV-1' }, { id: 2, returnNumber: 'DEV-2' }] }
    );
    assert.strictEqual(partial.returnBadgeLabel, 'Dev. parcial (2)');
    assert.strictEqual(partial.returns.length, 2);

    const full = buildHistoryDetailModel(
      { id: 11, invoiceNumber: 78, salesReturnsCount: 1, isFullyReturned: true },
      { id: 11, invoiceNumber: 78, salesReturns: [{ id: 3, returnNumber: 'DEV-3' }] }
    );
    assert.strictEqual(full.returnBadgeLabel, 'Devuelta 100%');
  });

  it('8. computeCheckoutExchangeState valida cambio exacto, diferencia, excedente y bloqueo CLIENTE GENERAL', () => {
    const exactGeneral = computeCheckoutExchangeState({
      isExchangeMode: true,
      cartTotalBsS: 100,
      availableCreditBsS: 100,
      paidBsS: 0,
      isDefaultCust: true,
      hasValidPayments: false,
      itemCount: 1,
    });
    assert.strictEqual(exactGeneral.differenceBsS, 0);
    assert.strictEqual(exactGeneral.surplusBsS, 0);
    assert.strictEqual(exactGeneral.needsPayment, false);
    assert.strictEqual(exactGeneral.surplusBlockedByGeneral, false);
    assert.strictEqual(exactGeneral.canFinalize, true);

    const greaterPartial = computeCheckoutExchangeState({
      isExchangeMode: true,
      cartTotalBsS: 250,
      availableCreditBsS: 100,
      paidBsS: 80,
      isDefaultCust: true,
      hasValidPayments: true,
      itemCount: 2,
    });
    assert.strictEqual(greaterPartial.differenceBsS, 150);
    assert.strictEqual(greaterPartial.remainingBsS, 70);
    assert.strictEqual(greaterPartial.canFinalize, false);

    const greaterPaidWithChange = computeCheckoutExchangeState({
      isExchangeMode: true,
      cartTotalBsS: 250,
      availableCreditBsS: 100,
      paidBsS: 160,
      isDefaultCust: true,
      hasValidPayments: true,
      itemCount: 2,
    });
    assert.strictEqual(greaterPaidWithChange.remainingBsS, 0);
    assert.strictEqual(greaterPaidWithChange.changeBsS, 10);
    assert.strictEqual(greaterPaidWithChange.canFinalize, true);

    const smallerBlockedGeneral = computeCheckoutExchangeState({
      isExchangeMode: true,
      cartTotalBsS: 60,
      availableCreditBsS: 100,
      paidBsS: 0,
      isDefaultCust: true,
      hasValidPayments: false,
      itemCount: 1,
    });
    assert.strictEqual(smallerBlockedGeneral.surplusBsS, 40);
    assert.strictEqual(smallerBlockedGeneral.surplusBlockedByGeneral, true);
    assert.strictEqual(smallerBlockedGeneral.canFinalize, false);

    const smallerRegisteredOk = computeCheckoutExchangeState({
      isExchangeMode: true,
      cartTotalBsS: 60,
      availableCreditBsS: 100,
      paidBsS: 0,
      isDefaultCust: false,
      hasValidPayments: false,
      itemCount: 1,
    });
    assert.strictEqual(smallerRegisteredOk.surplusBsS, 40);
    assert.strictEqual(smallerRegisteredOk.surplusBlockedByGeneral, false);
    assert.strictEqual(smallerRegisteredOk.canFinalize, true);
  });
});
