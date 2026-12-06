import { AUTHORIZATION_ACTION_TYPES } from './authorizationHub.js';
import {
  extractCustomerAdvanceRefundAuthContext,
  isCustomerAdvanceRefundAuthError,
} from './customerCreditApi.js';
import { getWebTerminalLabel } from './pettyCashAuthorization.js';

export function buildCustomerAdvanceRefundAuthorizationContext(ctx, { terminal = null } = {}) {
  if (!ctx || typeof ctx !== 'object') return null;
  const customerId = Number(ctx.customerId);
  const amount = Number(ctx.amount);
  const currency = typeof ctx.currency === 'string' ? ctx.currency.trim() : '';

  if (!Number.isInteger(customerId) || customerId <= 0) return null;
  if (!Number.isFinite(amount) || amount <= 0) return null;
  if (!currency) return null;

  return {
    actionType: AUTHORIZATION_ACTION_TYPES.CustomerAdvanceRefund,
    customerId,
    customerName: ctx.customerName ?? null,
    customerCreditCurrency: currency,
    customerCreditAmount: amount,
    terminal,
  };
}

export async function submitCustomerAdvanceRefundWithAuthorization({
  submit,
  startWait,
  getIdempotencyKey = null,
  terminal = null,
} = {}) {
  if (typeof submit !== 'function' || typeof startWait !== 'function') {
    throw new Error('submitCustomerAdvanceRefundWithAuthorization requiere { submit, startWait }.');
  }

  const idempotencyKey = typeof getIdempotencyKey === 'function' ? (getIdempotencyKey() ?? null) : null;
  const attemptOptions = idempotencyKey ? { idempotencyKey } : {};

  try {
    const result = await submit(attemptOptions);
    return { ok: true, result };
  } catch (error) {
    if (!isCustomerAdvanceRefundAuthError(error)) throw error;

    const context = buildCustomerAdvanceRefundAuthorizationContext(
      extractCustomerAdvanceRefundAuthContext(error),
      { terminal: terminal ?? getWebTerminalLabel() }
    );

    if (!context) {
      return {
        ok: false,
        message: error?.message || 'La devolución en efectivo de un anticipo requiere autorización de un Administrador.',
      };
    }

    let retriedResult;
    let retried = false;
    try {
      const outcome = await startWait({
        context,
        retry: async (token) => {
          retriedResult = await submit({
            ...(idempotencyKey ? { idempotencyKey } : {}),
            authorizationToken: token,
          });
          retried = true;
          return retriedResult;
        },
      });

      if (outcome?.ok === true && retried) {
        return { ok: true, result: retriedResult };
      }

      if (outcome?.cancelled) return { ok: false, message: 'La autorización fue cancelada.' };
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
      return { ok: false, message: err2?.message || 'No se pudo iniciar la solicitud de autorización.' };
    }
  }
}
