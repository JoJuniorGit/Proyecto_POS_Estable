import { useEffect, useMemo, useRef, useState } from 'react';
import { Trash2 } from 'lucide-react';
import Modal from '../ui/Modal';
import { amountToCents, formatNumberEs } from '../../utils/formatters';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import { bsToUsd, roundBs, roundUsd } from '../../utils/money';
import { makeUid } from '../../utils/idempotency.js';
import {
  normalizeOptionalPaymentReference,
  normalizePaymentReference,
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
 * Los métodos inactivos o eliminados quedan fuera siempre.
 * @param {{ methods?: Array, payments?: Array, paymentsAreBsSOnly?: boolean, localCurrencyCode?: string }} [options]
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
    (method) => method && method.isActive !== false && method.isDeleted !== true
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
 * Con `autoEnabled` activo y pagos solo en Bs.S no se abre; con auto deshabilitado o pagos que
 * involucren USD siempre se abre.
 * @param {{ hasChangeDue?: boolean, autoEnabled?: boolean, paymentsAreBsSOnly?: boolean }} [options]
 * @returns {boolean}
 */
export function shouldOpenChangeDistribution({
  hasChangeDue = false,
  autoEnabled = true,
  paymentsAreBsSOnly: onlyLocal = false,
} = {}) {
  if (!hasChangeDue) return false;
  if (autoEnabled === false) return true;
  return !onlyLocal;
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
  const overageToleranceBsS = isUsd && rate > 0
    ? Math.max(CHANGE_EXACT_TOLERANCE_BS_S, CHANGE_EXACT_TOLERANCE_USD * rate)
    : CHANGE_EXACT_TOLERANCE_BS_S;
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

  const toleranceBsS = resolveChangeToleranceBsS({
    legs: list,
    localCurrencyCode: localCode,
    cashBsSSettlementToleranceBsS,
  });
  const hasUsdLeg = list.some((leg) => normalizeCurrencyCode(leg?.currencyCode) === VALID_METHODS_CURRENCY_USD);
  const hasPositiveLeg = list.some((leg) => Number(leg?.amount) > 0);

  let isOverAssigned;
  let isUnderAssigned;
  if (hasUsdLeg && rate > 0) {
    const usdExactTolerance = CHANGE_EXACT_TOLERANCE_USD;
    const crossCurrencyToleranceBsS = Math.max(CHANGE_EXACT_TOLERANCE_BS_S, CHANGE_EXACT_TOLERANCE_USD * rate);
    const bssOver = assignedBsS - totalBsS;
    const usdOver = assignedUsd - totalUsd;
    const bssShortfall = Math.max(0, remainingBsS);
    const usdShortfall = Math.max(0, roundUsd(totalUsd - assignedUsd));
    isOverAssigned = bssOver > crossCurrencyToleranceBsS + MINOR_ROUNDING_EPSILON_BS_S
      || usdOver > usdExactTolerance + MINOR_ROUNDING_EPSILON_BS_S;
    isUnderAssigned = bssShortfall > crossCurrencyToleranceBsS + MINOR_ROUNDING_EPSILON_BS_S
      || usdShortfall > usdExactTolerance + MINOR_ROUNDING_EPSILON_BS_S;
  } else {
    isOverAssigned = remainingBsS < -(CHANGE_EXACT_TOLERANCE_BS_S + MINOR_ROUNDING_EPSILON_BS_S);
    isUnderAssigned = remainingBsS > (toleranceBsS + MINOR_ROUNDING_EPSILON_BS_S);
  }
  const withinTolerance = !isOverAssigned && !isUnderAssigned;

  return {
    totalBsS,
    totalUsd,
    assignedBsS,
    assignedUsd,
    remainingBsS,
    remainingUsd,
    toleranceBsS,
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

export default function ChangeDistributionModal({
  isOpen = false,
  onClose,
  onConfirm,
  changeDueBsS = 0,
  changeDueUsd = 0,
  exchangeRate = 0,
  methods = [],
  payments = [],
  localCurrencyCode = DEFAULT_LOCAL_CURRENCY,
  cashBsSSettlementToleranceBsS = DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S,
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
  const amountEditedRef = useRef(false);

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
      exchangeRate,
      legs,
      localCurrencyCode: localCode,
      cashBsSSettlementToleranceBsS,
    }),
    [changeDueBsS, changeDueUsd, exchangeRate, legs, localCode, cashBsSSettlementToleranceBsS]
  );

  useEffect(() => {
    if (!isOpen) {
      setSelectedMethodId('');
      setAmountText('');
      setReference('');
      setLegs([]);
      setError(null);
      amountEditedRef.current = false;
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
      exchangeRate,
    }));
  }, [isOpen, selectedMethod, selectedCurrency, summary.remainingBsS, exchangeRate]);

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
  };

  const applyAmountInput = (raw) => {
    amountEditedRef.current = true;
    setAmountText(isUsdSelected
      ? sanitizeDecimalInput(raw)
      : sanitizeDecimalInput(raw, { allowLocalThousands: true }));
    if (error) setError(null);
  };

  const handleAddLeg = () => {
    const result = validateChangeLeg({
      method: selectedMethod,
      amountText,
      reference,
      exchangeRate,
      remainingBsS: summary.remainingBsS,
      localCurrencyCode: localCode,
    });
    if (!result.valid) {
      setError(result.error);
      return;
    }
    amountEditedRef.current = false;
    setLegs((prev) => [...prev, { ...result.leg, uid: makeUid('chg') }]);
    setReference('');
    setError(null);
  };

  const handleRemoveLeg = (uid) => {
    setLegs((prev) => removeChangeLeg(prev, uid));
    setError(null);
  };

  const handleConfirm = () => {
    if (!summary.canConfirm || processing) return;
    onConfirm?.(buildChangeLegsPayload(legs));
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      title="Vuelto a entregar"
      maxWidth="600px"
      className="chm-modal"
    >
      <div className="chm-content">
        <div className="chm-metrics" aria-label="Resumen del vuelto">
          <div className="chm-metric">
            <span className="chm-metric-label">Total vuelto</span>
            <span className="chm-metric-value" data-testid="chm-total-bss">{formatLocal(summary.totalBsS)}</span>
            <span className="chm-metric-sub" data-testid="chm-total-usd">{formatUsd(summary.totalUsd)}</span>
          </div>
          <div className="chm-metric">
            <span className="chm-metric-label">Asignado</span>
            <span className="chm-metric-value" data-testid="chm-assigned-bss">{formatLocal(summary.assignedBsS)}</span>
            <span className="chm-metric-sub" data-testid="chm-assigned-usd">{formatUsd(summary.assignedUsd)}</span>
          </div>
          <div className={`chm-metric${summary.isOverAssigned ? ' is-over' : ''}`}>
            <span className="chm-metric-label">Restante</span>
            <span className="chm-metric-value" data-testid="chm-remaining-bss">{formatLocal(summary.remainingBsS)}</span>
            <span className="chm-metric-sub" data-testid="chm-remaining-usd">{formatUsd(summary.remainingUsd)}</span>
          </div>
        </div>

        <p className="chm-rule-note">
          {paymentsOnlyLocal
            ? `Los pagos en ${localLabel} permiten entregar vuelto únicamente en métodos en ${localLabel}.`
            : `Los pagos con USD permiten entregar vuelto en métodos en USD o ${localLabel}.`}
        </p>

        {cashDisabled && (
          <p className="chm-rule-note chm-lock-note" role="status" data-testid="chm-cash-lock-note">
            {cashDisabledReason || SHIFT_LOCK_MESSAGES.cashLocked} Solo se permite vuelto por métodos electrónicos.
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
          <div className="form-group">
            <label className="form-label" htmlFor="chm-method">Método de entrega</label>
            <select
              id="chm-method"
              className="form-select chm-input"
              value={selectedMethodId}
              onChange={handleSelectMethod}
              disabled={processing || activeMethods.length === 0}
            >
              {activeMethods.length === 0 ? (
                <option value="">
                  {cashDisabled ? 'Sin métodos de pago electrónicos disponibles' : 'Sin métodos activos disponibles'}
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

          <div className="chm-fields-row">
            <div className="form-group chm-amount-field">
              <label className="form-label" htmlFor="chm-amount">Monto ({selectedSymbol})</label>
              <input
                id="chm-amount"
                type="text"
                inputMode="decimal"
                maxLength={isUsdSelected ? 15 : 18}
                className="form-input chm-input chm-amount-input"
                placeholder="0.00"
                value={amountText}
                onChange={(event) => applyAmountInput(event.target.value)}
                onPaste={(event) => {
                  event.preventDefault();
                  applyAmountInput(event.clipboardData?.getData('text') ?? '');
                }}
                onFocus={(event) => event.target.select()}
                disabled={processing || !selectedMethod}
              />
            </div>

            {requiresReference && (
              <div className="form-group chm-reference-field">
                <label className="form-label" htmlFor="chm-reference">Número de referencia *</label>
                <input
                  id="chm-reference"
                  type="text"
                  maxLength={100}
                  className={`form-input chm-input${error ? ' is-invalid' : ''}`}
                  placeholder="N° de transacción / referencia (mínimo 5 caracteres)"
                  value={reference}
                  onChange={(event) => {
                    setReference(event.target.value);
                    if (error) setError(null);
                  }}
                  required
                  aria-required="true"
                  disabled={processing}
                />
              </div>
            )}
          </div>

          {error && (
            <p className="chm-error" role="alert">{error}</p>
          )}

          <button
            type="submit"
            className="chm-add-btn"
            disabled={processing || !selectedMethod || activeMethods.length === 0}
          >
            + Agregar
          </button>
        </form>

        {legs.length > 0 && (
          <div className="chm-legs" aria-label="Vuelto asignado">
            {legs.map((leg) => (
              <div key={leg.uid} className="chm-leg">
                <div className="chm-leg-main">
                  <span className="chm-leg-method">{leg.methodName}</span>
                  <span className="chm-leg-meta">
                    {leg.isCash ? 'Efectivo' : 'Electrónico'}
                    {leg.referenceNumber ? ` · Ref: ${leg.referenceNumber}` : ''}
                  </span>
                </div>
                <span className="chm-leg-amount">{formatLegAmount(leg)}</span>
                <button
                  type="button"
                  className="chm-remove-btn"
                  onClick={() => handleRemoveLeg(leg.uid)}
                  disabled={processing}
                  aria-label={`Quitar vuelto ${leg.methodName}`}
                >
                  <Trash2 size={14} aria-hidden="true" /> Quitar
                </button>
              </div>
            ))}
          </div>
        )}

        {legs.length > 0 && summary.isUnderAssigned && (
          <p className="chm-remaining-warning" role="status">
            Aún faltan {formatLocal(summary.remainingBsS)} por asignar.
          </p>
        )}

        <div className="chm-footer">
          <button
            type="button"
            className="chm-cancel-btn"
            onClick={onClose}
            disabled={processing}
          >
            Cancelar
          </button>
          <button
            type="button"
            className="btn btn-primary chm-confirm-btn"
            onClick={handleConfirm}
            disabled={processing || !summary.canConfirm}
          >
            {processing ? 'Procesando...' : 'Confirmar vuelto y finalizar'}
          </button>
        </div>
      </div>
    </Modal>
  );
}
