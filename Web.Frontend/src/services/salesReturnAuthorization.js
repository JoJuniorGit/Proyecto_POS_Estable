import { getClaimTerminalLabel } from '../utils/claimSession';
import { AUTHORIZATION_ACTION_TYPES } from './authorizationHub';
import { executeSalesReturn, SALES_RETURN_ACTION } from './salesReturnApi';

/**
 * Ejecuta POST /api/sales-returns/sales/{saleId}; si el backend responde 403 con
 * authorizationAction === 'SalesReturn' (Cajero sin elevación), abre el flujo de
 * espera bloqueante de Supervisor/Admin y reintenta con X-Authorization-Token.
 */
export async function executeSalesReturnWithAuthorization({
  saleId,
  payload,
  requestOptions = {},
  customerName = null,
  fallbackTotalBsS = 0,
  requestAuthorizationAndWait,
}) {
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

    if (typeof requestAuthorizationAndWait !== 'function') {
      return { ok: false, error: err, message: err?.message || 'Se requiere autorización de un Administrador o Supervisor.' };
    }

    const ctx = ext.authorizationContext || {};
    const authContext = {
      actionType: AUTHORIZATION_ACTION_TYPES.SalesReturn,
      saleId: ctx.saleId ?? saleId,
      returnResolutionType: ctx.returnResolutionType ?? payload.resolutionType,
      returnTotalBsS: ctx.returnTotalBsS ?? fallbackTotalBsS,
      customerId: ctx.customerId ?? payload.reassignCustomerId ?? null,
      customerName: customerName || null,
      terminal: getClaimTerminalLabel(),
    };

    try {
      let authorizedResult = null;
      const outcome = await requestAuthorizationAndWait(authContext, async (token) => {
        authorizedResult = await executeSalesReturn(saleId, payload, {
          ...requestOptions,
          authorizationToken: token,
        });
      });

      if (outcome?.outcome === 'granted' && authorizedResult) {
        return { ok: true, result: authorizedResult };
      }

      if (outcome?.outcome === 'rejected') {
        return {
          ok: false,
          message: outcome.reason ? `La autorización fue rechazada: ${outcome.reason}` : 'La autorización fue rechazada.',
        };
      }
      if (outcome?.outcome === 'expired') {
        return { ok: false, message: 'La solicitud de autorización expiró. Intente nuevamente.' };
      }
      return { ok: false, message: 'No se pudo completar la operación autorizada.' };
    } catch (err2) {
      return { ok: false, error: err2, message: err2?.message || 'No se pudo iniciar la solicitud de autorización.' };
    }
  }
}
