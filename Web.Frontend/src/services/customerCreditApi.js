import { api } from './api';

export const CUSTOMER_ADVANCE_REFUND_ACTION = 'CustomerAdvanceRefund';

function createAdvanceIdempotencyKey(prefix) {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  return `${prefix}-${Date.now()}-${Math.random().toString(36).substring(2, 9)}`;
}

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

export async function registerCustomerAdvance(payload = {}, options = {}) {
  const key = options.idempotencyKey || createAdvanceIdempotencyKey('adv-reg');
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
  const key = options.idempotencyKey || createAdvanceIdempotencyKey('adv-void');
  return await api.post(`/api/customer-credit/advances/${lotId}/void`, {
    reason: (reason || '').trim(),
    idempotencyKey: key,
  }, {
    headers: { 'Idempotency-Key': key },
  });
}

export async function refundCustomerAdvanceCash(customerId, payload = {}, options = {}) {
  const key = options.idempotencyKey || createAdvanceIdempotencyKey('adv-ref');
  const headers = { 'Idempotency-Key': key };
  if (options.authorizationToken) {
    headers['X-Authorization-Token'] = options.authorizationToken;
  }

  return await api.post(`/api/customer-credit/customers/${customerId}/refund`, {
    currency: payload.currency,
    amount: Number(payload.amount),
    dispensedCashPaymentMethodId: payload.dispensedCashPaymentMethodId
      ? Number(payload.dispensedCashPaymentMethodId)
      : null,
    reason: (payload.reason || '').trim(),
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
