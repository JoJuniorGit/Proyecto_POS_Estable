import { useState, useEffect, useRef } from 'react';
import Modal from '../ui/Modal';
import { Banknote, Loader2, AlertCircle, AlertTriangle, CheckCircle2 } from 'lucide-react';
import { api } from '../../services/api';
import { getActivePaymentMethods } from '../../services/paymentApi';
import {
  buildCashAdvancePayload,
  formatPhysicalMethodAmount,
  formatPhysicalMethodLabel,
  processCashAdvance,
  resolveDispensedMethod,
  resolvePhysicalMethodBalance,
  validateDispensedBalance,
} from '../../services/cashDrawerApi';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { resolveLocalCurrencyProfile } from './registerFormLogic';
import { sanitizeDecimalInput, sanitizeIntegerInput } from '../../utils/inputSanitizers';
import { resolveCashAmountRules } from '../checkout/PaymentForm';
import { bsToUsd, roundBs, roundUsd } from '../../utils/money';
import { getCurrencyFormat } from '../../utils/formatters';
import {
  MONETARY_MODE_SINGLE,
  displayCurrencyCode,
  formatWithSymbol,
  normalizeCurrencyCode,
} from '../../utils/monetaryProfile';
import { createIdempotentAttemptHolder, generateIdempotencyKey } from '../../utils/idempotency.js';
import { normalizePaymentReference, sanitizePaymentReferenceInput, validatePaymentReference } from '../../utils/paymentReference';
import { normalizeRole } from '../../navigation/roleViews';
import './RegisterModals.css';

const COMMISSION_UNAVAILABLE_MESSAGE = 'No se pudo obtener la comisión configurada del servidor. No se puede procesar el adelanto.';

export function resolveCommissionPercentage(response) {
  const percentage = response?.percentage;
  return typeof percentage === 'number' && Number.isFinite(percentage) && percentage > 0 ? percentage : null;
}

export function resolveMethodCurrencyCode(method, fallbackCode = 'VES') {
  const raw = typeof method?.currencyCode === 'string' && method.currencyCode.trim()
    ? method.currencyCode.trim()
    : (typeof method?.currency === 'string' ? method.currency.trim() : '');
  if (raw === '$') return 'USD';
  return normalizeCurrencyCode(raw) || normalizeCurrencyCode(fallbackCode) || 'VES';
}

export function computeAdvanceSummary({
  amount,
  amountBsS,
  percentage,
  exchangeRate,
  dispensedCurrencyCode,
  receiverCurrencyCode,
  localCurrencyCode = 'VES',
} = {}) {
  const hasResolvedCommission = typeof percentage === 'number' && Number.isFinite(percentage) && percentage > 0;
  const rawAmount = amount !== undefined ? amount : amountBsS;
  const numRequested = Number.isFinite(rawAmount) ? rawAmount : 0;
  const localCode = normalizeCurrencyCode(localCurrencyCode) || 'VES';
  const dispensedCode = normalizeCurrencyCode(dispensedCurrencyCode) || localCode;
  const receiverCode = normalizeCurrencyCode(receiverCurrencyCode) || localCode;

  if (!hasResolvedCommission) {
    return {
      hasResolvedCommission: false,
      dispensedCurrencyCode: dispensedCode,
      receiverCurrencyCode: receiverCode,
      commissionAmount: null,
      totalChargedInDispensed: null,
      totalChargedInReceiver: null,
      commissionBsS: null,
      totalChargedBsS: null,
      totalChargedUsd: null,
    };
  }

  const rate = Number(exchangeRate) || 0;
  const isDispensedUsd = dispensedCode === 'USD';
  const isReceiverUsd = receiverCode === 'USD';

  const commissionAmount = isDispensedUsd
    ? roundUsd(numRequested * (percentage / 100))
    : roundBs(numRequested * (percentage / 100));
  const totalChargedInDispensed = isDispensedUsd
    ? roundUsd(numRequested + commissionAmount)
    : roundBs(numRequested + commissionAmount);

  const totalChargedUsd = isDispensedUsd
    ? totalChargedInDispensed
    : (rate > 0 ? bsToUsd(totalChargedInDispensed, rate) : 0);
  const totalChargedBsS = isDispensedUsd
    ? (rate > 0 ? roundBs(totalChargedInDispensed * rate) : 0)
    : totalChargedInDispensed;

  const totalChargedInReceiver = receiverCode === dispensedCode
    ? totalChargedInDispensed
    : (isReceiverUsd ? totalChargedUsd : totalChargedBsS);

  const commissionBsS = isDispensedUsd
    ? (rate > 0 ? roundBs(commissionAmount * rate) : 0)
    : commissionAmount;

  return {
    hasResolvedCommission: true,
    dispensedCurrencyCode: dispensedCode,
    receiverCurrencyCode: receiverCode,
    commissionAmount,
    totalChargedInDispensed,
    totalChargedInReceiver,
    commissionBsS,
    totalChargedBsS,
    totalChargedUsd,
  };
}

function isConfirmedClientRejection(err) {
  const status = err?.status;
  if (status === null || status === undefined || status === '' || typeof status === 'boolean') return false;
  const numeric = Number(status);
  return Number.isFinite(numeric) && numeric >= 400 && numeric < 500;
}

const frozenCashAdvanceAttempts = new WeakMap();

function clearFrozenCashAdvanceAttempt(holder) {
  if (holder) frozenCashAdvanceAttempts.delete(holder);
}

export function resolveCashAdvanceReferenceMethod(receiverMethod, dispensedMethod) {
  if (receiverMethod?.requiresReference) return receiverMethod;
  if (dispensedMethod?.requiresReference) return dispensedMethod;
  return null;
}

export function buildCashAdvanceSignature({
  sessionId,
  cashierId = null,
  userName = null,
  customerId = null,
  recipient = null,
  dispensedCashPaymentMethodId = null,
  dispensedCurrencyCode = null,
  paymentMethodId,
  receivedPaymentMethodId = null,
  receiverCurrencyCode = null,
  amount,
  reference = null,
  paymentReference = null,
  referenceNumber = null,
  notes = null,
} = {}) {
  // Intención sin tasa viva: un tick BCV no debe rotar la clave ni duplicar el adelanto.
  return JSON.stringify({
    kind: 'cash-advance',
    sessionId: Number(sessionId) || 0,
    cashierId: cashierId ?? null,
    userName: typeof userName === 'string' && userName.trim() ? userName.trim() : null,
    customerId: customerId ?? null,
    recipient: typeof recipient === 'string' && recipient.trim() ? recipient.trim() : null,
    dispensedCashPaymentMethodId: dispensedCashPaymentMethodId ?? null,
    dispensedCurrencyCode: normalizeCurrencyCode(dispensedCurrencyCode) || null,
    paymentMethodId: Number(receivedPaymentMethodId ?? paymentMethodId) || 0,
    receiverCurrencyCode: normalizeCurrencyCode(receiverCurrencyCode) || null,
    amount: roundUsd(Number(amount) || 0),
    paymentReference: normalizePaymentReference(reference ?? paymentReference ?? referenceNumber) || null,
    notes: typeof notes === 'string' && notes.trim() ? notes.trim() : null,
  });
}

export async function submitCashAdvanceAttempt({
  holder,
  payload,
  signatureParams = {},
  lockRef = null,
  submitFn = processCashAdvance,
}) {
  if (lockRef?.current) return null;
  if (lockRef) lockRef.current = true;
  try {
    const signature = buildCashAdvanceSignature({
      sessionId: payload?.sessionId,
      cashierId: payload?.cashierId,
      userName: payload?.userName,
      customerId: signatureParams.customerId ?? payload?.customerId ?? null,
      recipient: signatureParams.recipient ?? payload?.recipient ?? null,
      dispensedCashPaymentMethodId: payload?.dispensedCashPaymentMethodId ?? null,
      dispensedCurrencyCode: signatureParams.dispensedCurrencyCode,
      paymentMethodId: payload?.receivedPaymentMethodId ?? payload?.paymentMethodId,
      receiverCurrencyCode: signatureParams.receiverCurrencyCode,
      amount: payload?.dispensedAmount ?? payload?.requestedAmountLocal,
      paymentReference: signatureParams.paymentReference ?? payload?.paymentReference ?? payload?.referenceNumber ?? null,
      notes: signatureParams.notes ?? payload?.notes ?? null,
    });
    const idempotencyKey = holder.getKey(signature);
    const frozen = frozenCashAdvanceAttempts.get(holder);
    let payloadSnapshot;
    if (
      frozen
      && frozen.signature === signature
      && frozen.idempotencyKey === idempotencyKey
      && frozen.payloadSnapshot
    ) {
      payloadSnapshot = frozen.payloadSnapshot;
    } else {
      payloadSnapshot = { ...payload };
      frozenCashAdvanceAttempts.set(holder, { signature, idempotencyKey, payloadSnapshot });
    }
    try {
      const result = await submitFn(payloadSnapshot, { idempotencyKey });
      holder.reset();
      clearFrozenCashAdvanceAttempt(holder);
      return result;
    } catch (err) {
      if (isConfirmedClientRejection(err)) {
        holder.reset();
        clearFrozenCashAdvanceAttempt(holder);
      }
      throw err;
    }
  } finally {
    if (lockRef) lockRef.current = false;
  }
}

export default function CashAdvanceModal({
  isOpen,
  onClose,
  sessionId,
  availableCashBsS,
  exchangeRate,
  user,
  physicalMethodBalances = [],
  onSuccess,
}) {
  const {
    profile,
    mode,
    primaryCurrencyCode,
    secondaryCurrencyCode,
    formatPrimary,
    formatSecondary,
    symbolFor,
  } = useMonetaryProfile();
  const {
    isDual,
    code: localCurrencyCode,
    label: localCurrencyLabel,
    symbol: localCurrencySymbol,
  } = resolveLocalCurrencyProfile(profile);
  const { requiresIntegerCash } = resolveCashAmountRules({ mode, secondaryCurrencyCode });

  const [amountBsS, setAmountBsS] = useState('');
  const [paymentMethods, setPaymentMethods] = useState([]);
  const [activePaymentMethods, setActivePaymentMethods] = useState([]);
  const [selectedMethodId, setSelectedMethodId] = useState('');
  const [selectedDispensedMethodId, setSelectedDispensedMethodId] = useState('');
  const [reference, setReference] = useState('');
  const [commissionPercentage, setCommissionPercentage] = useState(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [successInfo, setSuccessInfo] = useState(null);
  const attemptHolderRef = useRef(null);
  const submitLockRef = useRef(false);
  if (!attemptHolderRef.current) {
    attemptHolderRef.current = createIdempotentAttemptHolder(() => generateIdempotencyKey('cash-adv'));
  }
  // Model A (S1): available-cash figures are Admin-only display; Manager/Cashier
  // advances stay authorized and their balances remain internal validation only.
  const isAdmin = normalizeRole(user?.role) === 'Admin';
  const isSingleMode = mode === MONETARY_MODE_SINGLE;
  const effectiveExchangeRate = isSingleMode ? 1 : Number(exchangeRate);
  const hasRate = effectiveExchangeRate > 0;

  useEffect(() => {
    if (!isOpen) return undefined;
    let cancelled = false;
    getActivePaymentMethods()
      .then((methods) => {
        if (cancelled) return;
        const active = (methods || []).filter(m => m.isActive !== false);
        setActivePaymentMethods(active);
        // Cash advances are charged through an active electronic payment method.
        const electronic = active.filter(m => !m.isCash);
        setPaymentMethods(electronic);
        if (electronic.length > 0) {
          setSelectedMethodId((prev) => (prev && electronic.some(m => String(m.id) === String(prev)) ? prev : String(electronic[0].id)));
        }
      })
      .catch(err => {
        if (!cancelled) console.error('Error cargando métodos de pago:', err);
      });
    return () => {
      cancelled = true;
    };
  }, [isOpen]);

  useEffect(() => {
    if (!isOpen) {
      attemptHolderRef.current.reset();
      clearFrozenCashAdvanceAttempt(attemptHolderRef.current);
      setReference('');
      return;
    }
    const methods = Array.isArray(physicalMethodBalances) ? physicalMethodBalances : [];
    const preferred = resolveDispensedMethod(methods, '');
    setSelectedDispensedMethodId(preferred ? String(preferred.paymentMethodId) : '');
  }, [isOpen, physicalMethodBalances]);

  const handleClose = () => {
    attemptHolderRef.current.reset();
    clearFrozenCashAdvanceAttempt(attemptHolderRef.current);
    setAmountBsS('');
    setReference('');
    setError('');
    setSuccessInfo(null);
    onClose();
  };

  const selectedMethod = paymentMethods.find(m => String(m.id) === String(selectedMethodId));
  const methodName = selectedMethod?.name || '';
  const isTransfer = methodName.toLowerCase().includes('transfer')
                     || methodName.toLowerCase().includes('pago móvil')
                     || methodName.toLowerCase().includes('pago movil');

  const physicalMethods = Array.isArray(physicalMethodBalances) ? physicalMethodBalances : [];
  const hasPhysicalMethods = physicalMethods.length > 0;
  const selectedDispensedMethod = resolveDispensedMethod(physicalMethods, selectedDispensedMethodId);
  const dispensedMethodMetadata = activePaymentMethods.find(
    (method) => String(method.id) === String(selectedDispensedMethod?.paymentMethodId)
  ) || null;
  const referencePayoutMethod = selectedDispensedMethod
    ? {
        ...selectedDispensedMethod,
        requiresReference: dispensedMethodMetadata?.requiresReference ?? selectedDispensedMethod.requiresReference,
      }
    : null;
  const referenceMethod = resolveCashAdvanceReferenceMethod(selectedMethod, referencePayoutMethod);
  const referenceRequired = Boolean(referenceMethod);
  const referenceError = validatePaymentReference(referenceMethod, reference);
  const dispensedCurrencyCode = resolveMethodCurrencyCode(selectedDispensedMethod, localCurrencyCode);
  const dispensedCurrencyLabel = selectedDispensedMethod?.currencyCode
    || selectedDispensedMethod?.currency
    || localCurrencyLabel;
  const dispensedRequiresInteger = requiresIntegerCash
    && dispensedCurrencyCode === localCurrencyCode;
  const receiverCurrencyCode = resolveMethodCurrencyCode(selectedMethod, localCurrencyCode);
  const formatDispensed = (value) => (selectedDispensedMethod
    ? formatPhysicalMethodAmount(selectedDispensedMethod, value)
    : formatSecondary(value));
  const formatReceiver = (value) => {
    if (receiverCurrencyCode === primaryCurrencyCode) return formatPrimary(value);
    if (isDual && receiverCurrencyCode === localCurrencyCode) return formatSecondary(value);
    const symbol = symbolFor(receiverCurrencyCode) || displayCurrencyCode(receiverCurrencyCode);
    return formatWithSymbol(symbol, value, getCurrencyFormat(), 2);
  };
  const availableDispensedBalance = selectedDispensedMethod
    ? resolvePhysicalMethodBalance(selectedDispensedMethod)
    : null;
  const availableDisplay = selectedDispensedMethod
    ? formatPhysicalMethodAmount(selectedDispensedMethod, availableDispensedBalance)
    : formatSecondary(availableCashBsS);
  const dispensedSymbol = selectedDispensedMethod?.currencySymbol
    || selectedDispensedMethod?.currencyCode
    || selectedDispensedMethod?.currency
    || localCurrencySymbol;
  const projectedDispensedBalance = availableDispensedBalance === null
    ? null
    : availableDispensedBalance - (parseFloat(amountBsS) || 0);
  const projectedDispensedDisplay = isAdmin && selectedDispensedMethod
    ? `Existencia actual: ${formatDispensed(availableDispensedBalance)} \u2192 Existencia tras el avance: ${formatDispensed(projectedDispensedBalance)}`
    : '';

  useEffect(() => {
    if (!isOpen || !selectedMethodId) return undefined;

    let cancelled = false;
    setCommissionPercentage(null);

    api.get(`/api/cashdrawer/advance-commission?isTransfer=${isTransfer}`)
      .then((response) => {
        if (cancelled) return;
        setCommissionPercentage(resolveCommissionPercentage(response));
      })
      .catch(() => {
        if (cancelled) return;
        setCommissionPercentage(null);
      });

    return () => { cancelled = true; };
  }, [isOpen, isTransfer, selectedMethodId]);

  const numRequested = parseFloat(amountBsS) || 0;
  const {
    hasResolvedCommission,
    commissionAmount,
    totalChargedInReceiver,
    totalChargedBsS,
    totalChargedUsd,
  } = computeAdvanceSummary({
    amount: numRequested,
    percentage: commissionPercentage,
    exchangeRate: effectiveExchangeRate,
    dispensedCurrencyCode,
    receiverCurrencyCode,
    localCurrencyCode,
  });

  const commissionLabel = hasResolvedCommission
    ? `Comisión de ganancia (${commissionPercentage}%):`
    : 'Comisión de ganancia:';

  const handleKeyDown = (e) => {
    const blocked = dispensedRequiresInteger ? ['.', ',', 'e', 'E', '+', '-'] : ['e', 'E', '+', '-'];
    if (blocked.includes(e.key)) {
      e.preventDefault();
    }
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    if (submitLockRef.current || loading || successInfo) return;
    submitLockRef.current = true;
    try {
      setError('');
      setSuccessInfo(null);

      if (!sessionId) {
        setError('No se detectó una sesión de caja activa. Por favor actualice la página.');
        return;
      }

      if (!hasRate) {
        setError('No hay una tasa de cambio vigente. Sincronice o configure la tasa antes de continuar.');
        return;
      }

      if (numRequested <= 0) {
        setError('Ingrese un monto mayor a cero.');
        return;
      }

      if (dispensedRequiresInteger && (!Number.isInteger(numRequested) || numRequested % 1 !== 0)) {
        setError(`El monto de efectivo a entregar en ${dispensedCurrencyLabel} debe ser un número entero estrictamente sin decimales.`);
        return;
      }

      // Model A (S1, verifier): non-Admin lean payloads carry no balances, so the
      // client must not reject on them — the server validates liquidity. Admin keeps
      // the figured guard byte-identical; all non-balance validations stay.
      if (hasPhysicalMethods) {
        if (isAdmin) {
          const dispensedError = validateDispensedBalance(selectedDispensedMethod, numRequested);
          if (dispensedError) {
            setError(dispensedError);
            return;
          }
        }
      } else if (isAdmin && numRequested > availableCashBsS) {
        setError(`El monto solicitado (${formatSecondary(numRequested)}) supera el efectivo disponible en caja (${formatSecondary(availableCashBsS)}).`);
        return;
      }

      if (!selectedMethod) {
        setError('Seleccione un método de pago electrónico.');
        return;
      }

      const normalizedReference = normalizePaymentReference(reference);
      const referenceValidationError = validatePaymentReference(referenceMethod, normalizedReference);
      if (referenceValidationError) {
        setError(referenceValidationError);
        return;
      }

      if (!hasResolvedCommission) {
        setError(COMMISSION_UNAVAILABLE_MESSAGE);
        return;
      }

      setLoading(true);
      try {
        const payload = buildCashAdvancePayload({
          sessionId,
          requestedAmountLocal: numRequested,
          paymentMethodId: selectedMethod.id,
          paymentMethodName: selectedMethod.name,
          isTransfer,
          reference: normalizedReference,
          exchangeRate: effectiveExchangeRate,
          mode,
          cashierId: user?.id,
          userName: user?.name || user?.fullName || 'Usuario',
          dispensedCashPaymentMethodId: selectedDispensedMethod?.paymentMethodId ?? null,
          dispensedAmount: selectedDispensedMethod ? numRequested : null,
          receivedPaymentMethodId: selectedMethod.id,
        });
        const res = await submitCashAdvanceAttempt({
          holder: attemptHolderRef.current,
          payload,
          signatureParams: {
            dispensedCurrencyCode,
            receiverCurrencyCode,
          },
        });

        const invoiceMsg = res?.invoiceNumber ? ` (Factura N° ${res.invoiceNumber})` : '';
        const collectedMsg = hasResolvedCommission && selectedMethod
          ? ` Cobro en ${selectedMethod.name}: ${formatReceiver(totalChargedInReceiver)}.`
          : '';
        setSuccessInfo(
          `Adelanto de ${formatDispensed(numRequested)} procesado con éxito${invoiceMsg}.${collectedMsg} Registrado en Historial de Ventas.`
        );

        setTimeout(() => {
          handleClose();
          if (onSuccess) onSuccess();
        }, 1800);
      } catch (err) {
        console.error('Error procesando adelanto:', err);
        setError(typeof err === 'string' ? err : err.message || 'Error al procesar el adelanto de efectivo.');
      } finally {
        setLoading(false);
      }
    } finally {
      submitLockRef.current = false;
    }
  };

  const footer = successInfo ? null : (
    <>
      <button
        type="button"
        className="regmod-btn regmod-btn--secondary"
        onClick={handleClose}
        disabled={loading}
      >
        Cancelar
      </button>
      <button
        type="submit"
        form="cash-advance-form"
        className="regmod-btn regmod-btn--primary"
        disabled={loading || numRequested <= 0 || !hasResolvedCommission || !hasRate || (hasPhysicalMethods && !selectedDispensedMethod) || Boolean(referenceError)}
      >
        {loading && <Loader2 size={16} className="animate-spin" />}
        Procesar adelanto
      </button>
    </>
  );

  return (
    <Modal
      isOpen={isOpen}
      onClose={handleClose}
      title={(
        <span className="regmod-title-stack">
          <span className="regmod-title-main">Adelanto de efectivo</span>
          <span className="regmod-title-sub">Retiro físico con cobro electrónico</span>
        </span>
      )}
      icon={<Banknote size={17} />}
      footer={footer}
      maxWidth="560px"
    >
      {successInfo ? (
        <div className="p-4 text-center">
          <CheckCircle2 size={48} className="color-success mb-2 inline-block animate-bounce" />
          <h4 className="font-bold text-lg mb-2">¡Operación completada!</h4>
          <p className="text-muted text-sm">{successInfo}</p>
        </div>
      ) : (
        <form id="cash-advance-form" onSubmit={handleSubmit} className="regmod-form cash-advance-form">
          {isAdmin && (
            <div className="regmod-availability">
              <span className="regmod-availability-label">Disponible en método físico</span>
              <span className="regmod-availability-value">{availableDisplay}</span>
            </div>
          )}

          {isOpen && !hasRate && (
            <div className="regmod-alert regmod-alert--warning" role="alert" data-testid="cash-advance-missing-rate">
              <AlertTriangle size={16} />
              <span>No hay una tasa de cambio vigente cargada. Sincronice o configure la tasa antes de procesar un adelanto.</span>
            </div>
          )}

          {error && error !== COMMISSION_UNAVAILABLE_MESSAGE && (
            <div className="regmod-alert regmod-alert--danger" role="alert">
              <AlertCircle size={16} />
              <span>{error}</span>
            </div>
          )}

          {!hasResolvedCommission && (
            <div className="regmod-alert regmod-alert--danger" role="alert">
              <AlertTriangle size={16} />
              <span>{COMMISSION_UNAVAILABLE_MESSAGE}</span>
            </div>
          )}

          {hasPhysicalMethods && (
            <div className="regmod-field">
              <label className="regmod-field-label" htmlFor="cash-advance-dispensed-method">
                1. Método físico que entrega el efectivo *
              </label>
              <select
                id="cash-advance-dispensed-method"
                className="regmod-select"
                value={selectedDispensedMethodId}
                onChange={(e) => {
                  setSelectedDispensedMethodId(e.target.value);
                  setReference('');
                  setError('');
                }}
                required
              >
                {physicalMethods.map((method) => (
                  <option key={method.paymentMethodId} value={method.paymentMethodId}>
                    {formatPhysicalMethodLabel(method)}{isAdmin ? ` — Disponible: ${formatPhysicalMethodAmount(method, resolvePhysicalMethodBalance(method))}` : ''}
                  </option>
                ))}
              </select>
              {projectedDispensedDisplay && (
                <small className="regmod-help">{projectedDispensedDisplay}</small>
              )}
            </div>
          )}

          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="cash-advance-amount">
              {hasPhysicalMethods ? '2' : '1'}. Monto entregado al cliente *
            </label>
            <div className="regmod-currency-field">
              <span className="regmod-currency-prefix" aria-hidden="true">{dispensedSymbol}</span>
              <input
                id="cash-advance-amount"
                type="text"
                inputMode={dispensedRequiresInteger ? 'numeric' : 'decimal'}
                maxLength={dispensedRequiresInteger ? 12 : 15}
                className="regmod-currency-input"
                placeholder="0"
                value={amountBsS}
                onChange={(e) => setAmountBsS(dispensedRequiresInteger
                  ? sanitizeIntegerInput(e.target.value)
                  : sanitizeDecimalInput(e.target.value))}
                onPaste={(e) => {
                  e.preventDefault();
                  const pasted = e.clipboardData?.getData('text') ?? '';
                  setAmountBsS(dispensedRequiresInteger
                    ? sanitizeIntegerInput(pasted)
                    : sanitizeDecimalInput(pasted));
                }}
                onKeyDown={handleKeyDown}
                required
                aria-describedby="cash-advance-amount-help"
                data-autofocus=""
              />
            </div>
            <small id="cash-advance-amount-help" className="regmod-help">
              {dispensedRequiresInteger
                ? 'Solo números enteros sin decimales (ej. 10, 50, 100).'
                : 'Puede incluir centavos (ej. 10,50).'}
            </small>
          </div>

          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="cash-advance-charge-method">
              {hasPhysicalMethods ? '3' : '2'}. Método de cobro al cliente (Solo electrónico) *
            </label>
            <select
              id="cash-advance-charge-method"
              className="regmod-select"
              value={selectedMethodId}
              onChange={(e) => {
                setSelectedMethodId(e.target.value);
                setReference('');
                setError('');
              }}
              required
            >
              {paymentMethods.map((m) => (
                <option key={m.id} value={m.id}>
                  {m.name}
                </option>
              ))}
            </select>
          </div>

          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="cash-advance-reference">
              Referencia {referenceRequired ? '*' : '(opcional)'}
            </label>
            <div className="regmod-currency-field">
              <input
                id="cash-advance-reference"
                type="text"
                maxLength={100}
                className="regmod-currency-input"
                placeholder={referenceRequired ? 'N° de referencia requerido (mín. 5)' : 'N° de comprobante (opcional)'}
                value={reference}
                onChange={(e) => {
                  setReference(sanitizePaymentReferenceInput(e.target.value));
                  if (error) setError('');
                }}
                disabled={loading}
                aria-required={referenceRequired ? 'true' : undefined}
              />
            </div>
            {referenceRequired && referenceError && (
              <small className="regmod-help regmod-help--error" role="alert">
                {referenceError}
              </small>
            )}
          </div>

          <div className="regmod-summary">
            <div className="regmod-summary-title">Resumen financiero</div>

            <div className="regmod-summary-row regmod-summary-row--negative">
              <span>Salida de efectivo de caja:</span>
              <span>-{formatDispensed(numRequested)}</span>
            </div>

            <div className="regmod-summary-row regmod-summary-row--positive">
              <span>{commissionLabel}</span>
              <span>{hasResolvedCommission ? `+${formatDispensed(commissionAmount)}` : '—'}</span>
            </div>

            <div className="regmod-summary-divider" />

            <div className="regmod-summary-total">
              <span>Total a cobrar al cliente</span>
              <span className="regmod-summary-total-value">
                {hasResolvedCommission ? formatReceiver(totalChargedInReceiver) : '—'}
                {isDual && hasResolvedCommission && (
                  <span className="regmod-summary-total-usd">
                    {receiverCurrencyCode === localCurrencyCode
                      ? formatPrimary(totalChargedUsd)
                      : formatSecondary(totalChargedBsS)}
                  </span>
                )}
              </span>
            </div>
          </div>
        </form>
      )}
    </Modal>
  );
}
