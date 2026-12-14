import { getClaimTerminalLabel } from '../utils/claimSession';
import { AUTHORIZATION_ACTION_TYPES } from './authorizationHub';
import { executeSalesReturn, SALES_RETURN_ACTION } from './salesReturnApi';

/** Mensajes de liquidación alineados con pettyCashAuthorization.js. */
const SETTLEMENT_MESSAGES = Object.freeze({
  rejected: 'La autorización fue rechazada.',
  expired: 'La solicitud de autorización expiró. Intente nuevamente.',
  cancelled: 'La autorización fue cancelada.',
  unavailable: 'No se pudo completar la operación autorizada.',
});

function describeSettlement(outcome = {}) {
  if (outcome?.cancelled) return SETTLEMENT_MESSAGES.cancelled;
  if (outcome?.outcome === 'rejected') {
    return outcome.reason
      ? `La autorización fue rechazada: ${outcome.reason}`
      : SETTLEMENT_MESSAGES.rejected;
  }
  if (outcome?.outcome === 'expired') return SETTLEMENT_MESSAGES.expired;
  return SETTLEMENT_MESSAGES.unavailable;
}

/**
 * Ejecuta POST /api/sales-returns/sales/{saleId}; si el backend responde 403 con
 * authorizationAction === 'SalesReturn' (Cajero sin elevación), abre el flujo de
 * espera bloqueante de Supervisor/Admin vía `startWait({ context, retry })` y reintenta
 * con X-Authorization-Token reutilizando la MISMA Idempotency-Key del intento.
 */
export async function executeSalesReturnWithAuthorization({
  saleId,
  payload,
  requestOptions = {},
  customerName = null,
  fallbackTotalBsS = 0,
  startWait = null,
  requestAuthorizationAndWait = null,
}) {
  const wait = startWait || requestAuthorizationAndWait;

  try {
    const result = await executeSalesReturn(saleId, payload, requestOptions);
    return { ok: true, result };
  } catch (err) {
    const ext = err?.body || {};
    const needsAuth =
      err?.status === 403 &&
      ext?.authorizationRequired &&
      String(ext?.authorizationAction || '').toLowerCase() === SALES_RETURN_ACTION.toLowerCase();

    if (!needsAuth) {
      return { ok: false, error: err, message: err?.message || 'No se pudo completar la devolución.' };
    }

    if (typeof wait !== 'function') {
      return { ok: false, error: err, message: err?.message || 'Se requiere autorización de un Administrador o Supervisor.' };
    }

    const ctx = ext.authorizationContext || {};
    const exchangeItems = payload.exchangeOrder?.items ?? [];
    // Lote 10 (S8): el hash del token incluye SOLO las lineas con precio manual del cambio; si
    // viaja el carrito completo, el contexto de ejecucion (que filtra) nunca coincide.
    const exchangeCustomPrices = ctx.exchangeCustomPrices ?? exchangeItems
      .filter((item) => item?.isCustomPrice
        || item?.customUnitPriceUsd != null
        || item?.customUnitPriceLocal != null
        || item?.customUnitPrice != null)
      .map((item) => ({
        productId: item.productId,
        quantity: item.quantity,
        customUnitPriceUsd: item.customUnitPriceUsd ?? item.customUnitPrice ?? null,
        customUnitPriceLocal: item.customUnitPriceLocal ?? null,
      }));
    const authContext = {
      actionType: AUTHORIZATION_ACTION_TYPES.SalesReturn,
      saleId: ctx.saleId ?? saleId,
      returnResolutionType: ctx.returnResolutionType ?? payload.resolutionType,
      returnTotalBsS: ctx.returnTotalBsS ?? fallbackTotalBsS,
      customerId: ctx.customerId ?? payload.reassignCustomerId ?? null,
      customerName: customerName || null,
      returnLines: ctx.returnLines ?? payload.items ?? [],
      exchangePriceListType: ctx.exchangePriceListType ?? payload.exchangeOrder?.priceListType ?? null,
      exchangeCustomPrices,
      terminal: getClaimTerminalLabel(),
    };
    // Money Refund (S6): the canonical hash binds the payout fields ONLY when a payout
    // method was selected, so supervisor retries must carry them while non-refund
    // resolutions keep byte-identical contexts (no keys added).
    const refundPayoutMethodId = ctx.refundPayoutMethodId ?? payload.refundPayoutMethodId ?? null;
    if (refundPayoutMethodId != null) {
      authContext.refundPayoutMethodId = refundPayoutMethodId;
      authContext.refundCurrencyCode = ctx.refundCurrencyCode ?? payload.refundCurrencyCode ?? null;
      authContext.refundReferenceNumber = ctx.refundReferenceNumber ?? payload.refundReferenceNumber ?? null;
    }

    try {
      let authorizedResult = null;
      const outcome = await wait({
        context: authContext,
        retry: async (token) => {
          authorizedResult = await executeSalesReturn(saleId, payload, {
            ...requestOptions,
            authorizationToken: token,
          });
          return authorizedResult;
        },
      });

      if (outcome?.ok === true && authorizedResult) {
        return { ok: true, result: authorizedResult };
      }

      return { ok: false, message: describeSettlement(outcome) };
    } catch (err2) {
      return { ok: false, error: err2, message: err2?.message || 'No se pudo iniciar la solicitud de autorización.' };
    }
  }
}
