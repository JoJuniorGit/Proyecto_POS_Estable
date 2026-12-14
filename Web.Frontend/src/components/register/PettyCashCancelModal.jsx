import { useEffect, useState } from 'react';
import Modal from '../ui/Modal';
import { CircleX, Loader2, AlertCircle, ShieldAlert } from 'lucide-react';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { useAuthorization } from '../authorization/AuthorizationProvider';
import {
  cancelPettyCashExpense,
  getPettyCashCategoryLabel,
} from '../../services/pettyCashApi';
import {
  getWebTerminalLabel,
  submitPettyCashWithAuthorization,
} from '../../services/pettyCashAuthorization';
import {
  getPettyCashVoucherCode,
  requiresPettyCashCancellationAuthorization,
  resolveLocalCurrencyProfile,
  validatePettyCashCancelReason,
} from './registerFormLogic';
import './RegisterModals.css';
import './PettyCashModals.css';

/**
 * T5 (Paso 13 / 8.188, S5) + residual 3: anulación lógica de un gasto de caja chica. Admin anula
 * directo con motivo obligatorio (el servidor genera la reversa compensatoria con los snapshots
 * congelados). Manager y Cashier requieren autorización supervisora: al confirmar se abre el
 * diálogo de espera con el contexto exacto del gasto (403 del servidor) y, al aprobarse, se
 * reintenta UNA vez con X-Authorization-Token. Nunca se reintenta a ciegas.
 */
export default function PettyCashCancelModal({
  isOpen,
  onClose,
  expense,
  role,
  onSuccess,
}) {
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual } = resolveLocalCurrencyProfile(profile);
  const { startWait } = useAuthorization();
  const [reason, setReason] = useState('');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [authorizationMessage, setAuthorizationMessage] = useState('');

  const requiresSupervisor = requiresPettyCashCancellationAuthorization(role);

  useEffect(() => {
    if (!isOpen) return;
    setReason('');
    setLoading(false);
    setError('');
    setAuthorizationMessage('');
  }, [isOpen]);

  const voucherCode = getPettyCashVoucherCode(expense || {});
  const categoryLabel = expense ? getPettyCashCategoryLabel(expense.category) : '—';
  const amountSummary = expense
    ? `${formatSecondary(expense.amountBsS)}${isDual ? ` · ${formatPrimary(expense.amountUsd)}` : ''}`
    : '—';
  const reasonReady = reason.trim().length >= 5;

  async function handleSubmit(event) {
    event.preventDefault();
    setError('');
    setAuthorizationMessage('');

    if (!expense?.id) {
      setError('No se detectó el gasto a anular. Actualice el listado del turno.');
      return;
    }

    const validation = validatePettyCashCancelReason(reason);
    if (validation) {
      setError(validation);
      return;
    }

    setLoading(true);
    try {
      const outcome = await submitPettyCashWithAuthorization({
        submit: (options) => cancelPettyCashExpense(expense.id, reason, options),
        startWait,
        terminal: getWebTerminalLabel(),
        formatBsS: formatSecondary,
        formatUSD: formatPrimary,
      });

      if (!outcome.ok) {
        setAuthorizationMessage(outcome.message);
        return;
      }

      onSuccess?.(outcome.result);
      onClose?.();
    } catch (err) {
      console.error('Error anulando el gasto de caja chica:', err);
      setError(err?.message || 'No se pudo anular el gasto de caja chica.');
    } finally {
      setLoading(false);
    }
  }

  const footer = (
    <div className="pcm-footer-content">
      <span className="regmod-help">Los campos con * son obligatorios.</span>
      <div className="pcm-footer-actions">
        <button
          type="button"
          className="regmod-btn regmod-btn--secondary"
          onClick={onClose}
          disabled={loading}
        >
          Cancelar
        </button>
        <button
          type="submit"
          form="petty-cash-cancel-form"
          className="regmod-btn regmod-btn--danger"
          disabled={loading || !reasonReady}
        >
          {loading && <Loader2 size={16} className="animate-spin" />}
          Confirmar anulación
        </button>
      </div>
    </div>
  );

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      title="Anular gasto de caja chica"
      maxWidth="520px"
      className="pcm-modal pcm-modal--danger"
      icon={<CircleX size={17} />}
      iconTone="danger"
      headerExtra={<span className="modal-header-pill">{voucherCode}</span>}
      footer={footer}
    >
      <form id="petty-cash-cancel-form" onSubmit={handleSubmit} className="pcm-form">
        {error && (
          <div className="regmod-alert regmod-alert--danger" role="alert">
            <AlertCircle size={16} />
            <span>{error}</span>
          </div>
        )}

        {authorizationMessage && (
          <div className="regmod-alert regmod-alert--warning" role="alert">
            <ShieldAlert size={16} />
            <span>{authorizationMessage}</span>
          </div>
        )}

        <div className="pcm-cancel-card">
          <span className="pcm-cancel-concept">{expense?.concept || '—'}</span>
          <span className="pcm-cancel-meta">{expense?.beneficiary || '—'}</span>
          <span className="pcm-cancel-meta">{categoryLabel}</span>
          <span className="pcm-cancel-amounts">{amountSummary}</span>
        </div>

        {requiresSupervisor && (
          <div className="regmod-alert regmod-alert--warning">
            <ShieldAlert size={16} />
            <span>
              La anulación de un gasto de caja chica requiere autorización de un Administrador o
              Supervisor. Al confirmar se abrirá la espera de autorización y la anulación se
              completará cuando la solicitud sea aprobada.
            </span>
          </div>
        )}

        <div className="pcm-field">
          <div className="pcm-label-row">
            <label className="regmod-field-label" htmlFor="petty-cash-cancel-reason">
              Motivo de la anulación *
            </label>
            <span className="pcm-counter">{reason.length} / 500</span>
          </div>
          <textarea
            id="petty-cash-cancel-reason"
            className="pcm-textarea"
            rows={3}
            maxLength={500}
            placeholder="Ej. Comprobante duplicado; el gasto se registró dos veces."
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            disabled={loading}
            data-autofocus
          />
        </div>

        <p className="pcm-note-strip">
          La anulación conserva el registro histórico y genera una reversa compensatoria con los
          montos y la tasa originales (efecto neto 0 en la gaveta).
        </p>
      </form>
    </Modal>
  );
}
