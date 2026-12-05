import { api } from './api';

export const SALES_RETURN_ACTION = 'SalesReturn';

export const RETURN_RESOLUTION_TYPES = Object.freeze({
  StoreCredit: 0,
  MerchandiseExchange: 1,
  CxCDebtReductionOnly: 2,
});

export const RETURN_REASON_OPTIONS = Object.freeze([
  { value: 0, label: 'Producto defectuoso o dañado' },
  { value: 1, label: 'Cambio de producto' },
  { value: 2, label: 'Error de compra del cliente' },
  { value: 3, label: 'Error de facturación / despacho' },
  { value: 4, label: 'Producto vencido' },
  { value: 5, label: 'Otro (especificar motivo)' },
]);

export function createReturnIdempotencyKey(prefix = 'ret-exec') {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return `${prefix}-${crypto.randomUUID()}`;
  }
  return `${prefix}-${Date.now()}-${Math.random().toString(36).substring(2, 9)}`;
}

export async function getReturnableSale(saleId, signal) {
  return await api.get(`/api/sales-returns/sales/${saleId}/returnable`, signal);
}

export async function previewSalesReturn(saleId, payload = {}, signal) {
  return await api.post(`/api/sales-returns/sales/${saleId}/preview`, {
    reassignCustomerId: payload.reassignCustomerId ?? null,
    resolutionType: Number(payload.resolutionType ?? RETURN_RESOLUTION_TYPES.StoreCredit),
    items: Array.isArray(payload.items) ? payload.items : [],
  }, { signal });
}

export async function executeSalesReturn(saleId, payload = {}, options = {}) {
  const key = options.idempotencyKey || payload.idempotencyKey || createReturnIdempotencyKey();
  const headers = { 'Idempotency-Key': key };

  if (options.authorizationToken) {
    headers['X-Authorization-Token'] = String(options.authorizationToken).trim();
  }
  if (options.claimToken) {
    headers['X-Claim-Token'] = String(options.claimToken).trim();
  }
  if (options.claimSession) {
    headers['X-Claim-Session'] = String(options.claimSession).trim();
  }
  if (options.requireActiveClaim) {
    headers['X-Require-Active-Claim'] = 'true';
  }

  return await api.post(`/api/sales-returns/sales/${saleId}`, {
    ...payload,
    idempotencyKey: key,
  }, { headers });
}

export async function getReturnsForSale(saleId, signal) {
  return await api.get(`/api/sales-returns/sales/${saleId}`, signal);
}

export async function getReturnById(returnId, signal) {
  return await api.get(`/api/sales-returns/${returnId}`, signal);
}

export async function getReturnTicket(returnId, signal) {
  return await api.get(`/api/sales-returns/${returnId}/ticket`, signal);
}

export async function getReturnReceiptPdf(returnId, signal) {
  return await api.getBlob(`/api/sales-returns/${returnId}/receipt`, signal);
}

export async function getReturnWindowDays(signal) {
  const res = await api.get('/api/settings/return-window-days', signal);
  return Math.max(0, Number(res?.days ?? 0));
}

export async function setReturnWindowDays(days) {
  const res = await api.post('/api/settings/return-window-days', {
    days: Math.max(0, Math.floor(Number(days) || 0)),
  });
  return Math.max(0, Number(res?.days ?? days));
}

export async function resolveReturnTicket(result) {
  const id = result?.id ?? result?.returnId;
  if (!id) return null;
  try {
    return await getReturnTicket(id);
  } catch {
    if (result?.returnNumber) {
      return {
        returnId: id,
        returnNumber: result.returnNumber,
        originalOrderId: result.originalOrderId,
        originalInvoiceNumber: result.originalInvoiceNumber,
        createdAtUtc: result.createdAtUtc,
        cashierName: result.createdByUserName || 'Sistema',
        authorizerName: result.authorizedByUserName || null,
        customerName: result.customerName || 'CLIENTE GENERAL',
        customerCedula: result.customerCedula || 'V-00000000',
        reasonLabel: result.reasonLabel || '',
        notes: result.notes || null,
        resolutionLabel: result.resolutionLabel || '',
        exchangeInvoiceNumber: result.exchangeInvoiceNumber || null,
        totalReturnedBsS: result.totalReturnedBsS || 0,
        cxcDebtReducedUsd: result.cxcDebtReducedUsd || 0,
        creditNoteGeneratedBsS: result.creditNoteGeneratedBsS || 0,
        creditLotReceiptNumber: result.creditLotReceiptNumber || null,
        items: result.items || [],
      };
    }
    return null;
  }
}
