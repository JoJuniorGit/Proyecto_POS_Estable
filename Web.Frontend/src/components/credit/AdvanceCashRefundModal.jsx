import { useEffect, useMemo, useState } from 'react';
import Modal from '../ui/Modal';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { refundCustomerAdvanceCash } from '../../services/customerCreditApi';
import { submitCustomerAdvanceRefundWithAuthorization } from '../../services/customerAdvanceAuthorization';
import { useOptionalAuthorization } from '../authorization/AuthorizationProvider';
import { formatNumberEs } from '../../utils/formatters';
import { roundUsd } from '../../utils/money';
import { AlertCircle, Banknote, Loader2, ShieldAlert } from 'lucide-react';
import '../register/RegisterModals.css';
import './credit-advances.css';

function parseAmountValue(raw) {
  if (typeof raw !== 'string') return Number(raw) || 0;
  let clean = raw.trim();
  if (!clean) return 0;
  if (clean.includes(',') && !clean.includes('.')) clean = clean.replace(',', '.');
  else if (clean.includes(',') && clean.includes('.')) {
    clean = clean.lastIndexOf(',') > clean.lastIndexOf('.')
      ? clean.replace(/\./g, '').replace(',', '.')
      : clean.replace(/,/g, '');
  }
  const num = Number(clean);
  return Number.isFinite(num) ? num : 0;
}

function resolveMethodIso(method) {
  const raw = String(method?.currency || '').trim().toUpperCase();
  if (raw === 'USD' || raw === '$') return 'USD';
  return 'VES';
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
  initialCurrency = 'VES',
  isAdmin = false,
  onSuccess,
}) {
  const authContext = useOptionalAuthorization();
  const startWait = authContext?.startWait;
  const isDual = Boolean(detail?.isDual);
  const [currency, setCurrency] = useState(initialCurrency || 'VES');
  const [cashMethods, setCashMethods] = useState([]);
  const [cashMethodId, setCashMethodId] = useState('');
  const [amountText, setAmountText] = useState('');
  const [reason, setReason] = useState('');
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [error, setError] = useState(null);
  const [submitAttempted, setSubmitAttempted] = useState(false);

  useEffect(() => {
    if (!isOpen) return undefined;
    const defaultCur = !isDual
      ? (detail?.primaryCurrencyCode || 'USD')
      : (initialCurrency === 'USD' ? 'USD' : 'VES');
    setCurrency(defaultCur);
    setAmountText('');
    setReason('');
    setError(null);
    setSubmitAttempted(false);

    getActivePaymentMethods()
      .then((list) => {
        setCashMethods((list || []).filter((m) => m.isActive !== false && m.isCash));
      })
      .catch(() => setCashMethods([]));
  }, [isOpen, isDual, detail?.primaryCurrencyCode, initialCurrency]);

  const matchingMethods = useMemo(
    () => cashMethods.filter((m) => resolveMethodIso(m) === currency),
    [cashMethods, currency]
  );

  useEffect(() => {
    if (matchingMethods.length === 0) {
      setCashMethodId('');
      return;
    }
    if (!matchingMethods.some((m) => String(m.id) === String(cashMethodId))) {
      setCashMethodId(String(matchingMethods[0].id));
    }
  }, [matchingMethods, cashMethodId]);

  const availableBalance = currency === 'USD'
    ? Number(detail?.balanceUsd || 0)
    : Number(detail?.balanceLocal || 0);
  const symbol = currency === 'USD'
    ? (detail?.primaryCurrencySymbol || '$')
    : (detail?.localCurrencySymbol || 'Bs.S');
  const parsedAmount = Math.max(0, parseAmountValue(amountText));
  const projection = computeAdvanceRefundProjection(availableBalance, parsedAmount);
  const reasonCounter = getAdvanceRefundReasonCounter(reason);

  const validationError = useMemo(() => {
    if (availableBalance <= 0) return 'Este bolsillo no posee saldo disponible para devolver.';
    if (!cashMethodId) return 'No hay un método de efectivo físico activo para esta moneda.';
    if (parsedAmount <= 0) return 'Ingrese el monto a devolver en efectivo.';
    if (parsedAmount > availableBalance + 0.001) return `El retiro supera el saldo disponible (${symbol} ${formatNumberEs(availableBalance)}).`;
    if (reason.trim().length < 5) return 'Ingrese un motivo obligatorio (mínimo 5 caracteres).';
    return null;
  }, [availableBalance, cashMethodId, parsedAmount, symbol, reason]);

  const footerHint = parsedAmount <= 0
    ? 'Ingrese el monto a devolver en efectivo'
    : (validationError && !projection.exceeds ? validationError : '');

  const handleFillFullPocket = () => {
    if (availableBalance > 0) setAmountText(formatNumberEs(availableBalance));
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    if (isSubmitting || !detail?.customerId) return;
    setSubmitAttempted(true);
    if (validationError) return;

    setIsSubmitting(true);
    setError(null);
    try {
      const payload = {
        currency,
        amount: roundUsd(parsedAmount),
        dispensedCashPaymentMethodId: Number(cashMethodId),
        reason: reason.trim(),
      };
      const attemptKey = `adv-ref-${detail.customerId}-${Date.now()}`;
      const outcome = await submitCustomerAdvanceRefundWithAuthorization({
        submit: (opts) => refundCustomerAdvanceCash(detail.customerId, payload, opts),
        startWait,
        getIdempotencyKey: () => attemptKey,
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
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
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
              onClick={onClose}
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
              onChange={(e) => setCurrency(e.target.value)}
              disabled={!isDual || isSubmitting}
            >
              {isDual && <option value="VES">{detail?.localCurrencySymbol || 'Bs.S'} (Local)</option>}
              <option value="USD">{detail?.primaryCurrencySymbol || '$'} (Divisas USD)</option>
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
              onChange={(e) => setCashMethodId(e.target.value)}
              disabled={isSubmitting}
            >
              {matchingMethods.map((m) => (
                <option key={m.id} value={m.id}>{m.name}</option>
              ))}
            </select>
          </div>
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
                className="regmod-currency-input"
                placeholder="0,00"
                value={amountText}
                onChange={(e) => setAmountText(e.target.value)}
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
