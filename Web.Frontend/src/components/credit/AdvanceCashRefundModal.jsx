import { useEffect, useMemo, useState } from 'react';
import Modal from '../ui/Modal';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { refundCustomerAdvanceCash } from '../../services/customerCreditApi';
import { submitCustomerAdvanceRefundWithAuthorization } from '../../services/customerAdvanceAuthorization';
import { useOptionalAuthorization } from '../authorization/AuthorizationProvider';
import { formatNumberEs } from '../../utils/formatters';
import { AlertCircle, CheckCircle2, Loader2, ShieldAlert } from 'lucide-react';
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

  useEffect(() => {
    if (!isOpen) return undefined;
    const defaultCur = !isDual
      ? (detail?.primaryCurrencyCode || 'USD')
      : (initialCurrency === 'USD' ? 'USD' : 'VES');
    setCurrency(defaultCur);
    setAmountText('');
    setReason('');
    setError(null);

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

  const validationError = useMemo(() => {
    if (availableBalance <= 0) return 'Este bolsillo no posee saldo disponible para devolver.';
    if (!cashMethodId) return 'No hay un método de efectivo físico activo para esta moneda.';
    if (parsedAmount <= 0) return 'Ingrese el monto a devolver en efectivo.';
    if (parsedAmount > availableBalance + 0.001) return `El retiro supera el saldo disponible (${symbol} ${formatNumberEs(availableBalance)}).`;
    if (reason.trim().length < 5) return 'Ingrese un motivo obligatorio (mínimo 5 caracteres).';
    return null;
  }, [availableBalance, cashMethodId, parsedAmount, symbol, reason]);

  const handleSubmit = async (e) => {
    e.preventDefault();
    if (isSubmitting || validationError || !detail?.customerId) return;

    setIsSubmitting(true);
    setError(null);
    try {
      const payload = {
        currency,
        amount: Math.round(parsedAmount * 100) / 100,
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
    <Modal isOpen={isOpen} onClose={onClose} title="Devolución en Efectivo de Anticipo" maxWidth="520px">
      <form onSubmit={handleSubmit}>
        <div className="adv-banner" style={{ borderColor: '#f59e0b', background: 'rgba(245, 158, 11, 0.08)' }}>
          <div style={{ display: 'flex', gap: '8px', alignItems: 'center', fontWeight: 700, color: '#b45309' }}>
            <ShieldAlert size={16} />
            <span>{detail?.customerName}</span>
          </div>
          <small style={{ color: 'var(--text-muted)', display: 'block', marginTop: '4px' }}>
            {isAdmin
              ? 'Como Administrador autenticado, la devolución se aprobará directamente al confirmar.'
              : 'Política de seguridad: el retiro de efectivo exige autorización remota o presencial de un Administrador.'}
          </small>
        </div>

        <div className="form-row">
          <div className="form-group flex-1">
            <label className="form-label">Bolsillo</label>
            <select
              className="form-select"
              value={currency}
              onChange={(e) => setCurrency(e.target.value)}
              disabled={!isDual || isSubmitting}
            >
              {isDual && <option value="VES">{detail?.localCurrencySymbol || 'Bs.S'} (Local)</option>}
              <option value="USD">{detail?.primaryCurrencySymbol || '$'} (Divisas USD)</option>
            </select>
            <small style={{ color: '#059669', fontWeight: 600 }}>
              Disponible: {symbol} {formatNumberEs(availableBalance)}
            </small>
          </div>

          <div className="form-group flex-1">
            <label className="form-label">Caja / Efectivo físico</label>
            <select
              className="form-select"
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

        <div className="form-group">
          <label className="form-label">Monto a devolver ({symbol})</label>
          <div style={{ display: 'flex', gap: '8px' }}>
            <input
              type="text"
              inputMode="decimal"
              className="form-input font-bold"
              style={{ flex: 1 }}
              placeholder="0.00"
              value={amountText}
              onChange={(e) => setAmountText(e.target.value)}
              disabled={isSubmitting}
            />
            <button
              type="button"
              className="btn btn-outline"
              onClick={() => setAmountText(availableBalance > 0 ? availableBalance.toFixed(2) : '')}
              disabled={isSubmitting || availableBalance <= 0}
            >
              Todo el bolsillo
            </button>
          </div>
        </div>

        <div className="form-group">
          <label className="form-label">Motivo obligatorio (mín. 5 caracteres) *</label>
          <textarea
            className="form-input"
            rows={2}
            placeholder="Detalle el motivo de la devolución en efectivo..."
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            disabled={isSubmitting}
          />
        </div>

        {(error || validationError) && (
          <div className="alert alert-danger mt-2" style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <AlertCircle size={16} /> <span>{error || validationError}</span>
          </div>
        )}

        <div className="credit-modal-actions mt-3">
          <button type="button" className="btn btn-outline" onClick={onClose} disabled={isSubmitting}>Cancelar</button>
          <button type="submit" className="btn btn-primary" disabled={isSubmitting || Boolean(validationError)}>
            {isSubmitting ? <><Loader2 size={16} className="animate-spin" /> Procesando...</> : <><CheckCircle2 size={16} /> Confirmar Retiro</>}
          </button>
        </div>
      </form>
    </Modal>
  );
}
