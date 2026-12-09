import { useState, useEffect, useRef } from 'react';
import { Plus } from 'lucide-react';
import { amountToCents } from '../../utils/formatters';
import { bsToUsd, resolveSuggestedPaymentAmount } from '../../utils/money';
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
export function validatePaymentAmountText(amountText, { isCashSelected = false, requiresIntegerCash = false } = {}) {
  const trimmedAmountText = String(amountText ?? '').trim();
  const parsedCents = amountToCents(trimmedAmountText);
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
    ? (rate > 0 ? Math.round(finalAmount * rate * 100) / 100 : 0)
    : finalAmount;
  const amountUsd = isUsdMethod
    ? finalAmount
    : Number(bsToUsd(finalAmount, rate).toFixed(2));

  return {
    uid: uid || `${Date.now()}-${Math.random().toString(36).substring(2, 9)}`,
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
  } = validatePaymentAmountText(amountText, { isCashSelected, requiresIntegerCash: requiresIntegerInput });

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
  const localPreview = exchangeRate > 0 ? Math.round(finalAmount * exchangeRate * 100) / 100 : 0;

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
    <form className="payment-form" onSubmit={handleSubmit} noValidate={false}>
      <div className="form-group">
        <label className="form-label">Método de Pago</label>
        <select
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
              {method.name} {method.isCash ? '(Efectivo)' : ''}
            </option>
          ))}
        </select>
      </div>

      <div className="form-row">
        <div className="form-group flex-1">
          <label className="form-label">Monto ({inputCurrencySymbol})</label>
          <input
            ref={inputRef}
            type="text"
            inputMode="decimal"
            className={`form-input font-bold ${hasDecimalError ? 'is-invalid' : ''}`}
            placeholder={isCashSelected && requiresIntegerInput ? '10 o 10.00' : '0.00'}
            value={amountText}
            onChange={(e) => {
              isManuallyEditedRef.current = true;
              setAmountText(e.target.value);
            }}
            onFocus={(e) => e.target.select()}
          />
          {isCashSelected && (
            <small
              className="form-text pf-hint"
              style={{
                color: hasDecimalError ? '#ef4444' : 'var(--text-muted)',
                fontWeight: hasDecimalError ? 600 : 400
              }}
            >
              {hasDecimalError
                ? 'El pago en efectivo solo acepta números enteros (ej: 10 o 10.00). Montos con centavos como 15.01 no son permitidos.'
                : requiresIntegerInput
                  ? 'El pago en efectivo acepta números enteros (ej: 10 o 10.00).'
                  : isUsdMethod
                    ? `El pago en efectivo (${primaryCurrencyCode}) acepta centavos (ej: 15.01).`
                    : 'El pago en efectivo acepta centavos de la moneda local (ej: 15.01).'}
            </small>
          )}
        </div>

        {showUsdEquivalent && (
          <div className="form-group flex-1">
            <label className="form-label">Equivalente {equivalentCurrencyLabel}</label>
            <div className="form-read-only">
              {isUsdMethod
                ? formatSecondary(localPreview)
                : `${formatPrimary(parseFloat(usdPreview))} ${primaryCurrencyCode}`}
            </div>
          </div>
        )}
      </div>

      {selectedMethod?.requiresReference && (
        <div className="form-group">
          <label className="form-label">Número de Referencia *</label>
          <input
            ref={refInputRef}
            type="text"
            className={`form-input ${referenceError ? 'is-invalid' : ''}`}
            placeholder="Ingrese el N° de transacción / referencia"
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
        className="btn btn-outline btn-block"
        disabled={!isAmountValid}
      >
        <Plus size={16} /> Agregar Pago
      </button>
    </form>
  );
}
