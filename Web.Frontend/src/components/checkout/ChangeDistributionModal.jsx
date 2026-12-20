import { useEffect, useMemo, useRef, useState } from 'react';
import { ArrowLeftRight, Info, Trash2, X } from 'lucide-react';
import Modal from '../ui/Modal';
import { amountToCents, formatNumberEs } from '../../utils/formatters';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import { bsToUsd, roundBs, roundUsd } from '../../utils/money';
import { makeUid } from '../../utils/idempotency.js';
import {
  normalizeOptionalPaymentReference,
  normalizePaymentReference,
  sanitizePaymentReferenceInput,
  validatePaymentReference,
} from '../../utils/paymentReference';
import { displayCurrencyCode, normalizeCurrencyCode } from '../../utils/monetaryProfile';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { SHIFT_LOCK_MESSAGES } from '../../hooks/useShiftOperationalLocks';
import './ChangeDistributionModal.css';

/**
 * Tolerancias de vuelto (Block A):
 * - Piernas electrónicas / USD y cualquier combinación sin efectivo físico Bs.S: exacto a 0.01
 *   en la moneda nativa (0.01 USD equivale a 0.01 × tasa en Bs.S).
 * - Solo efectivo físico Bs.S: hasta `CashBsSSettlementToleranceBsS` (default 1.00 Bs.S) de
 *   faltante de redondeo.
 */
export const CHANGE_EXACT_TOLERANCE_BS_S = 0.01;
export const CHANGE_EXACT_TOLERANCE_USD = 0.01;
export const DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S = 1.0;

const MINOR_ROUNDING_EPSILON_BS_S = 0.000001;
const VALID_METHODS_CURRENCY_USD = 'USD';
const DEFAULT_LOCAL_CURRENCY = 'VES';

function normalizeLocalCode(localCurrencyCode) {
  return normalizeCurrencyCode(localCurrencyCode) || DEFAULT_LOCAL_CURRENCY;
}

/**
 * Moneda nativa de un método de pago según su campo `currency`; los métodos legacy sin moneda
 * caen a la moneda local del perfil.
 * @param {object | null | undefined} method
 * @param {string} [localCurrencyCode]
 * @returns {string}
 */
export function resolveChangeMethodCurrency(method, localCurrencyCode = DEFAULT_LOCAL_CURRENCY) {
  const localCode = normalizeLocalCode(localCurrencyCode);
  return normalizeCurrencyCode(method?.currency) || localCode;
}

/**
 * Moneda efectiva de un pago tendido: usa la moneda explícita del pago (incluido el bolsillo de
 * saldo a favor), luego la del método por `methodId`, y por último la convención histórica de
 * montos (solo `amountUsd` > 0 => USD; caso contrario local).
 * @param {object} payment
 * @param {{ localCurrencyCode?: string, methods?: Array }} [options]
 * @returns {string}
 */
export function resolvePaymentCurrencyCode(payment, { localCurrencyCode = DEFAULT_LOCAL_CURRENCY, methods = [] } = {}) {
  const localCode = normalizeLocalCode(localCurrencyCode);
  if (!payment || typeof payment !== 'object') return localCode;

  const explicit = normalizeCurrencyCode(
    payment.customerCreditCurrency ?? payment.currency ?? payment.methodCurrency
  );
  if (explicit) return explicit;

  const methodId = payment.methodId ?? payment.paymentMethodId;
  const matchedMethod = (Array.isArray(methods) ? methods : [])
    .find((method) => method && String(method.id) === String(methodId));
  const methodCurrency = normalizeCurrencyCode(matchedMethod?.currency);
  if (methodCurrency) return methodCurrency;

  const hasLocalAmount = Number(payment.amountBsS) > 0;
  const hasUsdAmount = Number(payment.amountUsd) > 0;
  if (hasUsdAmount && !hasLocalAmount) return VALID_METHODS_CURRENCY_USD;
  return localCode;
}

/**
 * Determina si TODOS los pagos tendidos son en moneda local (Bs.S/VES en el perfil estándar).
 * Cualquier pago en USD o moneda no local devuelve false.
 * @param {Array} payments
 * @param {string} [localCurrencyCode]
 * @param {Array} [methods]
 * @returns {boolean}
 */
export function arePaymentsBsSOnly(payments = [], localCurrencyCode = DEFAULT_LOCAL_CURRENCY, methods = []) {
  const localCode = normalizeLocalCode(localCurrencyCode);
  const list = Array.isArray(payments) ? payments : [];
  return list.every(
    (payment) => resolvePaymentCurrencyCode(payment, { localCurrencyCode: localCode, methods }) === localCode
  );
}

/**
 * Filtra los métodos activos que pueden entregar vuelto según la regla de moneda:
 * - Venta pagada solo en Bs.S/local: únicamente métodos activos en moneda local (físicos y electrónicos).
 * - Venta con USD o mixta: todos los métodos activos en USD y en moneda local (físicos y electrónicos).
 * Los métodos inactivos, eliminados o con `allowForChange: false` quedan fuera siempre; un campo
 * ausente se interpreta como true (default de la entidad). Con la caja bloqueada, se excluyen los
 * métodos físicos.
 * @param {{ methods?: Array, payments?: Array, paymentsAreBsSOnly?: boolean, localCurrencyCode?: string, cashOperationsLocked?: boolean }} [options]
 * @returns {Array}
 */
export function filterChangeMethods({
  methods = [],
  payments = [],
  paymentsAreBsSOnly: onlyLocalOverride,
  localCurrencyCode = DEFAULT_LOCAL_CURRENCY,
  cashOperationsLocked = false,
} = {}) {
  const localCode = normalizeLocalCode(localCurrencyCode);
  const activeMethods = (Array.isArray(methods) ? methods : []).filter(
    (method) => method
      && method.isActive !== false
      && method.isDeleted !== true
      && method.allowForChange !== false
  );
  const onlyLocal = typeof onlyLocalOverride === 'boolean'
    ? onlyLocalOverride
    : arePaymentsBsSOnly(payments, localCode, activeMethods);

  const eligibleMethods = activeMethods.filter((method) => {
    const currency = resolveChangeMethodCurrency(method, localCode);
    if (onlyLocal) return currency === localCode;
    return currency === VALID_METHODS_CURRENCY_USD || currency === localCode;
  });
  if (!cashOperationsLocked) return eligibleMethods;
  return eligibleMethods.filter((method) => method.isCash !== true);
}

/**
 * Decide si el cobro debe abrir el modal de distribución de vuelto.
 * Siempre se abre cuando hay vuelto por entregar, incluso en pagos solo en moneda local.
 * @param {{ hasChangeDue?: boolean }} [options]
 * @returns {boolean}
 */
export function shouldOpenChangeDistribution({ hasChangeDue = false } = {}) {
  return Boolean(hasChangeDue);
}

/**
 * Indica si una pierna de vuelto es efectivo físico en la moneda local Bs.S (VES).
 * @param {object | null | undefined} leg
 * @param {string} [localCurrencyCode]
 * @returns {boolean}
 */
export function isPhysicalBsSCashLeg(leg, localCurrencyCode = DEFAULT_LOCAL_CURRENCY) {
  const localCode = normalizeLocalCode(localCurrencyCode);
  if (localCode !== 'VES') return false;
  const legCurrency = normalizeCurrencyCode(leg?.currencyCode) || localCode;
  return Boolean(leg?.isCash) && legCurrency === 'VES';
}

/**
 * True solo si todas las piernas de vuelto son efectivo físico Bs.S.
 * @param {Array} legs
 * @param {string} [localCurrencyCode]
 * @returns {boolean}
 */
export function legsUseOnlyPhysicalBsSCash(legs = [], localCurrencyCode = DEFAULT_LOCAL_CURRENCY) {
  const list = Array.isArray(legs) ? legs : [];
  return list.length > 0 && list.every((leg) => isPhysicalBsSCashLeg(leg, localCurrencyCode));
}

/**
 * Tolerancia de faltante permitida para la asignación de vuelto, en Bs.S.
 * @param {{ legs?: Array, localCurrencyCode?: string, cashBsSSettlementToleranceBsS?: number }} [options]
 * @returns {number}
 */
export function resolveChangeToleranceBsS({
  legs = [],
  localCurrencyCode = DEFAULT_LOCAL_CURRENCY,
  cashBsSSettlementToleranceBsS,
} = {}) {
  const parsedCashTolerance = Number(cashBsSSettlementToleranceBsS);
  const cashTolerance = Number.isFinite(parsedCashTolerance) && parsedCashTolerance >= 0
    ? roundBs(parsedCashTolerance)
    : DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S;
  return legsUseOnlyPhysicalBsSCash(legs, normalizeLocalCode(localCurrencyCode))
    ? cashTolerance
    : CHANGE_EXACT_TOLERANCE_BS_S;
}

/**
 * Parsea el monto decimal capturado para una pierna de vuelto (coma o punto, 2 decimales).
 * @param {string} amountText
 * @param {{ isUsd?: boolean }} [options]
 * @returns {{ parsedCents: number, amount: number, isValid: boolean }}
 */
export function parseChangeAmountText(amountText, { isUsd = false } = {}) {
  const trimmed = String(amountText ?? '').trim();
  const parsedCents = amountToCents(trimmed, { mode: isUsd ? 'decimal' : 'local' });
  const hasInvalidFormat = trimmed === '' || /[^\d.,]/.test(trimmed);
  return {
    parsedCents,
    amount: parsedCents / 100,
    isValid: !hasInvalidFormat && parsedCents > 0,
  };
}

/**
 * Convierte un monto en la moneda del método a su equivalente en Bs.S y USD (2 decimales).
 * @param {{ amount?: number|string, currencyCode?: string, exchangeRate?: number|string, localCurrencyCode?: string }} [input]
 * @returns {{ currencyCode: string, amount: number, amountBsS: number, amountUsd: number }}
 */
export function convertChangeLegAmount({
  amount,
  currencyCode,
  exchangeRate,
  localCurrencyCode = DEFAULT_LOCAL_CURRENCY,
} = {}) {
  const localCode = normalizeLocalCode(localCurrencyCode);
  const normalizedCurrency = normalizeCurrencyCode(currencyCode) || localCode;
  const roundedAmount = roundUsd(Number(amount) || 0);
  const rate = Number(exchangeRate) || 0;

  if (normalizedCurrency === VALID_METHODS_CURRENCY_USD) {
    return {
      currencyCode: VALID_METHODS_CURRENCY_USD,
      amount: roundedAmount,
      amountBsS: rate > 0 ? roundBs(roundedAmount * rate) : 0,
      amountUsd: roundedAmount,
    };
  }

  return {
    currencyCode: normalizedCurrency,
    amount: roundedAmount,
    amountBsS: roundedAmount,
    amountUsd: rate > 0 ? roundUsd(bsToUsd(roundedAmount, rate)) : 0,
  };
}

/**
 * Prellena el monto en la moneda del método seleccionado con el restante actual (2 decimales).
 * @param {{ remainingBsS?: number, currencyCode?: string, exchangeRate?: number }} [options]
 * @returns {string}
 */
export function suggestChangeAmountText({
  remainingBsS = 0,
  currencyCode = DEFAULT_LOCAL_CURRENCY,
  exchangeRate = 0,
} = {}) {
  const remaining = Number(remainingBsS) || 0;
  if (remaining <= MINOR_ROUNDING_EPSILON_BS_S) return '';
  const normalizedCurrency = normalizeCurrencyCode(currencyCode) || DEFAULT_LOCAL_CURRENCY;

  if (normalizedCurrency === VALID_METHODS_CURRENCY_USD) {
    const rate = Number(exchangeRate) || 0;
    if (rate <= 0) return '';
    const usd = roundUsd(remaining / rate);
    return usd > 0 ? usd.toFixed(2) : '';
  }

  return roundBs(remaining).toFixed(2);
}

/**
 * Valida una pierna de vuelto candidata: monto decimal positivo, referencia obligatoria cuando el
 * método la exige y que no supere el restante más la tolerancia de redondeo.
 * @returns {{ valid: boolean, error: string | null, leg?: object }}
 */
export function validateChangeLeg({
  method,
  amountText,
  reference = '',
  exchangeRate = 0,
  remainingBsS = 0,
  localCurrencyCode = DEFAULT_LOCAL_CURRENCY,
  changeOverpaymentToleranceBsS = DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S,
} = {}) {
  if (!method || method.id == null) {
    return { valid: false, error: 'Seleccione un método de pago para el vuelto.' };
  }

  const currencyCode = resolveChangeMethodCurrency(method, localCurrencyCode);
  const isUsd = currencyCode === VALID_METHODS_CURRENCY_USD;
  const rate = Number(exchangeRate) || 0;
  if (isUsd && rate <= 0) {
    return { valid: false, error: 'No hay una tasa de cambio válida para entregar vuelto en USD.' };
  }

  const { amount, isValid } = parseChangeAmountText(amountText, { isUsd });
  if (!isValid || amount <= 0) {
    return { valid: false, error: 'Ingrese un monto mayor a 0 (máximo 2 decimales).' };
  }

  const normalizedReference = normalizePaymentReference(reference);
  const referenceError = validatePaymentReference(method, normalizedReference);
  if (referenceError) {
    return { valid: false, error: referenceError };
  }

  const conversion = convertChangeLegAmount({ amount, currencyCode, exchangeRate: rate, localCurrencyCode });
  const parsedOverTol = Number(changeOverpaymentToleranceBsS);
  const overTol = Number.isFinite(parsedOverTol) && parsedOverTol >= 0
    ? roundBs(parsedOverTol)
    : DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S;
  const overageToleranceBsS = isUsd && rate > 0
    ? Math.max(overTol, CHANGE_EXACT_TOLERANCE_USD * rate)
    : overTol;
  const nextRemainingBsS = roundBs((Number(remainingBsS) || 0) - conversion.amountBsS);
  if (nextRemainingBsS < -(overageToleranceBsS + MINOR_ROUNDING_EPSILON_BS_S)) {
    return { valid: false, error: 'El monto asignado supera el vuelto restante.' };
  }

  return {
    valid: true,
    error: null,
    leg: {
      paymentMethodId: method.id,
      methodName: method.name || 'Método de pago',
      currencyCode,
      isCash: Boolean(method.isCash),
      requiresReference: Boolean(method.requiresReference),
      amount: conversion.amount,
      amountBsS: conversion.amountBsS,
      amountUsd: conversion.amountUsd,
      referenceNumber: normalizeOptionalPaymentReference(normalizedReference),
    },
  };
}

/**
 * Resume la asignación de vuelto: totales, asignado, restante y si puede confirmarse.
 * @param {{ changeDueBsS?: number, changeDueUsd?: number, exchangeRate?: number, legs?: Array, localCurrencyCode?: string }} [options]
 * @returns {{ totalBsS: number, totalUsd: number, assignedBsS: number, assignedUsd: number, remainingBsS: number, remainingUsd: number, toleranceBsS: number, withinTolerance: boolean, isOverAssigned: boolean, isUnderAssigned: boolean, canConfirm: boolean }}
 */
export function summarizeChangeAssignment({
  changeDueBsS = 0,
  changeDueUsd = 0,
  exchangeRate = 0,
  legs = [],
  localCurrencyCode = DEFAULT_LOCAL_CURRENCY,
  cashBsSSettlementToleranceBsS,
  changeShortfallToleranceBsS,
  changeOverpaymentToleranceBsS,
} = {}) {
  const rate = Number(exchangeRate) || 0;
  const localCode = normalizeLocalCode(localCurrencyCode);
  const totalBsS = Math.max(0, roundBs(Number(changeDueBsS) || 0));
  const explicitTotalUsd = Number(changeDueUsd);
  const totalUsd = Number.isFinite(explicitTotalUsd) && explicitTotalUsd > 0
    ? roundUsd(explicitTotalUsd)
    : (rate > 0 ? roundUsd(totalBsS / rate) : 0);

  const list = Array.isArray(legs) ? legs : [];
  let assignedBsS = 0;
  let assignedUsdRaw = 0;
  for (const leg of list) {
    const conversion = convertChangeLegAmount({
      amount: leg?.amount,
      currencyCode: normalizeCurrencyCode(leg?.currencyCode) || localCode,
      exchangeRate: rate,
      localCurrencyCode: localCode,
    });
    assignedBsS += conversion.amountBsS;
    assignedUsdRaw += conversion.amountUsd;
  }
  assignedBsS = roundBs(assignedBsS);
  const assignedUsd = rate > 0 ? roundUsd(bsToUsd(assignedBsS, rate)) : roundUsd(assignedUsdRaw);
  const remainingBsS = roundBs(totalBsS - assignedBsS);
  const remainingUsd = rate > 0
    ? roundUsd(remainingBsS / rate)
    : roundUsd(totalUsd - assignedUsd);
  const diffBsS = roundBs(assignedBsS - totalBsS);

  const fallbackTolerance = Number.isFinite(Number(cashBsSSettlementToleranceBsS)) && Number(cashBsSSettlementToleranceBsS) >= 0
    ? roundBs(Number(cashBsSSettlementToleranceBsS))
    : DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S;
  const shortfallToleranceBsS = Number.isFinite(Number(changeShortfallToleranceBsS)) && Number(changeShortfallToleranceBsS) >= 0
    ? roundBs(Number(changeShortfallToleranceBsS))
    : fallbackTolerance;
  const overpaymentToleranceBsS = Number.isFinite(Number(changeOverpaymentToleranceBsS)) && Number(changeOverpaymentToleranceBsS) >= 0
    ? roundBs(Number(changeOverpaymentToleranceBsS))
    : DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S;
  const toleranceBsS = shortfallToleranceBsS;
  const hasPositiveLeg = list.some((leg) => Number(leg?.amount) > 0);

  const isUnderAssigned = diffBsS < -(shortfallToleranceBsS + MINOR_ROUNDING_EPSILON_BS_S);
  const isOverAssigned = diffBsS > (overpaymentToleranceBsS + MINOR_ROUNDING_EPSILON_BS_S);
  const withinTolerance = !isOverAssigned && !isUnderAssigned;

  return {
    totalBsS,
    totalUsd,
    assignedBsS,
    assignedUsd,
    remainingBsS,
    remainingUsd,
    diffBsS,
    toleranceBsS,
    shortfallToleranceBsS,
    overpaymentToleranceBsS,
    withinTolerance,
    isOverAssigned,
    isUnderAssigned,
    canConfirm: hasPositiveLeg && withinTolerance,
  };
}

/**
 * Quita una pierna de vuelto por su uid estable.
 * @param {Array} legs
 * @param {string} uid
 * @returns {Array}
 */
export function removeChangeLeg(legs = [], uid) {
  const list = Array.isArray(legs) ? legs : [];
  if (!uid) return list;
  return list.filter((leg) => leg && leg.uid !== uid);
}

/**
 * Arma el array `changeLegs` del payload de cierre, en el orden en que se agregaron las piernas.
 * La referencia se omite cuando no fue ingresada.
 * @param {Array} legs
 * @returns {Array<{paymentMethodId: number, amount: number, referenceNumber?: string}>}
 */
export function buildChangeLegsPayload(legs = []) {
  return (Array.isArray(legs) ? legs : [])
    .filter((leg) => leg && leg.paymentMethodId != null && Number(leg.amount) > 0)
    .map((leg) => ({
      paymentMethodId: leg.paymentMethodId,
      amount: roundUsd(Number(leg.amount) || 0),
      ...(leg.referenceNumber ? { referenceNumber: leg.referenceNumber } : {}),
    }));
}

/**
 * Extrae un mensaje legible de error (400, 409, 423 ProblemDetails o red) al confirmar el vuelto.
 * @param {any} err
 * @param {string} [fallback]
 * @returns {string}
 */
export function resolveChangeSubmitError(err, fallback = 'No se pudo confirmar el vuelto. Intente nuevamente.') {
  if (!err) return fallback;
  if (typeof err === 'string' && err.trim()) return err.trim();
  const body = err.body && typeof err.body === 'object' ? err.body : null;
  const bodyMsg = body ? (body.detail || body.Detail || body.message || body.Message) : '';
  const direct = typeof err.message === 'string' ? err.message.trim() : '';
  const isGenericHttp = /^Error\s+\d{3}\s*:/i.test(direct) || /^Conflict$/i.test(direct);
  if ((!direct || isGenericHttp) && typeof bodyMsg === 'string' && bodyMsg.trim()) {
    return bodyMsg.trim();
  }
  return direct || (typeof bodyMsg === 'string' && bodyMsg.trim()) || fallback;
}

/**
 * Ejecuta el envío asíncrono de la distribución de vuelto sin perder tramos ni cerrar el modal
 * ante un rechazo del servidor o error de red.
 * @returns {Promise<{ ok: boolean, skipped?: boolean, error?: string }>}
 */
export async function executeChangeDistributionSubmit({
  onConfirm,
  legs = [],
  canConfirm = false,
  isBusy = false,
  onSubmittingChange,
  onSubmitError,
  onSuccess,
}) {
  if (!canConfirm || isBusy) return { ok: false, skipped: true };
  onSubmittingChange?.(true);
  onSubmitError?.(null);
  try {
    await onConfirm?.(buildChangeLegsPayload(legs));
    onSuccess?.();
    return { ok: true };
  } catch (err) {
    const message = resolveChangeSubmitError(err);
    onSubmitError?.(message);
    return { ok: false, error: message };
  } finally {
    onSubmittingChange?.(false);
  }
}

export default function ChangeDistributionModal({
  isOpen = false,
  onClose,
  onConfirm,
  changeDueBsS = 0,
  changeDueUsd = 0,
  exchangeRate = 0,
  appliedRate = null,
  methods = [],
  payments = [],
  localCurrencyCode = DEFAULT_LOCAL_CURRENCY,
  cashBsSSettlementToleranceBsS = DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S,
  changeShortfallToleranceBsS,
  changeOverpaymentToleranceBsS,
  processing = false,
  cashDisabled = false,
  cashDisabledReason = '',
}) {
  const { symbolFor } = useMonetaryProfile();
  const [selectedMethodId, setSelectedMethodId] = useState('');
  const [amountText, setAmountText] = useState('');
  const [reference, setReference] = useState('');
  const [legs, setLegs] = useState([]);
  const [error, setError] = useState(null);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [submitError, setSubmitError] = useState(null);
  const amountEditedRef = useRef(false);
  const submitInFlightRef = useRef(false);

  const isBusy = processing || isSubmitting;
  // Conserva la precisión exacta (4 decimales) de la tasa aplicada por el preview/servidor.
  const effectiveExchangeRate = Number(appliedRate) > 0
    ? Number(appliedRate)
    : (Number(exchangeRate) || 0);

  const localCode = normalizeLocalCode(localCurrencyCode);
  const localLabel = displayCurrencyCode(localCode) || 'Bs.S';
  const activeMethods = useMemo(
    () => filterChangeMethods({
      methods,
      payments,
      localCurrencyCode: localCode,
      cashOperationsLocked: cashDisabled,
    }),
    [methods, payments, localCode, cashDisabled]
  );
  const paymentsOnlyLocal = useMemo(
    () => arePaymentsBsSOnly(payments, localCode, methods),
    [payments, localCode, methods]
  );
  const summary = useMemo(
    () => summarizeChangeAssignment({
      changeDueBsS,
      changeDueUsd,
      exchangeRate: effectiveExchangeRate,
      legs,
      localCurrencyCode: localCode,
      cashBsSSettlementToleranceBsS,
      changeShortfallToleranceBsS,
      changeOverpaymentToleranceBsS,
    }),
    [changeDueBsS, changeDueUsd, effectiveExchangeRate, legs, localCode, cashBsSSettlementToleranceBsS, changeShortfallToleranceBsS, changeOverpaymentToleranceBsS]
  );

  useEffect(() => {
    if (!isOpen) {
      setSelectedMethodId('');
      setAmountText('');
      setReference('');
      setLegs([]);
      setError(null);
      setIsSubmitting(false);
      setSubmitError(null);
      amountEditedRef.current = false;
      submitInFlightRef.current = false;
    }
  }, [isOpen]);

  useEffect(() => {
    if (!isOpen || activeMethods.length === 0) return;
    const stillAvailable = activeMethods.some((method) => String(method.id) === String(selectedMethodId));
    if (!stillAvailable) {
      amountEditedRef.current = false;
      setSelectedMethodId(String(activeMethods[0].id));
      setReference('');
      setError(null);
      setSubmitError(null);
    }
  }, [isOpen, activeMethods, selectedMethodId]);

  const selectedMethod = activeMethods.find((method) => String(method.id) === String(selectedMethodId)) || null;
  const selectedCurrency = selectedMethod
    ? resolveChangeMethodCurrency(selectedMethod, localCode)
    : localCode;
  const isUsdSelected = selectedCurrency === VALID_METHODS_CURRENCY_USD;
  const requiresReference = Boolean(selectedMethod?.requiresReference);

  useEffect(() => {
    if (!isOpen || !selectedMethod || amountEditedRef.current) return;
    setAmountText(suggestChangeAmountText({
      remainingBsS: summary.remainingBsS,
      currencyCode: selectedCurrency,
      exchangeRate: effectiveExchangeRate,
    }));
  }, [isOpen, selectedMethod, selectedCurrency, summary.remainingBsS, effectiveExchangeRate]);

  const localSymbol = symbolFor(localCode) || localLabel;
  const usdSymbol = symbolFor(VALID_METHODS_CURRENCY_USD) || '$';
  const selectedSymbol = isUsdSelected
    ? usdSymbol
    : (symbolFor(selectedCurrency) || localSymbol);
  const formatLocal = (value) => `${localSymbol} ${formatNumberEs(value, 2)}`;
  const formatUsd = (value) => `${usdSymbol} ${formatNumberEs(value, 2)}`;
  const formatLegAmount = (leg) => (
    normalizeCurrencyCode(leg.currencyCode) === VALID_METHODS_CURRENCY_USD
      ? formatUsd(leg.amount)
      : formatLocal(leg.amount)
  );

  const handleSelectMethod = (event) => {
    amountEditedRef.current = false;
    setSelectedMethodId(event.target.value);
    setReference('');
    setError(null);
    setSubmitError(null);
  };

  const applyAmountInput = (raw) => {
    amountEditedRef.current = true;
    setAmountText(isUsdSelected
      ? sanitizeDecimalInput(raw)
      : sanitizeDecimalInput(raw, { allowLocalThousands: true }));
    if (error) setError(null);
    if (submitError) setSubmitError(null);
  };

  const handleAddLeg = () => {
    if (isBusy) return;
    const result = validateChangeLeg({
      method: selectedMethod,
      amountText,
      reference,
      exchangeRate: effectiveExchangeRate,
      remainingBsS: summary.remainingBsS,
      localCurrencyCode: localCode,
      changeOverpaymentToleranceBsS: summary.overpaymentToleranceBsS,
    });
    if (!result.valid) {
      setError(result.error);
      return;
    }
    amountEditedRef.current = false;
    setLegs((prev) => [...prev, { ...result.leg, uid: makeUid('chg') }]);
    setReference('');
    setError(null);
    setSubmitError(null);
  };

  const handleRemoveLeg = (uid) => {
    if (isBusy) return;
    setLegs((prev) => removeChangeLeg(prev, uid));
    setError(null);
    setSubmitError(null);
  };

  const handleRequestClose = () => {
    if (isBusy) return;
    onClose?.();
  };

  const handleConfirm = async () => {
    if (submitInFlightRef.current || !summary.canConfirm || isBusy) return;
    submitInFlightRef.current = true;
    try {
      await executeChangeDistributionSubmit({
        onConfirm,
        legs,
        canConfirm: summary.canConfirm,
        isBusy,
        onSubmittingChange: setIsSubmitting,
        onSubmitError: setSubmitError,
      });
    } finally {
      submitInFlightRef.current = false;
    }
  };

  const coverageState = summary.isOverAssigned
    ? 'is-over'
    : summary.withinTolerance
      ? 'is-complete'
      : 'is-pending';
  const coveragePercent = summary.totalBsS > 0
    ? Math.min(100, Math.max(0, (summary.assignedBsS / summary.totalBsS) * 100))
    : 0;
  const assignedActive = summary.assignedBsS > 0;

  return (
    <Modal
      isOpen={isOpen}
      onClose={handleRequestClose}
      hideHeader
      ariaLabel="Distribuir vuelto"
      maxWidth="620px"
      className="chm-modal"
    >
      <div className="chm-shell">
        <header className="chm-header">
          <div className="chm-header-left">
            <span className="chm-header-badge" aria-hidden="true">
              <ArrowLeftRight size={18} strokeWidth={2.2} />
            </span>
            <div className="chm-header-text">
              <h3 className="chm-title">Distribuir vuelto</h3>
              <p className="chm-subtitle">Asigne cómo se entrega el vuelto antes de finalizar el cobro.</p>
            </div>
          </div>
          <button
            type="button"
            className="chm-close-btn"
            onClick={handleRequestClose}
            aria-label="Cerrar"
            disabled={isBusy}
          >
            <X size={18} aria-hidden="true" />
          </button>
        </header>

        <div className="chm-content">
          <div className="chm-kpi-group">
            <div className="chm-metrics" aria-label="Resumen del vuelto">
              <div className="chm-metric chm-metric--total">
                <span className="chm-metric-label">Total vuelto</span>
                <span className="chm-metric-value" data-testid="chm-total-bss">{formatLocal(summary.totalBsS)}</span>
                <span className="chm-metric-sub" data-testid="chm-total-usd">{formatUsd(summary.totalUsd)}</span>
              </div>
              <div className={`chm-metric chm-metric--assigned${assignedActive ? ' is-active' : ''}`}>
                <span className="chm-metric-label">Asignado</span>
                <span className="chm-metric-value" data-testid="chm-assigned-bss">{formatLocal(summary.assignedBsS)}</span>
                <span className="chm-metric-sub" data-testid="chm-assigned-usd">{formatUsd(summary.assignedUsd)}</span>
              </div>
              <div className={`chm-metric chm-metric--remaining ${coverageState}`}>
                <span className="chm-metric-label">Restante</span>
                <span className="chm-metric-value" data-testid="chm-remaining-bss">{formatLocal(summary.remainingBsS)}</span>
                <span className="chm-metric-sub" data-testid="chm-remaining-usd">{formatUsd(summary.remainingUsd)}</span>
              </div>
            </div>
            <div
              className="chm-progress-track"
              role="progressbar"
              aria-label="Progreso de asignación de vuelto"
              aria-valuemin={0}
              aria-valuemax={100}
              aria-valuenow={Math.round(coveragePercent)}
            >
              <div
                className={`chm-progress-fill ${coverageState}`}
                style={{ width: `${coveragePercent}%` }}
              />
            </div>
          </div>

          <p className="chm-rule-note">
            <Info size={14} className="chm-rule-icon" aria-hidden="true" />
            <span>
              {paymentsOnlyLocal
                ? `Los pagos en ${localLabel} permiten entregar vuelto únicamente en métodos en ${localLabel}.`
                : `Los pagos con USD permiten entregar vuelto en métodos en USD o ${localLabel}.`}
            </span>
          </p>

          {cashDisabled && (
            <p className="chm-rule-note chm-lock-note" role="status" data-testid="chm-cash-lock-note">
              {cashDisabledReason || SHIFT_LOCK_MESSAGES.cashLocked} Solo se permite vuelto por métodos electrónicos.
            </p>
          )}

          {activeMethods.length === 0 && (
            <p className="chm-rule-note chm-empty-note" role="status" data-testid="chm-no-change-methods">
              {cashDisabled
                ? 'No hay métodos de pago electrónicos habilitados para entregar vueltos.'
                : 'No hay métodos de pago habilitados para entregar vueltos. Active un método y marque «Permitir para vueltos» en Configuración.'}
            </p>
          )}

          <form
            className="chm-form"
            onSubmit={(event) => {
              event.preventDefault();
              handleAddLeg();
            }}
            noValidate
          >
            <div className="chm-capture-grid">
              <div className="chm-field chm-method-field">
                <label className="chm-label" htmlFor="chm-method">Método de entrega</label>
                <select
                  id="chm-method"
                  className="form-select chm-input chm-select"
                  value={selectedMethodId}
                  onChange={handleSelectMethod}
                  disabled={isBusy || activeMethods.length === 0}
                >
                  {activeMethods.length === 0 ? (
                    <option value="">
                      {cashDisabled
                        ? 'Sin métodos electrónicos habilitados para vueltos'
                        : 'Sin métodos habilitados para vueltos'}
                    </option>
                  ) : activeMethods.map((method) => {
                    const methodCurrency = resolveChangeMethodCurrency(method, localCode);
                    return (
                      <option key={method.id} value={method.id}>
                        {method.name} ({displayCurrencyCode(methodCurrency) || methodCurrency})
                      </option>
                    );
                  })}
                </select>
              </div>

              <div className="chm-field chm-amount-field">
                <label className="chm-label" htmlFor="chm-amount">Monto</label>
                <div className={`chm-amount-group${error && !requiresReference ? ' is-invalid' : ''}`}>
                  <span className="chm-amount-prefix" aria-hidden="true">{selectedSymbol}</span>
                  <input
                    id="chm-amount"
                    type="text"
                    inputMode="decimal"
                    maxLength={isUsdSelected ? 15 : 18}
                    className="chm-amount-input"
                    placeholder="0.00"
                    value={amountText}
                    onChange={(event) => applyAmountInput(event.target.value)}
                    onPaste={(event) => {
                      event.preventDefault();
                      applyAmountInput(event.clipboardData?.getData('text') ?? '');
                    }}
                    onFocus={(event) => event.target.select()}
                    disabled={isBusy || !selectedMethod}
                  />
                </div>
              </div>

              <button
                type="submit"
                className="chm-add-btn"
                disabled={isBusy || !selectedMethod || activeMethods.length === 0}
              >
                + Agregar
              </button>
            </div>

            {requiresReference && (
              <div className="chm-field chm-reference-field">
                <label className="chm-label" htmlFor="chm-reference">Número de referencia *</label>
                <input
                  id="chm-reference"
                  type="text"
                  maxLength={100}
                  className={`form-input chm-input${error ? ' is-invalid' : ''}`}
                  placeholder="N° de transacción / referencia (mínimo 5 caracteres)"
                  value={reference}
                  onChange={(event) => {
                    setReference(sanitizePaymentReferenceInput(event.target.value));
                    if (error) setError(null);
                    if (submitError) setSubmitError(null);
                  }}
                  required
                  aria-required="true"
                  disabled={isBusy}
                />
              </div>
            )}

            {error && (
              <p className="chm-error" role="alert">{error}</p>
            )}
          </form>

          <section className="chm-legs-section" aria-label="Entregas de vuelto">
            <div className="chm-section-head">
              <span className="chm-section-title">Entregas de vuelto</span>
              {legs.length > 0 && (
                <span className="chm-section-count">{legs.length}</span>
              )}
            </div>

            {legs.length === 0 ? (
              <div className="chm-legs-empty">
                Aún no hay entregas agregadas. Seleccione un método y presione «+ Agregar».
              </div>
            ) : (
              <div className="chm-legs" aria-label="Vuelto asignado">
                {legs.map((leg) => (
                  <div key={leg.uid} className="chm-leg">
                    <div className="chm-leg-main">
                      <div className="chm-leg-title-row">
                        <span className="chm-leg-method">{leg.methodName}</span>
                        <span className={`chm-leg-pill${leg.isCash ? ' is-cash' : ' is-electronic'}`}>
                          {leg.isCash ? 'Efectivo' : 'Electrónico'}
                        </span>
                      </div>
                      {leg.referenceNumber && (
                        <span className="chm-leg-meta">Ref: {leg.referenceNumber}</span>
                      )}
                    </div>
                    <span className="chm-leg-amount">{formatLegAmount(leg)}</span>
                    <button
                      type="button"
                      className="chm-remove-btn"
                      onClick={() => handleRemoveLeg(leg.uid)}
                      disabled={isBusy}
                      aria-label={`Quitar vuelto ${leg.methodName}`}
                    >
                      <Trash2 size={14} aria-hidden="true" /> Quitar
                    </button>
                  </div>
                ))}
              </div>
            )}
          </section>

          {legs.length > 0 && Math.abs(summary.diffBsS) >= 0.005 && (
            <p
              className={`chm-remaining-warning${summary.withinTolerance ? '' : ' is-error'}`}
              role={summary.withinTolerance ? 'status' : 'alert'}
              data-testid="chm-tolerance-notice"
            >
              {summary.diffBsS < 0
                ? (summary.withinTolerance
                  ? `Vuelto faltante tomado como excedente: +${formatLocal(Math.abs(summary.diffBsS))}`
                  : `Vuelto faltante fuera de tolerancia (máximo ${formatLocal(summary.shortfallToleranceBsS)}).`)
                : (summary.withinTolerance
                  ? `Sobre-vuelto dentro de tolerancia: -${formatLocal(summary.diffBsS)}`
                  : `Sobre-vuelto fuera de tolerancia (máximo ${formatLocal(summary.overpaymentToleranceBsS)}).`)}
            </p>
          )}

          {submitError && (
            <div className="chm-submit-error" role="alert" data-testid="chm-submit-error">
              {submitError}
            </div>
          )}
        </div>

        <footer className="chm-footer">
          <button
            type="button"
            className="chm-cancel-btn"
            onClick={handleRequestClose}
            disabled={isBusy}
          >
            Cancelar
          </button>
          <button
            type="button"
            className="btn btn-primary chm-confirm-btn"
            onClick={handleConfirm}
            disabled={isBusy || !summary.canConfirm}
          >
            {isBusy ? 'Procesando...' : 'Confirmar vuelto y finalizar'}
          </button>
        </footer>
      </div>
    </Modal>
  );
}
