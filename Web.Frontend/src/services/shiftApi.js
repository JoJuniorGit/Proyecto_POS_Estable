import { api } from './api';

/**
 * Valida el conteo USD opcional (>= 0). Vacío es válido: conserva el comportamiento previo.
 * @returns {string|null} error legible o null.
 */
export function validateActualClosingBalanceUsd(rawValue) {
  if (rawValue === null || rawValue === undefined) return null;
  if (typeof rawValue === 'string' && rawValue.trim().length === 0) return null;

  const amount = Number(rawValue);
  if (!Number.isFinite(amount) || amount < 0) {
    return 'Ingrese un conteo válido de efectivo USD (mayor o igual a cero) o déjelo vacío.';
  }

  return null;
}

function normalizeNextOpeningFund(value) {
  if (value === null || value === undefined
      || (typeof value === 'string' && value.trim().length === 0)) {
    return null;
  }
  const amount = Number(value);
  return Number.isFinite(amount) && amount >= 0 ? amount : null;
}

/**
 * Payload del cierre diario: el conteo USD solo viaja cuando fue informado. Omitirlo mantiene
 * intacto el contrato previo (retrocompatible con cierres sin arqueo USD).
 * Model A (S2): `nextOpeningFunds` is optional for legacy callers; when supplied,
 * blank funds travel as null and an explicit 0 stays 0.
 * S5 blind recount: `confirmDiscrepancy` and `notes` travel when supplied either in the
 * optional confirmation options or carried on the nextOpeningFunds object.
 */
export function buildCloseShiftPayload(
  declaredAmounts,
  actualClosingBalanceUsd,
  nextOpeningFunds,
  confirmationOptions = undefined
) {
  const payload = { declaredAmounts };

  if (validateActualClosingBalanceUsd(actualClosingBalanceUsd) === null
      && actualClosingBalanceUsd !== null
      && actualClosingBalanceUsd !== undefined
      && !(typeof actualClosingBalanceUsd === 'string' && actualClosingBalanceUsd.trim().length === 0)) {
    payload.actualClosingBalanceUsd = Number(actualClosingBalanceUsd);
  }

  const hasOpeningFundKeys = nextOpeningFunds !== undefined
    && nextOpeningFunds !== null
    && (nextOpeningFunds.nextOpeningFundLocal !== undefined
      || nextOpeningFunds.nextOpeningFundUsd !== undefined);
  if (hasOpeningFundKeys) {
    payload.nextOpeningFundLocal = normalizeNextOpeningFund(nextOpeningFunds.nextOpeningFundLocal);
    payload.nextOpeningFundUsd = normalizeNextOpeningFund(nextOpeningFunds.nextOpeningFundUsd);
  }

  const confirmationSource = confirmationOptions && typeof confirmationOptions === 'object'
    ? confirmationOptions
    : (nextOpeningFunds && typeof nextOpeningFunds === 'object' ? nextOpeningFunds : null);
  if (confirmationSource) {
    const notesProvided = confirmationSource.notes !== undefined && confirmationSource.notes !== null;
    if (confirmationSource.confirmDiscrepancy === true) {
      payload.confirmDiscrepancy = true;
    }
    if (confirmationSource.confirmDiscrepancy === true || notesProvided) {
      payload.notes = typeof confirmationSource.notes === 'string'
        ? confirmationSource.notes.trim()
        : String(confirmationSource.notes ?? '').trim();
    }
  }

  return payload;
}

/**
 * Envia el cierre ciego de turno enviando el arreglo de montos declarados
 * estrictamente en la moneda nativa de cada método de pago.
 * 13A.3 / S13: la Idempotency-Key permite recuperar el mismo Reporte Z (X-Cache-Lookup: HIT)
 * sin duplicar el cierre cuando la respuesta se pierde en la red.
 * S5: `confirmationOptions` is optional; legacy callers keep the previous signature.
 * @param {Array<{paymentMethodId: number, amount: number}>} declaredAmounts
 * @param {number|string|null|undefined} actualClosingBalanceUsd conteo USD opcional
 * @param {string|null} [idempotencyKey]
 * @param {{ nextOpeningFundLocal?: number|null, nextOpeningFundUsd?: number|null, confirmDiscrepancy?: boolean, notes?: string }} [nextOpeningFunds]
 * @param {{ confirmDiscrepancy?: boolean, notes?: string }} [confirmationOptions]
 */
export async function closeShift(
  declaredAmounts,
  actualClosingBalanceUsd,
  idempotencyKey = null,
  nextOpeningFunds = undefined,
  confirmationOptions = undefined
) {
  const payload = buildCloseShiftPayload(
    declaredAmounts,
    actualClosingBalanceUsd,
    nextOpeningFunds,
    confirmationOptions
  );
  const options = idempotencyKey
    ? { headers: { 'Idempotency-Key': idempotencyKey } }
    : {};
  return await api.post('/api/shifts/close', payload, options);
}

/**
 * Obtiene el reporte Z actual para recuperación en caso de turno cerrado.
 */
export async function getCurrentShiftReport() {
  return await api.get('/api/shifts/current/report');
}

/**
 * Normalizes the shift operational lock DTO (camelCase/PascalCase tolerant) so the UI always
 * works with booleans and null metadata even when there is no active session.
 */
export function normalizeShiftOperationalLocks(payload) {
  const source = payload && typeof payload === 'object' ? payload : {};
  const pick = (camel, pascal) => (source[camel] !== undefined ? source[camel] : source[pascal]);
  return {
    sessionId: pick('sessionId', 'SessionId') ?? null,
    isCashOperationsLocked: pick('isCashOperationsLocked', 'IsCashOperationsLocked') === true,
    cashLockedAtUtc: pick('cashLockedAtUtc', 'CashLockedAtUtc') ?? null,
    cashLockedByUserId: pick('cashLockedByUserId', 'CashLockedByUserId') ?? null,
    cashLockedByName: pick('cashLockedByName', 'CashLockedByName') ?? null,
    isSalesLocked: pick('isSalesLocked', 'IsSalesLocked') === true,
    salesLockedAtUtc: pick('salesLockedAtUtc', 'SalesLockedAtUtc') ?? null,
    salesLockedByUserId: pick('salesLockedByUserId', 'SalesLockedByUserId') ?? null,
    salesLockedByName: pick('salesLockedByName', 'SalesLockedByName') ?? null,
  };
}

/**
 * Canonical shift-scoped lock state used by Caja, Cierre, POS and Checkout. With no active
 * session the backend returns sessionId null and both flags false.
 */
export async function getCurrentShiftOperationalLocks() {
  const data = await api.get('/api/shifts/current/locks');
  return normalizeShiftOperationalLocks(data);
}

/**
 * Locks or unlocks cash operations / system sales for the active shift. Manual unlock is
 * Admin-only and requires a non-empty reason; the server remains the authority.
 */
export async function setCurrentShiftOperationalLock({ lockType, locked, reason = null } = {}) {
  const data = await api.post('/api/shifts/current/operational-locks', {
    lockType,
    locked: locked === true,
    reason: reason === undefined ? null : reason,
  });
  return normalizeShiftOperationalLocks(data);
}

/**
 * Blind metadata of payment methods with opening float or shift activity: identity, currency,
 * isCash/hasActivity, active exchange rate and tolerances. The pre-close form never receives
 * expected amounts (blind closure).
 */
export async function getCurrentShiftPaymentMethods() {
  return await api.get('/api/shifts/current/payment-methods');
}

/**
 * Previsualización del cierre diario: totales esperados (no visibles en el cierre ciego web) y
 * devoluciones separadas (refundsSummary / electronicRefunds / refundItems).
 * @param {string|Date} [dateUtc]
 */
export async function getDailyClosurePreview(dateUtc = new Date().toISOString()) {
  const dateValue = dateUtc instanceof Date ? dateUtc.toISOString() : String(dateUtc);
  return await api.get(`/api/dailyclosure/preview?dateUtc=${encodeURIComponent(dateValue)}`);
}

/**
 * Obtiene un reporte Z por ID de turno.
 */
export async function getShiftReportById(shiftId) {
  return await api.get(`/api/shifts/${shiftId}/report`);
}

/**
 * Model A (S4): Admin-only per-user breakdown of a daily closure. The caller
 * must only invoke these for Admin users; the server remains the authority.
 */
export async function getDailyClosureCashierBreakdown(closureId, signal) {
  return await api.get(`/api/dailyclosure/${closureId}/cashier-breakdown`, signal);
}

export async function getDailyClosureCashierBreakdownByDate(date, signal) {
  const dateValue = date instanceof Date ? date.toISOString().slice(0, 10) : String(date);
  return await api.get(
    `/api/dailyclosure/by-date/cashier-breakdown?date=${encodeURIComponent(dateValue)}`,
    signal
  );
}
