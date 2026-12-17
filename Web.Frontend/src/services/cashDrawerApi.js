import { api } from './api';
import { generateIdempotencyKey } from '../utils/idempotency.js';
import { normalizePaymentReference } from '../utils/paymentReference';
import { MONETARY_MODE_SINGLE } from '../utils/monetaryProfile';

/**
 * 8.212-WU5: client contract for the per-physical-method drawer balances and the method-aware
 * cash advance. The server remains the authority for balance and commission validation.
 */
export async function getPhysicalMethodBalances(sessionId, signal) {
  if (!sessionId) return [];
  const rows = await api.get(
    `/api/cashdrawer/physical-method-balances?sessionId=${sessionId}`,
    signal
  );
  return Array.isArray(rows) ? rows : [];
}

export function buildCashAdvancePayload({
  sessionId,
  requestedAmountLocal,
  paymentMethodId,
  paymentMethodName,
  isTransfer,
  reference = null,
  paymentReference = null,
  referenceNumber = null,
  exchangeRate,
  mode,
  dispensedCashPaymentMethodId = null,
  dispensedAmount = null,
  receivedPaymentMethodId = null,
  cashierId = null,
  userName = null,
} = {}) {
  const rate = mode === MONETARY_MODE_SINGLE ? 1 : Number(exchangeRate);
  if (!Number.isFinite(rate) || rate <= 0) {
    throw new Error('No hay una tasa de cambio vigente. Sincronice o configure la tasa antes de continuar.');
  }

  const normalizedReference = normalizePaymentReference(reference ?? paymentReference ?? referenceNumber);
  const payload = {
    sessionId,
    requestedAmountLocal: Number(requestedAmountLocal) || 0,
    paymentMethodId,
    paymentMethodName: paymentMethodName || '',
    isTransfer: Boolean(isTransfer),
    exchangeRate: rate,
    cashierId,
    userName,
  };

  if (normalizedReference) {
    payload.referenceNumber = normalizedReference;
  }

  if (dispensedCashPaymentMethodId !== null && dispensedCashPaymentMethodId !== undefined) {
    payload.dispensedCashPaymentMethodId = dispensedCashPaymentMethodId;
    payload.dispensedAmount = Number(dispensedAmount) || 0;
    payload.receivedPaymentMethodId = receivedPaymentMethodId ?? paymentMethodId;
  }

  return payload;
}

export async function processCashAdvance(payload, options = {}) {
  const explicitKey = typeof options?.idempotencyKey === 'string' ? options.idempotencyKey.trim() : '';
  const idempotencyKey = explicitKey || generateIdempotencyKey('cash-adv');
  return await api.post('/api/cashdrawer/cash-advance', payload, {
    headers: { 'Idempotency-Key': idempotencyKey },
    ...(options?.signal ? { signal: options.signal } : {}),
  });
}

export function resolvePhysicalMethodBalance(method) {
  if (!method) return 0;

  if (method.currentBalance !== null && method.currentBalance !== undefined) {
    return Number(method.currentBalance) || 0;
  }

  const code = String(method.currencyCode || method.currency || '').trim().toUpperCase();
  if (code === 'USD' && method.amountUsd !== null && method.amountUsd !== undefined) {
    return Number(method.amountUsd) || 0;
  }
  if (method.amountBsS !== null && method.amountBsS !== undefined) {
    return Number(method.amountBsS) || 0;
  }
  if (method.amountUsd !== null && method.amountUsd !== undefined) {
    return Number(method.amountUsd) || 0;
  }

  return 0;
}

export function formatPhysicalMethodLabel(method) {
  const name = String(method?.name || '').trim() || 'Método físico';
  const code = String(method?.currencyCode || method?.currency || '').trim();
  if (!code) return name;

  const normalizedName = name.toLowerCase();
  const normalizedCode = code.toLowerCase();
  return normalizedName.includes(normalizedCode) ? name : `${name} (${code})`;
}

export function resolvePhysicalMethodSymbol(method) {
  return String(method?.currencySymbol || method?.currencyCode || method?.currency || '').trim();
}

export function formatPhysicalMethodAmount(method, amount) {
  const numeric = Number(amount ?? resolvePhysicalMethodBalance(method)) || 0;
  const symbol = resolvePhysicalMethodSymbol(method);
  const formatted = numeric.toLocaleString('es-VE', {
    minimumFractionDigits: 2,
    maximumFractionDigits: 2,
  });
  return symbol ? `${symbol} ${formatted}` : formatted;
}

export function resolveDispensedMethod(methods = [], selectedId) {
  const rows = Array.isArray(methods) ? methods : [];
  if (selectedId !== null && selectedId !== undefined && selectedId !== '') {
    const selected = rows.find((method) => String(method.paymentMethodId) === String(selectedId));
    if (selected) return selected;
  }

  if (rows.length === 1) return rows[0];
  return rows.find((method) => method.canDispense) || null;
}

export function validateDispensedBalance(method, requestedAmount) {
  if (!method) {
    return 'Seleccione el método físico que entrega el efectivo.';
  }

  if (method.isActive === false) {
    return `El método físico ${formatPhysicalMethodLabel(method)} no está activo para dispensar.`;
  }

  const requested = Number(requestedAmount) || 0;
  const balance = resolvePhysicalMethodBalance(method);
  if (requested > balance) {
    return `Existencia insuficiente en ${formatPhysicalMethodLabel(method)}: disponible ${formatPhysicalMethodAmount(method, balance)}, requerido ${formatPhysicalMethodAmount(method, requested)}.`;
  }

  return null;
}
