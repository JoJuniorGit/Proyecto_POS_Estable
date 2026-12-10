import { api } from './api';
import { generateIdempotencyKey } from '../utils/idempotency.js';
import { getClaimTerminalLabel } from '../utils/claimSession.js';
import { AUTHORIZATION_ACTION_TYPES } from './authorizationHub.js';

/**
 * 8.187-T5 (Paso 11/12, F4, S1-S7): cliente HTTP del crédito CxC en el POS web.
 *
 * Espeja el contrato del backend y del cliente WPF (T4): la tasa del abono la resuelve el
 * servidor desde la fuente BCV cacheada y la UI solo consume montos/estados. Acá NO se
 * implementa política de cupo, mora ni redondeo fiscal: el servidor es la única autoridad.
 */

export const CREDIT_OVER_LIMIT_ACTION = 'CreditOverLimit';

/**
 * Perfil crediticio del cliente: cupo, deuda, disponible, utilización y mora en tiempo real.
 * Cliente inexistente → 404 (ApiError).
 */
export async function getCreditProfile(customerId, signal) {
  return await api.get(`/api/sales/customers/${customerId}/credit-profile`, signal);
}

/**
 * Escritura administrativa del perfil (solo Admin/Manager en el backend). `creditStatus` viaja
 * como int del enum (Active=0 / ManuallyBlocked=2); SuspendedByMora es administrado por el
 * sistema y el servidor lo rechaza con 400.
 */
export async function updateCreditProfile(customerId, profile) {
  const notes = typeof profile?.creditNotes === 'string' ? profile.creditNotes.trim() : '';
  return await api.put(`/api/sales/customers/${customerId}/credit-profile`, {
    isCreditEnabled: Boolean(profile?.isCreditEnabled),
    creditLimitUSD: Number(profile?.creditLimitUSD) || 0,
    paymentTermDays: Number(profile?.paymentTermDays) || 0,
    creditGraceDays: Number(profile?.creditGraceDays) || 0,
    creditNotes: notes.length > 0 ? notes : null,
    creditStatus: Number(profile?.creditStatus) || 0,
  });
}

/**
 * Estado de cuenta dual del cliente: perfil + cartera completa con equivalente Bs.S del día +
 * historial de abonos con el diferencial cambiario realizado. Cliente inexistente → 404.
 */
export async function getCreditStatement(customerId, signal) {
  return await api.get(`/api/sales/customers/${customerId}/credit-statement`, signal);
}

/**
 * Construye la query de la cartera global con los mismos filtros del cliente WPF: `customerId`,
 * `status` (nombre del enum), `overdueOnly` (mora dinámica) y `search` (cliente/cédula/factura).
 * Los filtros vacíos se omiten para no ensuciar la URL.
 * @param {{customerId?: number|null, status?: string|null, overdueOnly?: boolean, search?: string|null}} filter
 * @returns {string}
 */
export function buildCreditReceivablesQuery(filter = {}) {
  const parts = [];

  if (filter.customerId !== null && filter.customerId !== undefined && filter.customerId !== '') {
    parts.push(`customerId=${encodeURIComponent(filter.customerId)}`);
  }

  const status = typeof filter.status === 'string' ? filter.status.trim() : '';
  if (status) {
    parts.push(`status=${encodeURIComponent(status)}`);
  }

  if (filter.overdueOnly === true) {
    parts.push('overdueOnly=true');
  }

  const search = typeof filter.search === 'string' ? filter.search.trim() : '';
  if (search) {
    parts.push(`search=${encodeURIComponent(search)}`);
  }

  if (filter.page) {
    parts.push(`page=${encodeURIComponent(filter.page)}`);
  }

  if (filter.pageSize) {
    parts.push(`pageSize=${encodeURIComponent(filter.pageSize)}`);
  }

  return `/api/sales/credit-receivables${parts.length > 0 ? `?${parts.join('&')}` : ''}`;
}

/**
 * Cartera global de cuentas por cobrar con filtros y totales abiertos/vencidos del conjunto
 * filtrado, más la tasa efectiva del día usada para la proyección Bs.S.
 */
export async function getCreditReceivables(filter = {}, signal) {
  return await api.get(buildCreditReceivablesQuery(filter), signal);
}

/**
 * Cierra una venta a crédito (total o mixta): los pagos iniciales que se informen atraviesan el
 * mismo camino del contado; el remanente no cubierto se financia como Cuenta por Cobrar. El
 * `authorizationToken` (flujo de espera) es opcional y viaja en X-Authorization-Token; la
 * clave de idempotencia se genera automáticamente o se provee y viaja en header y body.
 * @returns {Promise<number>} Número de factura
 */
export async function completeCreditSale(saleId, { exchangeRate, payments = [], cashierId = null, authorizationToken = null, idempotencyKey = null } = {}) {
  const key = idempotencyKey || generateIdempotencyKey('credit-complete');
  const headers = { 'Idempotency-Key': key };
  if (authorizationToken) {
    headers['X-Authorization-Token'] = authorizationToken;
  }
  return await api.post(`/api/sales/${saleId}/complete-credit`, {
    exchangeRate,
    cashierId,
    payments,
    idempotencyKey: key,
  }, { headers });
}

function describeCreditOverLimitSettlement(outcome = {}) {
  if (outcome?.cancelled) return 'La autorización de sobregiro fue cancelada.';
  if (outcome?.outcome === 'rejected') {
    return outcome.reason
      ? `La autorización de sobregiro fue rechazada: ${outcome.reason}`
      : 'La autorización de sobregiro fue rechazada.';
  }
  if (outcome?.outcome === 'expired') {
    return 'La solicitud de autorización expiró. Intente nuevamente.';
  }
  return 'No se pudo completar la venta a crédito autorizada.';
}

/**
 * Cierra una venta a crédito; si el backend responde 403 CreditOverLimit, abre el flujo de
 * espera bloqueante vía `startWait({ context, retry })` y reintenta con X-Authorization-Token
 * reutilizando exactamente la misma Idempotency-Key del intento original.
 */
export async function completeCreditSaleWithAuthorization({
  saleId,
  exchangeRate,
  payments = [],
  cashierId = null,
  idempotencyKey = null,
  customerId = null,
  customerName = null,
  fallbackFinancedUSD = 0,
  fallbackAvailableCreditUSD = 0,
  startWait = null,
  completeFn = completeCreditSale,
}) {
  const key = idempotencyKey || generateIdempotencyKey('credit-complete');

  try {
    const invoiceNumber = await completeFn(saleId, {
      exchangeRate,
      payments,
      cashierId,
      idempotencyKey: key,
    });
    return { ok: true, invoiceNumber };
  } catch (err) {
    if (!isCreditOverLimitError(err)) {
      return { ok: false, error: err, message: err?.message || 'Ocurrió un error al registrar la venta a crédito.' };
    }

    const ctx = extractCreditOverLimitContext(err);
    if (typeof startWait !== 'function') {
      return {
        ok: false,
        error: err,
        overLimitContext: ctx,
        message: err?.message || 'Se requiere autorización de un Administrador o Supervisor.',
      };
    }

    const authContext = {
      actionType: AUTHORIZATION_ACTION_TYPES.CreditOverLimit,
      saleId: ctx?.saleId ?? saleId,
      customerId: ctx?.customerId ?? customerId,
      customerName: ctx?.customerName ?? customerName,
      financedUSD: ctx?.financedUSD ?? fallbackFinancedUSD,
      availableCreditUSD: ctx?.availableCreditUSD ?? fallbackAvailableCreditUSD,
      terminal: getClaimTerminalLabel(),
    };

    try {
      let authorizedInvoice = null;
      const outcome = await startWait({
        context: authContext,
        retry: async (token) => {
          authorizedInvoice = await completeFn(saleId, {
            exchangeRate,
            payments,
            cashierId,
            authorizationToken: token,
            idempotencyKey: key,
          });
          return authorizedInvoice;
        },
      });

      if (outcome?.ok === true && authorizedInvoice != null) {
        return { ok: true, invoiceNumber: authorizedInvoice };
      }

      return { ok: false, message: describeCreditOverLimitSettlement(outcome) };
    } catch (authErr) {
      return { ok: false, error: authErr, message: authErr?.message || 'No se pudo iniciar la solicitud de autorización.' };
    }
  }
}

/**
 * Registra un abono CxC. El monto se expresa en USD (la deuda está denominada en USD) y la tasa
 * la resuelve el servidor; `receivableIds` vacío/nulo ⇒ FIFO de cartera, con valores ⇒ imputación
 * explícita en el orden informado. La clave de idempotencia viaja en el cuerpo y en el header
 * (mismo contrato del cliente WPF): un reintento replica el abono sin nuevos movimientos.
 */
export async function registerCreditPayment(payment, idempotencyKey = null, { claimToken = null } = {}) {
  const key = idempotencyKey || generateIdempotencyKey('credit-pay');
  const receivableIds = Array.isArray(payment?.receivableIds) && payment.receivableIds.length > 0
    ? payment.receivableIds
    : null;

  const headers = { 'Idempotency-Key': key };
  if (claimToken) {
    headers['X-Claim-Token'] = claimToken;
  }

  const body = {
    customerId: payment?.customerId,
    amountUSD: payment?.amountUSD,
    paymentMethodId: payment?.paymentMethodId ?? 0,
    referenceNumber: payment?.referenceNumber ?? null,
    receivableIds,
    idempotencyKey: key,
  };
  if (Number(payment?.amountLocal) > 0) {
    body.amountLocal = payment.amountLocal;
  }
  if (payment?.customerCreditCurrency) {
    body.customerCreditCurrency = payment.customerCreditCurrency;
  }
  if (Array.isArray(payment?.payments) && payment.payments.length > 0) {
    body.payments = payment.payments;
  }

  return await api.post('/api/sales/credit-payments', body, {
    headers,
  });
}

export async function voidCreditPayment(paymentId, reason, idempotencyKey = null) {
  const key = idempotencyKey || generateIdempotencyKey('credit-void');
  return await api.post(`/api/sales/credit-payments/${paymentId}/void`, {
    reason: (reason || '').trim(),
  }, {
    headers: { 'Idempotency-Key': key },
  });
}

/**
 * Anula una venta a crédito SIN abonos: restituye stock y cupo, sin movimientos de caja. Con
 * abonos previos el servidor responde 409 y el camino correcto es la devolución.
 */
export async function cancelCreditSale(saleId, reason = null, { claimToken = null } = {}) {
  const trimmed = typeof reason === 'string' ? reason.trim() : '';
  const headers = claimToken ? { 'X-Claim-Token': claimToken } : undefined;
  return await api.post(`/api/sales/${saleId}/credit-cancel`, {
    reason: trimmed.length > 0 ? trimmed : null,
  }, headers ? { headers } : {});
}

/**
 * Registra la devolución total o parcial de una venta a crédito. El valor por línea lo calcula
 * el servidor sobre la base efectiva; la clave de idempotencia viaja en cuerpo y header.
 * @param {number} saleId
 * @param {{items: Array<{saleItemId: number, quantity: number}>, reason?: string|null}} payload
 * @param {string|null} [idempotencyKey]
 * @param {{ claimToken?: string|null }} [options]
 */
export async function registerCreditReturn(saleId, payload = {}, idempotencyKey = null, { claimToken = null } = {}) {
  const key = idempotencyKey || generateIdempotencyKey('credit-ret');
  const trimmed = typeof payload.reason === 'string' ? payload.reason.trim() : '';
  const headers = { 'Idempotency-Key': key };
  if (claimToken) {
    headers['X-Claim-Token'] = claimToken;
  }

  return await api.post(`/api/sales/${saleId}/credit-return`, {
    items: (payload.items || []).map((item) => ({
      saleItemId: item.saleItemId,
      quantity: item.quantity,
    })),
    reason: trimmed.length > 0 ? trimmed : null,
    idempotencyKey: key,
  }, {
    headers,
  });
}

export async function claimCustomerCredit(customerId, { action = 'Management', takeover = false, reason = null } = {}) {
  return await api.post(
    `/api/sales/customers/${customerId}/credit-claim?force=${takeover ? 'true' : 'false'}`,
    { action, takeover, reason }
  );
}

export async function heartbeatCustomerCredit(customerId, claimToken = null) {
  const headers = claimToken ? { 'X-Claim-Token': claimToken } : undefined;
  return await api.post(
    `/api/sales/customers/${customerId}/credit-heartbeat`,
    claimToken ? { claimToken } : {},
    headers ? { headers } : {}
  );
}

export async function releaseCustomerCredit(customerId, { claimToken = null, force = false, reason = null } = {}) {
  const headers = claimToken ? { 'X-Claim-Token': claimToken } : undefined;
  return await api.post(
    `/api/sales/customers/${customerId}/credit-release?force=${force ? 'true' : 'false'}`,
    { claimToken: claimToken || null, reason },
    headers ? { headers } : {}
  );
}

/**
 * Comprobante de venta a crédito (documento de entrega) como PDF. Solo existe para ventas con
 * obligación CxC (400 si la venta no es a crédito; 404 si no existe).
 */
export async function getCreditSaleReceipt(saleId, signal) {
  return await api.getBlob(`/api/sales/${saleId}/credit-receipt`, signal);
}

/** Comprobante de abono / recibo de pago como PDF (saldo anterior/nuevo, tasa y FX del cobro). */
export async function getCreditPaymentReceipt(paymentId, signal) {
  return await api.getBlob(`/api/sales/credit-payments/${paymentId}/receipt`, signal);
}

/** true cuando el 403 del backend es el gate de sobregiro de cupo (CreditOverLimit). */
export function isCreditOverLimitError(error) {
  return error?.authorizationAction === CREDIT_OVER_LIMIT_ACTION;
}

/**
 * Contexto exacto del 403 de sobregiro (authorizationContext del ProblemDetails): cliente,
 * venta, monto financiado y crédito disponible. Null si el error no es CreditOverLimit.
 * @returns {{saleId: number|null, customerId: number|null, customerName: string|null, financedUSD: number, availableCreditUSD: number}|null}
 */
export function extractCreditOverLimitContext(error) {
  if (!isCreditOverLimitError(error)) return null;

  const raw = error?.body && typeof error.body === 'object' ? error.body.authorizationContext : null;
  if (!raw || typeof raw !== 'object') return null;

  const financedUSD = Number(raw.financedUSD);
  const availableCreditUSD = Number(raw.availableCreditUSD);

  return {
    saleId: Number.isFinite(Number(raw.saleId)) ? Number(raw.saleId) : null,
    customerId: Number.isFinite(Number(raw.customerId)) ? Number(raw.customerId) : null,
    customerName: typeof raw.customerName === 'string' ? raw.customerName : null,
    financedUSD: Number.isFinite(financedUSD) ? financedUSD : 0,
    availableCreditUSD: Number.isFinite(availableCreditUSD) ? availableCreditUSD : 0,
  };
}

/**
 * CxC (Deudas Pagadas): query server-side del historial realizado. Fechas ISO locales,
 * método y búsqueda; la paginación es 1-based.
 */
export function buildPaidReceivablesQuery(path, filter = {}) {
  const parts = [];
  const search = typeof filter.search === 'string' ? filter.search.trim() : '';
  if (search) parts.push(`search=${encodeURIComponent(search)}`);
  if (filter.paidFrom) parts.push(`paidFrom=${encodeURIComponent(filter.paidFrom)}`);
  if (filter.paidTo) parts.push(`paidTo=${encodeURIComponent(filter.paidTo)}`);
  if (filter.paymentMethodId !== null && filter.paymentMethodId !== undefined && filter.paymentMethodId !== '') {
    parts.push(`paymentMethodId=${encodeURIComponent(filter.paymentMethodId)}`);
  }
  if (filter.page) parts.push(`page=${encodeURIComponent(filter.page)}`);
  if (filter.pageSize) parts.push(`pageSize=${encodeURIComponent(filter.pageSize)}`);
  return `${path}${parts.length > 0 ? `?${parts.join('&')}` : ''}`;
}

/** Listado paginado de deudas 100% pagadas con KPIs realizados. */
export async function getPaidReceivables(filter = {}, signal) {
  return await api.get(buildPaidReceivablesQuery('/api/receivables/paid', filter), signal);
}

/** Cronología de abonos de una obligación (pagada o parcial) con tasas congeladas. */
export async function getReceivablePaymentTimeline(obligationId, signal) {
  return await api.get(`/api/receivables/${obligationId}/payments`, signal);
}

/** Bitácora plana de abonos de deudas pagadas, con imputaciones para evitar doble conteo. */
export async function getPaidReceivablePayments(filter = {}, signal) {
  return await api.get(buildPaidReceivablesQuery('/api/receivables/paid/payments', filter), signal);
}

/** Exportación server-side del historial filtrado (csv, xlsx, pdf). */
export async function getPaidReceivablesExport(filter = {}, mode = 'invoice', format = 'csv', signal) {
  const path = buildPaidReceivablesQuery('/api/receivables/paid/export', { ...filter, page: null, pageSize: null });
  const separator = path.includes('?') ? '&' : '?';
  return await api.getBlob(`${path}${separator}format=${encodeURIComponent(format)}&mode=${encodeURIComponent(mode)}`, signal);
}

/** Constancia de cancelación / estado de cuenta saldado en PDF. */
export async function getReceivableStatementPdf(obligationId, signal) {
  return await api.getBlob(`/api/receivables/${obligationId}/payments/pdf`, signal);
}
