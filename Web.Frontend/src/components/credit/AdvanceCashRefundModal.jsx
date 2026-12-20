import { useEffect, useMemo, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import { getActivePaymentMethods } from '../../services/paymentApi';
import {
  executeIdempotentAttempt,
  refundCustomerAdvanceCash,
} from '../../services/customerCreditApi';
import { submitCustomerAdvanceRefundWithAuthorization } from '../../services/customerAdvanceAuthorization';
import { useOptionalAuthorization } from '../authorization/AuthorizationProvider';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { normalizeCurrencyCode } from '../../utils/monetaryProfile';
import { createIdempotentAttemptHolder, generateIdempotencyKey } from '../../utils/idempotency';
import { normalizePaymentReference, sanitizePaymentReferenceInput, validatePaymentReference } from '../../utils/paymentReference';
import { formatNumberEs } from '../../utils/formatters';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import { roundUsd } from '../../utils/money';
import { parseCreditAmount, resolveCreditPocketProfile } from './creditLogic';
import { AlertCircle, Banknote, Loader2, ShieldAlert } from 'lucide-react';
import '../register/RegisterModals.css';
import './credit-advances.css';

export function resolveRefundDefaultCurrency(creditPocket, initialCurrency) {
  const requested = normalizeCurrencyCode(initialCurrency);
  if (!creditPocket?.isDual) {
    return creditPocket?.primaryCurrencyCode || 'USD';
  }
  if (requested && requested === creditPocket.primaryCurrencyCode && creditPocket.showsUsdPocket) {
    return creditPocket.primaryCurrencyCode;
  }
  if (requested && requested === creditPocket.localCurrencyCode && creditPocket.showsLocalPocket) {
    return creditPocket.localCurrencyCode;
  }
  return creditPocket.showsLocalPocket
    ? creditPocket.localCurrencyCode
    : creditPocket.primaryCurrencyCode;
}

/**
 * Cash methods offered for an advance refund: active, physical cash and enabled for refunds.
 * A missing allowForRefund means true (entity default); an explicit false always excludes.
 */
export function filterAdvanceRefundMethods(methods) {
  if (!Array.isArray(methods)) return [];
  return methods.filter(
    (method) => method && method.isActive !== false && method.isCash && method.allowForRefund !== false
  );
}

export function matchesRefundCashMethod(method, targetCurrencyCode, fallbackLocalCurrencyCode) {
  if (!method || method.isActive === false || !method.isCash) return false;
  const target = normalizeCurrencyCode(targetCurrencyCode);
  if (!target) return false;
  const raw = typeof method.currency === 'string' ? method.currency.trim() : '';
  const methodCurrency = raw === '$'
    ? 'USD'
    : (normalizeCurrencyCode(raw) || normalizeCurrencyCode(fallbackLocalCurrencyCode));
  return methodCurrency === target;
}

export function buildAdvanceRefundSignature(customerId, payload = {}) {
  const reference = normalizePaymentReference(
    payload.paymentReference ?? payload.referenceNumber ?? payload.reference
  );
  return JSON.stringify({
    kind: 'advance-cash-refund',
    customerId: Number(customerId) || 0,
    currency: normalizeCurrencyCode(payload.currency) || null,
    amount: roundUsd(Number(payload.amount) || 0),
    dispensedCashPaymentMethodId: Number(payload.dispensedCashPaymentMethodId) || null,
    paymentReference: reference || null,
    reason: typeof payload.reason === 'string' ? payload.reason.trim() : '',
  });
}

export async function submitAdvanceCashRefundAttempt({
  holder,
  customerId,
  payload,
  startWait,
  submitFn = refundCustomerAdvanceCash,
}) {
  const waitHandler = typeof startWait === 'function' ? startWait : async () => ({ ok: false });
  return await executeIdempotentAttempt({
    holder,
    signature: buildAdvanceRefundSignature(customerId, payload),
    submit: (idempotencyKey) => submitCustomerAdvanceRefundWithAuthorization({
      submit: (opts) => submitFn(customerId, payload, opts),
      startWait: waitHandler,
      getIdempotencyKey: () => idempotencyKey,
    }),
    isCommitted: (outcome) => outcome?.ok === true,
  });
}

export function computeAdvanceRefundProjection(available, amount) {
  const base = Number(available) || 0;
  const value = Number(amount) || 0;
  const remaining = base - value;
  return { remaining, exceeds: remaining < -0.001 };
}

export function getAdvanceRefundReasonCounter(reason) {
  const length = String(reason ?? '').trim().length;
  if (length === 0) return { text: '0 / 5 mín.', tone: 'neutral' };
  if (length < 5) return { text: `${length} / 5 mín.`, tone: 'amber' };
  return { text: `✓ ${length} caracteres`, tone: 'emerald' };
}

export default function AdvanceCashRefundModal({
  isOpen,
  onClose,
  detail,
  initialCurrency = null,
  isAdmin = false,
  onSuccess,
}) {
  const authContext = useOptionalAuthorization();
  const startWait = authContext?.startWait;
  const { profile: monetaryProfile } = useMonetaryProfile();
  const creditPocket = useMemo(
    () => resolveCreditPocketProfile(detail, monetaryProfile),
    [detail, monetaryProfile]
  );
  const defaultCurrency = resolveRefundDefaultCurrency(creditPocket, initialCurrency);

  const attemptHolderRef = useRef(null);
  const submitLockRef = useRef(false);
  if (!attemptHolderRef.current) {
    attemptHolderRef.current = createIdempotentAttemptHolder(() => generateIdempotencyKey('adv-ref'));
  }

  const [currency, setCurrency] = useState(defaultCurrency);
  const [cashMethods, setCashMethods] = useState([]);
  const [cashMethodId, setCashMethodId] = useState('');
  const [amountText, setAmountText] = useState('');
  const [reference, setReference] = useState('');
  const [reason, setReason] = useState('');
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [error, setError] = useState(null);
  const [submitAttempted, setSubmitAttempted] = useState(false);

  useEffect(() => {
    if (!isOpen) {
      attemptHolderRef.current.reset();
      return undefined;
    }
    let cancelled = false;
    attemptHolderRef.current.reset();
    setCurrency(defaultCurrency);
    setAmountText('');
    setReference('');
    setReason('');
    setError(null);
    setSubmitAttempted(false);

    getActivePaymentMethods()
      .then((list) => {
        if (!cancelled) {
          setCashMethods(filterAdvanceRefundMethods(list));
        }
      })
      .catch(() => {
        if (!cancelled) setCashMethods([]);
      });

    return () => {
      cancelled = true;
    };
  }, [isOpen, defaultCurrency]);

  const matchingMethods = useMemo(
    () => cashMethods.filter((m) => matchesRefundCashMethod(m, currency, creditPocket.localCurrencyCode)),
    [cashMethods, currency, creditPocket.localCurrencyCode]
  );

  useEffect(() => {
    if (matchingMethods.length === 0) {
      setCashMethodId('');
      return;
    }
    if (!matchingMethods.some((m) => String(m.id) === String(cashMethodId))) {
      setCashMethodId(String(matchingMethods[0].id));
      setReference('');
    }
  }, [matchingMethods, cashMethodId]);

  const isUsdSelected = normalizeCurrencyCode(currency) === 'USD' && creditPocket.showsUsdPocket;
  const availableBalance = isUsdSelected
    ? Number(detail?.balanceUsd || 0)
    : Number(detail?.balanceLocal || 0);
  const symbol = isUsdSelected
    ? creditPocket.primaryCurrencySymbol
    : creditPocket.localCurrencySymbol;
  const parsedAmount = Math.max(0, parseCreditAmount(amountText, currency));
  const projection = computeAdvanceRefundProjection(availableBalance, parsedAmount);
  const reasonCounter = getAdvanceRefundReasonCounter(reason);
  const selectedCashMethod = matchingMethods.find((m) => String(m.id) === String(cashMethodId)) || null;
  const referenceRequired = Boolean(selectedCashMethod?.requiresReference);
  const referenceError = validatePaymentReference(selectedCashMethod, reference);

  const validationError = useMemo(() => {
    if (availableBalance <= 0) return 'Este bolsillo no posee saldo disponible para devolver.';
    if (!cashMethodId) return 'No hay un método de efectivo físico activo para esta moneda.';
    if (parsedAmount <= 0) return 'Ingrese el monto a devolver en efectivo.';
    if (parsedAmount > availableBalance + 0.001) return `El retiro supera el saldo disponible (${symbol} ${formatNumberEs(availableBalance)}).`;
    if (reason.trim().length < 5) return 'Ingrese un motivo obligatorio (mínimo 5 caracteres).';
    if (referenceError) return referenceError;
    return null;
  }, [availableBalance, cashMethodId, parsedAmount, symbol, reason, referenceError]);

  const footerHint = parsedAmount <= 0
    ? 'Ingrese el monto a devolver en efectivo'
    : (validationError && !projection.exceeds ? validationError : '');

  const handleClose = () => {
    attemptHolderRef.current.reset();
    onClose?.();
  };

  const handleFillFullPocket = () => {
    if (availableBalance > 0) setAmountText(formatNumberEs(availableBalance));
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    if (submitLockRef.current || isSubmitting || !detail?.customerId) return;
    submitLockRef.current = true;
    try {
      setSubmitAttempted(true);
      if (validationError) return;

      setIsSubmitting(true);
      setError(null);
      try {
        const normalizedReference = normalizePaymentReference(reference);
        const payload = {
          currency,
          amount: roundUsd(parsedAmount),
          dispensedCashPaymentMethodId: Number(cashMethodId),
          reason: reason.trim(),
          ...(normalizedReference ? { referenceNumber: normalizedReference } : {}),
        };
        const outcome = await submitAdvanceCashRefundAttempt({
          holder: attemptHolderRef.current,
          customerId: detail.customerId,
          payload,
          startWait,
        });

        if (!outcome.ok) {
          setError(outcome.message || 'No se pudo completar el retiro de efectivo.');
          return;
        }

        onSuccess?.(outcome.result);
      } catch (err) {
        setError(err?.message || 'Error al devolver el efectivo del anticipo.');
      } finally {
        setIsSubmitting(false);
      }
    } finally {
      submitLockRef.current = false;
    }
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={handleClose}
      title={(
        <span className="adv-title-row">
          <span>Devolución en efectivo de anticipo</span>
          {detail?.customerName ? (
            <span className="modal-header-pill adv-client-chip" title={detail.customerName}>
              {detail.customerName}
            </span>
          ) : null}
        </span>
      )}
      maxWidth="520px"
      icon={<Banknote size={17} />}
      iconTone="amber"
      footer={(
        <div className="adv-footer-content">
          <span className="adv-footer-hint">{footerHint}</span>
          <div className="adv-footer-actions">
            <button
              type="button"
              className="regmod-btn regmod-btn--secondary"
              onClick={handleClose}
              disabled={isSubmitting}
            >
              Cancelar
            </button>
            <button
              type="submit"
              form="advance-refund-form"
              className="regmod-btn regmod-btn--primary"
              disabled={isSubmitting || Boolean(validationError)}
            >
              {isSubmitting && <Loader2 size={15} className="animate-spin" />}
              {isSubmitting ? 'Procesando...' : 'Confirmar retiro'}
            </button>
          </div>
        </div>
      )}
    >
      <form id="advance-refund-form" className="regmod-form" onSubmit={handleSubmit}>
        <div className="adv-kpi-card">
          <div className="adv-kpi-cell">
            <span className="adv-kpi-label">DISPONIBLE EN BOLSILLO</span>
            <span className="adv-kpi-value">{`${symbol} ${formatNumberEs(availableBalance)}`}</span>
          </div>
          <span className={`adv-delta-pill${parsedAmount > 0 ? ' is-amber' : ''}${projection.exceeds ? ' is-danger' : ''}`}>
            {`− ${parsedAmount > 0 ? `${symbol} ` : ''}${formatNumberEs(parsedAmount)} \u2192`}
          </span>
          <div className="adv-kpi-cell adv-kpi-cell--end">
            <span className="adv-kpi-label">SALDO RESTANTE</span>
            <span className={`adv-kpi-value${parsedAmount > 0 && !projection.exceeds ? ' is-positive' : ''}${projection.exceeds ? ' is-danger' : ''}`}>
              {`${symbol} ${formatNumberEs(projection.remaining)}`}
            </span>
          </div>
        </div>

        <div className="adv-form-grid">
          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="advance-refund-pocket">
              Bolsillo de origen
            </label>
            <select
              id="advance-refund-pocket"
              className="regmod-select"
              value={currency}
              onChange={(e) => {
                setCurrency(e.target.value);
                setReference('');
                setError(null);
              }}
              disabled={!creditPocket.isDual || isSubmitting}
            >
              {creditPocket.showsLocalPocket && (
                <option value={creditPocket.localCurrencyCode}>
                  {creditPocket.localCurrencySymbol} ({creditPocket.isDual ? 'Local' : creditPocket.localCurrencyLabel})
                </option>
              )}
              {creditPocket.showsUsdPocket && (
                <option value={creditPocket.primaryCurrencyCode}>
                  {creditPocket.primaryCurrencySymbol} (Divisas {creditPocket.primaryCurrencyCode})
                </option>
              )}
            </select>
          </div>

          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="advance-refund-cash-method">
              Caja / Efectivo físico
            </label>
            <select
              id="advance-refund-cash-method"
              className="regmod-select"
              value={cashMethodId}
              onChange={(e) => {
                setCashMethodId(e.target.value);
                setReference('');
                setError(null);
              }}
              disabled={isSubmitting}
            >
              {matchingMethods.map((m) => (
                <option key={m.id} value={m.id}>{m.name}</option>
              ))}
            </select>
          </div>
        </div>

        <div className="regmod-field">
          <label className="regmod-field-label" htmlFor="advance-refund-reference">
            Referencia {referenceRequired ? '*' : '(opcional)'}
          </label>
          <input
            id="advance-refund-reference"
            type="text"
            maxLength={100}
            className="adv-input"
            placeholder={referenceRequired ? 'N° de referencia requerido (mín. 5)' : 'N° de comprobante (opcional)'}
            value={reference}
            onChange={(e) => {
              setReference(sanitizePaymentReferenceInput(e.target.value));
              if (error) setError(null);
            }}
            disabled={isSubmitting}
            aria-required={referenceRequired ? 'true' : undefined}
          />
          {referenceRequired && referenceError && (
            <small className="regmod-help regmod-help--error" role="alert">
              {referenceError}
            </small>
          )}
        </div>

        <div className="regmod-field">
          <div className="adv-label-row">
            <label className="regmod-field-label" htmlFor="advance-refund-amount">
              Monto a devolver *
            </label>
            <span className="adv-max-hint">{`Máx: ${symbol} ${formatNumberEs(availableBalance)}`}</span>
          </div>
          <div className="adv-amount-row">
            <div className="regmod-currency-field">
              <span className="regmod-currency-prefix">{symbol}</span>
              <input
                id="advance-refund-amount"
                type="text"
                inputMode="decimal"
                maxLength={isUsdSelected ? 15 : 18}
                className="regmod-currency-input"
                placeholder="0,00"
                value={amountText}
                onChange={(e) => setAmountText(isUsdSelected
                  ? sanitizeDecimalInput(e.target.value)
                  : sanitizeDecimalInput(e.target.value, { allowLocalThousands: true }))}
                onPaste={(e) => {
                  e.preventDefault();
                  const pasted = e.clipboardData?.getData('text') ?? '';
                  setAmountText(isUsdSelected
                    ? sanitizeDecimalInput(pasted)
                    : sanitizeDecimalInput(pasted, { allowLocalThousands: true }));
                }}
                disabled={isSubmitting}
                data-autofocus=""
              />
            </div>
            <button
              type="button"
              className="adv-tonal-btn"
              onClick={handleFillFullPocket}
              disabled={isSubmitting || availableBalance <= 0}
            >
              Todo el bolsillo
            </button>
          </div>
        </div>

        <div className="regmod-field">
          <div className="adv-label-row">
            <label className="regmod-field-label" htmlFor="advance-refund-reason">
              Motivo de devolución *
            </label>
            <span className={`adv-reason-counter is-${reasonCounter.tone}`}>{reasonCounter.text}</span>
          </div>
          <textarea
            id="advance-refund-reason"
            className="adv-textarea"
            rows={2}
            maxLength={500}
            placeholder="Detalle el motivo de la devolución en efectivo..."
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            disabled={isSubmitting}
          />
        </div>

        <div className="regmod-alert regmod-alert--warning adv-policy-strip" role="note">
          <ShieldAlert size={15} aria-hidden="true" />
          <span>
            {isAdmin
              ? 'Como Administrador autenticado, la devolución se aprobará directamente al confirmar.'
              : 'Política de seguridad: el retiro de efectivo exige autorización remota o presencial de un Administrador.'}
          </span>
        </div>

        {(error || projection.exceeds || (submitAttempted && validationError)) && (
          <div className="regmod-alert regmod-alert--danger" role="alert">
            <AlertCircle size={16} />
            <span>{error || validationError}</span>
          </div>
        )}
      </form>
    </Modal>
  );
}
