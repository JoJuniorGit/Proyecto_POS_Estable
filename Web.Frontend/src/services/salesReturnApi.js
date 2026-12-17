import { api } from './api';
import { generateIdempotencyKey } from '../utils/idempotency.js';
import { normalizePaymentReference } from '../utils/paymentReference';

export const SALES_RETURN_ACTION = 'SalesReturn';

// Wave 2 Money Refund: resolution 3 is the backend CxCDebtReductionWithCashRefund
// ("Devolución de dinero"); MoneyRefund is the Wave 2 client alias for the same value.
export const RETURN_RESOLUTION_TYPES = Object.freeze({
  StoreCredit: 0,
  MerchandiseExchange: 1,
  CxCDebtReductionOnly: 2,
  MoneyRefund: 3,
  CxCDebtReductionWithCashRefund: 3,
});

export const RETURN_REASON_OPTIONS = Object.freeze([
  { value: 0, label: 'Producto defectuoso o dañado' },
  { value: 1, label: 'Cambio de producto' },
  { value: 2, label: 'Error de compra del cliente' },
  { value: 3, label: 'Error de facturación / despacho' },
  { value: 4, label: 'Producto vencido' },
  { value: 5, label: 'Otro (especificar motivo)' },
]);

export async function getReturnableSale(saleId, signal) {
  return await api.get(`/api/sales-returns/sales/${saleId}/returnable`, signal);
}

export async function previewSalesReturn(saleId, payload = {}, signal) {
  const body = {
    reassignCustomerId: payload.reassignCustomerId ?? null,
    resolutionType: Number(payload.resolutionType ?? RETURN_RESOLUTION_TYPES.StoreCredit),
    items: Array.isArray(payload.items) ? payload.items : [],
  };
  // Money Refund (S5): payout fields travel only when a payout was selected, so
  // non-refund previews keep byte-identical bodies. The preview DTO carries no
  // refundCurrencyCode (it is re-derived server-side for the 403 hash).
  if (payload.refundPayoutMethodId != null) {
    body.refundPayoutMethodId = payload.refundPayoutMethodId;
  }
  if (payload.refundReferenceNumber != null) {
    body.refundReferenceNumber = normalizePaymentReference(payload.refundReferenceNumber) || null;
  }
  return await api.post(`/api/sales-returns/sales/${saleId}/preview`, body, { signal });
}

export async function executeSalesReturn(saleId, payload = {}, options = {}) {
  const key = options.idempotencyKey || payload.idempotencyKey || generateIdempotencyKey('ret-exec');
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

/**
 * 13A.5 / S15: reconciliación post-timeout. Devuelve la devolución más reciente creada dentro
 * de la ventana del intento incierto (tolerancia de 60s por desfase de relojes), o null.
 */
export function findReturnConfirmedAfterAttempt(returns, attemptStartedAtMs) {
  const rows = Array.isArray(returns) ? returns : (returns?.items || []);
  const threshold = Number(attemptStartedAtMs) - 60000;
  if (!Number.isFinite(threshold)) return null;

  return rows
    .map((row) => ({
      row,
      createdAt: new Date(row?.createdAtUtc ?? row?.createdAt).getTime(),
    }))
    .filter((entry) => Number.isFinite(entry.createdAt) && entry.createdAt >= threshold)
    .sort((a, b) => b.createdAt - a.createdAt)
    .map((entry) => entry.row)[0] ?? null;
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
        totalReturnedUsd: result.totalReturnedUsd || 0,
        cxcDebtReducedUsd: result.cxcDebtReducedUsd || 0,
        creditNoteGeneratedBsS: result.creditNoteGeneratedBsS || 0,
        creditLotReceiptNumber: result.creditLotReceiptNumber || null,
        items: result.items || [],
      };
    }
    return null;
  }
}
