import { api } from './api';
import { generateIdempotencyKey } from '../utils/idempotency.js';
import { normalizePaymentReference } from '../utils/paymentReference';

export const CUSTOMER_ADVANCE_REFUND_ACTION = 'CustomerAdvanceRefund';

export function buildCustomerCreditQuery(filter = {}) {
  const parts = [];
  const search = typeof filter.search === 'string' ? filter.search.trim() : '';
  if (search) parts.push(`search=${encodeURIComponent(search)}`);
  if (filter.status) parts.push(`status=${encodeURIComponent(filter.status)}`);
  if (filter.currency && filter.currency !== 'ALL') {
    parts.push(`currency=${encodeURIComponent(filter.currency)}`);
  }
  if (filter.page) parts.push(`page=${encodeURIComponent(filter.page)}`);
  if (filter.pageSize) parts.push(`pageSize=${encodeURIComponent(filter.pageSize)}`);
  return `/api/customer-credit${parts.length > 0 ? `?${parts.join('&')}` : ''}`;
}

export async function getCustomerCredits(filter = {}, signal) {
  return await api.get(buildCustomerCreditQuery(filter), signal);
}

export async function getCustomerCreditDetail(customerId, signal) {
  return await api.get(`/api/customer-credit/customers/${customerId}`, signal);
}

export async function getCustomerBalances(customerId, signal) {
  return await api.get(`/api/customer-credit/customers/${customerId}/balances`, signal);
}

function resolveAttemptIdempotencyKey(options, prefix) {
  const explicit = typeof options?.idempotencyKey === 'string' ? options.idempotencyKey.trim() : '';
  return explicit || generateIdempotencyKey(prefix);
}

/**
 * Reinicia la clave solo ante un rechazo 4xx confirmado del servidor;
 * los fallos de red (`status === 0` o ausente) y 5xx preservan la misma clave para reintento seguro.
 * @param {unknown} error
 * @returns {boolean}
 */
export function isConfirmedClientRejection(error) {
  const status = error?.status;
  if (status === null || status === undefined || status === '') return false;
  const numericStatus = Number(status);
  return Number.isFinite(numericStatus) && numericStatus >= 400 && numericStatus < 500;
}

/**
 * Ejecuta una mutación con clave idempotente estable por firma: resetea en éxito confirmado
 * o rechazo 4xx y conserva la clave ante fallos transitorios de red o 5xx.
 */
export async function executeIdempotentAttempt({
  holder,
  signature,
  submit,
  isCommitted = () => true,
}) {
  const idempotencyKey = holder.getKey(signature);
  try {
    const result = await submit(idempotencyKey);
    if (isCommitted(result)) {
      holder.reset();
    }
    return result;
  } catch (error) {
    if (isConfirmedClientRejection(error)) {
      holder.reset();
    }
    throw error;
  }
}

export async function registerCustomerAdvance(payload = {}, options = {}) {
  const key = resolveAttemptIdempotencyKey(options, 'adv-reg');
  return await api.post('/api/customer-credit/advances', {
    customerId: Number(payload.customerId),
    paymentMethodId: Number(payload.paymentMethodId),
    amount: Number(payload.amount),
    paymentReference: typeof payload.paymentReference === 'string' && payload.paymentReference.trim()
      ? payload.paymentReference.trim()
      : null,
    notes: typeof payload.notes === 'string' && payload.notes.trim() ? payload.notes.trim() : null,
    idempotencyKey: key,
  }, {
    headers: { 'Idempotency-Key': key },
  });
}

export async function voidCustomerAdvance(lotId, reason, options = {}) {
  const key = resolveAttemptIdempotencyKey(options, 'adv-void');
  return await api.post(`/api/customer-credit/advances/${lotId}/void`, {
    reason: (reason || '').trim(),
    idempotencyKey: key,
  }, {
    headers: { 'Idempotency-Key': key },
  });
}

export async function refundCustomerAdvanceCash(customerId, payload = {}, options = {}) {
  const key = resolveAttemptIdempotencyKey(options, 'adv-ref');
  const headers = { 'Idempotency-Key': key };
  if (options.authorizationToken) {
    headers['X-Authorization-Token'] = options.authorizationToken;
  }

  const normalizedReference = normalizePaymentReference(
    payload.paymentReference ?? payload.referenceNumber ?? payload.reference
  );
  return await api.post(`/api/customer-credit/customers/${customerId}/refund`, {
    currency: payload.currency,
    amount: Number(payload.amount),
    dispensedCashPaymentMethodId: payload.dispensedCashPaymentMethodId
      ? Number(payload.dispensedCashPaymentMethodId)
      : null,
    reason: (payload.reason || '').trim(),
    ...(normalizedReference ? { referenceNumber: normalizedReference } : {}),
    idempotencyKey: key,
  }, { headers });
}

export async function getCustomerAdvanceReceiptPdf(lotId, signal) {
  return await api.getBlob(`/api/customer-credit/advances/${lotId}/receipt`, signal);
}

export async function getCustomerAdvanceTicket(lotId, signal) {
  return await api.get(`/api/customer-credit/advances/${lotId}/ticket`, signal);
}

export async function getAdvanceExpirationDays(signal) {
  const res = await api.get('/api/customer-credit/settings/advance-expiration-days', signal);
  return Math.max(0, Number(res?.days ?? 0));
}

export async function setAdvanceExpirationDays(days) {
  const res = await api.post('/api/settings/advance-expiration-days', {
    days: Math.max(0, Math.floor(Number(days) || 0)),
  });
  return Math.max(0, Number(res?.days ?? days));
}

export function isCustomerAdvanceRefundAuthError(error) {
  return error?.authorizationAction === CUSTOMER_ADVANCE_REFUND_ACTION;
}

export function extractCustomerAdvanceRefundAuthContext(error) {
  if (!isCustomerAdvanceRefundAuthError(error)) return null;
  const raw = error?.body && typeof error.body === 'object' ? error.body.authorizationContext : null;
  if (!raw || typeof raw !== 'object') return null;
  return {
    customerId: Number.isFinite(Number(raw.customerId)) ? Number(raw.customerId) : null,
    customerName: typeof raw.customerName === 'string' ? raw.customerName : null,
    currency: typeof raw.currency === 'string' ? raw.currency : 'VES',
    amount: Number(raw.amount) || 0,
  };
}
