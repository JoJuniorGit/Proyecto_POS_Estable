import { useState, useEffect, useRef } from 'react';
import { Plus } from 'lucide-react';
import { amountToCents } from '../../utils/formatters';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import { bsToUsd, resolveSuggestedPaymentAmount, roundBs, roundUsd } from '../../utils/money';
import { makeUid } from '../../utils/idempotency.js';
import {
  normalizeOptionalPaymentReference,
  normalizePaymentReference,
  sanitizePaymentReferenceInput,
  validatePaymentReference,
} from '../../utils/paymentReference';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode, MONETARY_MODE_DUAL, normalizeCurrencyCode } from '../../utils/monetaryProfile';
import { SHIFT_LOCK_MESSAGES } from '../../hooks/useShiftOperationalLocks';
import './PaymentForm.css';

/**
 * Physical cash (isCash === true) is not selectable while cash operations are locked;
 * electronic methods stay available untouched.
 */
export function filterSelectablePaymentMethods(methods, { cashDisabled = false } = {}) {
  const list = Array.isArray(methods) ? methods : [];
  return cashDisabled ? list.filter((method) => method?.isCash !== true) : list;
}

/**
 * Legacy helper kept for the cash-drawer register modals. Checkout payments no longer apply an
 * integer-only restriction (S1): every physical and electronic method accepts 2 decimals.
 * @param {{ mode?: string, secondaryCurrencyCode?: string | null }} profile
 * @returns {{ requiresIntegerCash: boolean, allowsFractionalCash: boolean }}
 */
export function resolveCashAmountRules({ mode, secondaryCurrencyCode } = {}) {
  const isDual = mode === MONETARY_MODE_DUAL;
  const requiresIntegerCash = isDual && secondaryCurrencyCode === 'VES';
  return {
    requiresIntegerCash,
    allowsFractionalCash: !requiresIntegerCash,
  };
}

/**
 * 14B/S1 + Multi-leg Change S1: parseo y validación del monto capturado, compartidos por el
 * render y el submit. Acepta 2 decimales en todos los métodos físicos y electrónicos;
 * `amountToCents` evita corromper formatos mixtos como "12.345,67".
 * @param {string} amountText
 * @param {{ isUsd?: boolean }} rules
 * @returns {{ parsedCents: number, isValidNum: boolean, isIntegerOrZeroDecimal: boolean, isAmountValid: boolean, hasDecimalError: boolean }}
 */
export function validatePaymentAmountText(amountText, { isUsd = false } = {}) {
  const trimmedAmountText = String(amountText ?? '').trim();
  const parsedCents = amountToCents(trimmedAmountText, { mode: isUsd ? 'decimal' : 'local' });
  const hasInvalidFormat = trimmedAmountText === '' || /[^\d.,]/.test(trimmedAmountText);
  const isValidNum = !hasInvalidFormat && parsedCents > 0;
  const isIntegerOrZeroDecimal = isValidNum && (parsedCents % 100) === 0;

  return {
    parsedCents,
    isValidNum,
    isIntegerOrZeroDecimal,
    isAmountValid: isValidNum,
    hasDecimalError: false,
  };
}

/**
 * Resolves the native entry currency for the selected payment method from its server-provided
 * `currency` field (falling back to the profile's local currency for legacy mocks).
 */
export function resolvePaymentMethodCurrencyMode(selectedMethod, {
  mode,
  primaryCurrencyCode,
  primaryCurrencySymbol,
  secondaryCurrencyCode,
  secondaryCurrencySymbol,
} = {}) {
  const isDual = mode === MONETARY_MODE_DUAL;
  const normalizedPrimary = normalizeCurrencyCode(primaryCurrencyCode) || 'USD';
  const normalizedSecondary = isDual ? normalizeCurrencyCode(secondaryCurrencyCode) : null;
  const localCode = normalizedSecondary || normalizedPrimary;
  const localSymbol = (isDual && secondaryCurrencySymbol) || primaryCurrencySymbol || displayCurrencyCode(localCode);
  const localLabel = displayCurrencyCode(localCode) || localSymbol;
  const primarySymbol = primaryCurrencySymbol || displayCurrencyCode(normalizedPrimary) || '$';

  const methodNorm = normalizeCurrencyCode(selectedMethod?.currency);
  const isUsdMethod = methodNorm === 'USD'
    || (!methodNorm && !isDual && normalizedPrimary === 'USD');
  const methodCurrencyCode = isUsdMethod ? 'USD' : (methodNorm || localCode);

  return {
    isUsdMethod,
    methodCurrencyCode,
    localCurrencySymbol: localSymbol,
    inputCurrencySymbol: isUsdMethod ? primarySymbol : localSymbol,
    equivalentCurrencyLabel: isUsdMethod ? localLabel : (primaryCurrencyCode || normalizedPrimary),
  };
}

/**
 * Builds the payment item added to CheckoutModal state, preserving the method's native
 * `currency` so preview/finalization payloads only send the native leg entered by the cashier.
 */
export function buildPaymentFormEntry({
  selectedMethod,
  parsedCents,
  exchangeRate,
  reference = '',
  profile = {},
  uid = null,
}) {
  const finalAmount = (Number(parsedCents) || 0) / 100;
  const { isUsdMethod, methodCurrencyCode } = resolvePaymentMethodCurrencyMode(selectedMethod, profile);
  const rate = Number(exchangeRate) || 0;

  const amountBsS = isUsdMethod
    ? (rate > 0 ? roundBs(finalAmount * rate) : 0)
    : finalAmount;
  const amountUsd = isUsdMethod
    ? finalAmount
    : roundUsd(bsToUsd(finalAmount, rate));

  return {
    uid: uid || makeUid('pay'),
    methodId: selectedMethod.id,
    methodName: selectedMethod.name,
    isCash: selectedMethod.isCash,
    currency: methodCurrencyCode,
    amountBsS,
    amountUsd,
    reference: normalizeOptionalPaymentReference(reference),
  };
}

export default function PaymentForm({
  methods,
  remainingBsS,
  remainingUsd,
  exchangeRate,
  onAddPayment,
  cashDisabled = false,
  disabled = false,
  paymentLimitReached = false,
  paymentLimitNotice = '',
}) {
  const {
    mode,
    primaryCurrencyCode,
    primaryCurrencySymbol,
    secondaryCurrencyCode,
    secondaryCurrencySymbol,
    formatPrimary,
    formatSecondary,
  } = useMonetaryProfile();
  const isDual = mode === MONETARY_MODE_DUAL;
  const profileSnapshot = {
    mode,
    primaryCurrencyCode,
    primaryCurrencySymbol,
    secondaryCurrencyCode,
    secondaryCurrencySymbol,
  };
  // 8.211-T4b2b1 (S9): la equivalencia solo tiene sentido si el USD pertenece al perfil; en
  // Single la única moneda es la primaria y la línea se oculta por completo.
  const showUsdEquivalent = isDual && (primaryCurrencyCode === 'USD' || secondaryCurrencyCode === 'USD');
  const [selectedMethodId, setSelectedMethodId] = useState('');
  const [amountText, setAmountText] = useState('');
  const [reference, setReference] = useState('');
  const [referenceError, setReferenceError] = useState(null);
  const inputRef = useRef(null);
  const refInputRef = useRef(null);

  const availableMethods = filterSelectablePaymentMethods(methods, { cashDisabled });

  // Seleccionar automáticamente el primer método activo (electrónico cuando el efectivo está bloqueado)
  useEffect(() => {
    const selectable = filterSelectablePaymentMethods(methods, { cashDisabled });
    if (selectable.length === 0) {
      if (selectedMethodId) setSelectedMethodId('');
      return;
    }
    if (!selectable.some((method) => method.id.toString() === selectedMethodId)) {
      setSelectedMethodId(selectable[0].id.toString());
    }
  }, [methods, cashDisabled, selectedMethodId]);

  const selectedMethod = availableMethods.find((m) => m.id.toString() === selectedMethodId);
  const isCashSelected = !!selectedMethod?.isCash;
  const requiresReference = Boolean(selectedMethod?.requiresReference);
  const {
    isUsdMethod,
    inputCurrencySymbol,
    equivalentCurrencyLabel,
  } = resolvePaymentMethodCurrencyMode(selectedMethod, profileSnapshot);
  const isManuallyEditedRef = useRef(false);

  // Prellenar el monto al cambiar saldo restante o método de pago, sin sobreescribir edición manual (CLEAN-02)
  useEffect(() => {
    if (!isManuallyEditedRef.current) {
      if (isUsdMethod) {
        const fallbackUsd = exchangeRate > 0 ? bsToUsd(remainingBsS, exchangeRate) : 0;
        const targetUsd = remainingUsd != null && Number.isFinite(Number(remainingUsd))
          ? Number(remainingUsd)
          : fallbackUsd;
        setAmountText(resolveSuggestedPaymentAmount(targetUsd, false));
      } else {
        setAmountText(resolveSuggestedPaymentAmount(remainingBsS, false));
      }
    }
  }, [remainingBsS, remainingUsd, exchangeRate, isUsdMethod, selectedMethodId]);

  // Parseo canónico (8.9-M18/S1): acepta separadores de miles y coma decimal sin corromper
  // formatos mixtos ("12.345,67"); el texto se conserva tal cual para no duplicar aritmética.
  const {
    parsedCents,
    isValidNum,
    isAmountValid,
  } = validatePaymentAmountText(amountText, {
    isUsd: isUsdMethod,
  });

  // Integración con el mensaje de validación nativo de HTML5 (Validation Bubble)
  useEffect(() => {
    if (!inputRef.current) return;

    if (amountText && !isValidNum) {
      inputRef.current.setCustomValidity('Ingrese un monto válido mayor a 0.');
    } else {
      inputRef.current.setCustomValidity('');
    }
  }, [amountText, isValidNum]);

  const finalAmount = parsedCents / 100;
  const usdPreview = bsToUsd(finalAmount, exchangeRate).toFixed(2);
  const localPreview = exchangeRate > 0 ? roundBs(finalAmount * exchangeRate) : 0;

  const handleSubmit = (e) => {
    e.preventDefault();
    if (disabled) return;
    if (cashDisabled && selectedMethod?.isCash === true) return;

    // Disparar la burbuja de validación nativa de HTML5 si el campo es inválido
    if (inputRef.current && !inputRef.current.checkValidity()) {
      inputRef.current.reportValidity();
      return;
    }

    if (!selectedMethod || !isAmountValid || finalAmount <= 0) return;

    const normalizedReference = normalizePaymentReference(reference);
    const nextReferenceError = validatePaymentReference(selectedMethod, normalizedReference);
    if (nextReferenceError) {
      setReferenceError(nextReferenceError);
      refInputRef.current?.focus();
      return;
    }

    onAddPayment(buildPaymentFormEntry({
      selectedMethod,
      parsedCents,
      exchangeRate,
      reference: normalizedReference,
      profile: profileSnapshot,
    }));

    setReference('');
    setReferenceError(null);
    isManuallyEditedRef.current = false;
  };

  return (
    <form className="payment-form pf-form" onSubmit={handleSubmit} noValidate={false}>
      <div className="form-group">
        <label className="form-label" htmlFor="pf-method">Método de pago</label>
        <select
          id="pf-method"
          className="form-select"
          value={selectedMethodId}
          disabled={disabled || availableMethods.length === 0}
          onChange={(e) => {
            isManuallyEditedRef.current = false;
            setSelectedMethodId(e.target.value);
            setReference('');
            setReferenceError(null);
          }}
        >
          {availableMethods.length === 0 ? (
            <option value="">
              {cashDisabled ? 'Sin métodos electrónicos disponibles' : 'Sin métodos de pago disponibles'}
            </option>
          ) : availableMethods.map((method) => (
            <option key={method.id} value={method.id}>
              {method.name}
            </option>
          ))}
        </select>
      </div>

      {cashDisabled && (
        <small className="pf-hint pf-hint--cash-locked" role="status" data-testid="pf-cash-lock-hint">
          {SHIFT_LOCK_MESSAGES.cashLocked} Solo se aceptan pagos electrónicos.
        </small>
      )}

      <div className={`pf-amount-row${showUsdEquivalent ? ' pf-amount-row--two' : ''}`}>
        <div className="form-group">
          <label className="form-label" htmlFor="pf-amount">Monto ({inputCurrencySymbol})</label>
          <div className="pf-input-wrap">
            <span className="pf-prefix" aria-hidden="true">{inputCurrencySymbol}</span>
            <input
              id="pf-amount"
              ref={inputRef}
              type="text"
              inputMode="decimal"
              maxLength={isUsdMethod ? 15 : 18}
              data-autofocus=""
              className="pf-input"
              placeholder="0.00"
              disabled={disabled}
              value={amountText}
              onChange={(e) => {
                isManuallyEditedRef.current = true;
                setAmountText(isUsdMethod
                  ? sanitizeDecimalInput(e.target.value)
                  : sanitizeDecimalInput(e.target.value, { allowLocalThousands: true }));
              }}
              onPaste={(e) => {
                e.preventDefault();
                isManuallyEditedRef.current = true;
                const pasted = e.clipboardData?.getData('text') ?? '';
                setAmountText(isUsdMethod
                  ? sanitizeDecimalInput(pasted)
                  : sanitizeDecimalInput(pasted, { allowLocalThousands: true }));
              }}
              onFocus={(e) => e.target.select()}
            />
          </div>
        </div>

        {showUsdEquivalent && (
          <div className="form-group">
            <span className="form-label">Equivalente {equivalentCurrencyLabel}</span>
            <div className="form-read-only pf-readonly">
              {isUsdMethod
                ? formatSecondary(localPreview)
                : `${formatPrimary(parseFloat(usdPreview))} ${primaryCurrencyCode}`}
            </div>
          </div>
        )}
      </div>

      {isCashSelected && (
        <small className="pf-hint">
          Efectivo: acepta centavos (ej: 15.01).
        </small>
      )}

      {requiresReference && (
        <div className="form-group">
          <label className="form-label" htmlFor="pf-reference">Número de referencia *</label>
          <input
            id="pf-reference"
            ref={refInputRef}
            type="text"
            maxLength={100}
            className={`form-input ${referenceError ? 'is-invalid' : ''}`}
            placeholder="N° de transacción / referencia (mínimo 5 caracteres)"
            value={reference}
            onChange={(e) => {
              setReference(sanitizePaymentReferenceInput(e.target.value));
              if (referenceError) setReferenceError(null);
            }}
            required
            aria-required="true"
            disabled={disabled}
          />
          {referenceError && (
            <small className="pf-error-hint">
              {referenceError}
            </small>
          )}
        </div>
      )}

      {paymentLimitNotice && (
        <small className="pf-hint" role="status" data-testid="pf-payment-limit-notice">
          {paymentLimitNotice}
        </small>
      )}

      <button
        type="submit"
        className="pf-add-btn"
        disabled={disabled || paymentLimitReached || !isAmountValid || !selectedMethod}
      >
        <Plus size={16} /> Agregar pago
      </button>
    </form>
  );
}
