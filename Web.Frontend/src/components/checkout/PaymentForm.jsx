import { useState, useEffect, useRef } from 'react';
import { Plus } from 'lucide-react';
import { amountToCents } from '../../utils/formatters';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import { bsToUsd, resolveSuggestedPaymentAmount, roundBs, roundUsd } from '../../utils/money';
import { makeUid } from '../../utils/idempotency.js';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode, MONETARY_MODE_DUAL, normalizeCurrencyCode } from '../../utils/monetaryProfile';
import './PaymentForm.css';

/**
 * 8.211-T4b2b1 (S9): regla de efectivo del backend. El legacy Dual USD/VES exige enteros en
 * la moneda local; Single y Dual con secundaria no-VES aceptan la unidad menor.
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
 * 14B/S1: parseo y validación del monto capturado, compartidos por el render y el submit.
 * `requiresIntegerCash` conserva la regla del backend (Dual USD/VES solo enteros o .00) y
 * `amountToCents` evita corromper formatos mixtos como "12.345,67".
 * @param {string} amountText
 * @param {{ isCashSelected?: boolean, requiresIntegerCash?: boolean }} rules
 * @returns {{ parsedCents: number, isValidNum: boolean, isIntegerOrZeroDecimal: boolean, isAmountValid: boolean, hasDecimalError: boolean }}
 */
export function validatePaymentAmountText(amountText, { isCashSelected = false, requiresIntegerCash = false, isUsd = false } = {}) {
  const trimmedAmountText = String(amountText ?? '').trim();
  const parsedCents = amountToCents(trimmedAmountText, { mode: isUsd ? 'decimal' : 'local' });
  const hasInvalidFormat = trimmedAmountText === '' || /[^\d.,]/.test(trimmedAmountText);
  const isValidNum = !hasInvalidFormat && parsedCents > 0;
  const isIntegerOrZeroDecimal = isValidNum && (parsedCents % 100) === 0;
  const isAmountValid = isCashSelected && requiresIntegerCash
    ? (isValidNum && isIntegerOrZeroDecimal)
    : isValidNum;
  const hasDecimalError = isCashSelected && requiresIntegerCash && isValidNum && !isIntegerOrZeroDecimal;

  return { parsedCents, isValidNum, isIntegerOrZeroDecimal, isAmountValid, hasDecimalError };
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
    reference: String(reference ?? '').trim() || null,
  };
}

export default function PaymentForm({ methods, remainingBsS, remainingUsd, exchangeRate, onAddPayment }) {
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
  const { requiresIntegerCash } = resolveCashAmountRules({ mode, secondaryCurrencyCode });
  // 8.211-T4b2b1 (S9): la equivalencia solo tiene sentido si el USD pertenece al perfil; en
  // Single la única moneda es la primaria y la línea se oculta por completo.
  const showUsdEquivalent = isDual && (primaryCurrencyCode === 'USD' || secondaryCurrencyCode === 'USD');
  const [selectedMethodId, setSelectedMethodId] = useState('');
  const [amountText, setAmountText] = useState('');
  const [reference, setReference] = useState('');
  const [referenceError, setReferenceError] = useState(null);
  const inputRef = useRef(null);
  const refInputRef = useRef(null);

  // Seleccionar automáticamente el primer método activo
  useEffect(() => {
    if (methods && methods.length > 0 && !selectedMethodId) {
      setSelectedMethodId(methods[0].id.toString());
    }
  }, [methods, selectedMethodId]);

  const selectedMethod = (methods || []).find((m) => m.id.toString() === selectedMethodId);
  const isCashSelected = !!selectedMethod?.isCash;
  const {
    isUsdMethod,
    inputCurrencySymbol,
    equivalentCurrencyLabel,
  } = resolvePaymentMethodCurrencyMode(selectedMethod, profileSnapshot);
  const requiresIntegerInput = !isUsdMethod && requiresIntegerCash;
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
        setAmountText(resolveSuggestedPaymentAmount(remainingBsS, isCashSelected));
      }
    }
  }, [remainingBsS, remainingUsd, exchangeRate, isCashSelected, isUsdMethod, selectedMethodId]);

  // Parseo canónico (8.9-M18/S1): acepta separadores de miles y coma decimal sin corromper
  // formatos mixtos ("12.345,67"); el texto se conserva tal cual para no duplicar aritmética.
  const {
    parsedCents,
    isValidNum,
    isAmountValid,
    hasDecimalError,
  } = validatePaymentAmountText(amountText, {
    isCashSelected,
    requiresIntegerCash: requiresIntegerInput,
    isUsd: isUsdMethod,
  });

  // Integración con el mensaje de validación nativo de HTML5 (Validation Bubble)
  useEffect(() => {
    if (!inputRef.current) return;

    if (hasDecimalError) {
      inputRef.current.setCustomValidity(
        'El pago en efectivo solo acepta números enteros o terminados en .00 (ej: 10 o 10.00). Montos con centavos como 15.01 no son permitidos.'
      );
    } else if (amountText && !isValidNum) {
      inputRef.current.setCustomValidity('Ingrese un monto válido mayor a 0.');
    } else {
      inputRef.current.setCustomValidity('');
    }
  }, [hasDecimalError, amountText, isValidNum, requiresIntegerInput]);

  const finalAmount = parsedCents / 100;
  const usdPreview = bsToUsd(finalAmount, exchangeRate).toFixed(2);
  const localPreview = exchangeRate > 0 ? roundBs(finalAmount * exchangeRate) : 0;

  const handleSubmit = (e) => {
    e.preventDefault();

    // Disparar la burbuja de validación nativa de HTML5 si el campo es inválido
    if (inputRef.current && !inputRef.current.checkValidity()) {
      inputRef.current.reportValidity();
      return;
    }

    if (!selectedMethod || !isAmountValid || finalAmount <= 0) return;

    if (selectedMethod.requiresReference && !reference.trim()) {
      setReferenceError(`El método de pago (${selectedMethod.name}) requiere un número de referencia.`);
      refInputRef.current?.focus();
      return;
    }

    onAddPayment(buildPaymentFormEntry({
      selectedMethod,
      parsedCents,
      exchangeRate,
      reference,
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
          onChange={(e) => {
            isManuallyEditedRef.current = false;
            setSelectedMethodId(e.target.value);
            setReferenceError(null);
          }}
        >
          {methods.map((method) => (
            <option key={method.id} value={method.id}>
              {method.name}
            </option>
          ))}
        </select>
      </div>

      <div className={`pf-amount-row${showUsdEquivalent ? ' pf-amount-row--two' : ''}`}>
        <div className="form-group">
          <label className="form-label" htmlFor="pf-amount">Monto ({inputCurrencySymbol})</label>
          <div className={`pf-input-wrap${hasDecimalError ? ' is-invalid' : ''}`}>
            <span className="pf-prefix" aria-hidden="true">{inputCurrencySymbol}</span>
            <input
              id="pf-amount"
              ref={inputRef}
              type="text"
              inputMode="decimal"
              maxLength={isUsdMethod ? 15 : 18}
              data-autofocus=""
              className="pf-input"
              placeholder={isCashSelected && requiresIntegerInput ? '10 o 10.00' : '0.00'}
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
        <small className={`pf-hint${hasDecimalError ? ' pf-hint--error' : ''}`}>
          {hasDecimalError
            ? 'El pago en efectivo solo acepta números enteros (ej: 10 o 10.00). Montos con centavos como 15.01 no son permitidos.'
            : requiresIntegerInput
              ? 'Efectivo: solo enteros (ej: 10 o 10,00).'
              : 'Efectivo: acepta centavos (ej: 15.01).'}
        </small>
      )}

      {selectedMethod?.requiresReference && (
        <div className="form-group">
          <label className="form-label" htmlFor="pf-reference">Número de referencia *</label>
          <input
            id="pf-reference"
            ref={refInputRef}
            type="text"
            maxLength={100}
            className={`form-input ${referenceError ? 'is-invalid' : ''}`}
            placeholder="N° de transacción / referencia"
            value={reference}
            onChange={(e) => {
              setReference(e.target.value);
              if (referenceError) setReferenceError(null);
            }}
            required
          />
          {referenceError && (
            <small className="pf-error-hint">
              {referenceError}
            </small>
          )}
        </div>
      )}

      <button
        type="submit"
        className="pf-add-btn"
        disabled={!isAmountValid}
      >
        <Plus size={16} /> Agregar pago
      </button>
    </form>
  );
}
