import { Clock } from 'lucide-react';
import { formatBsS, formatUSD } from '../../utils/formatters';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import './SaleRecoveryModal.css';

export default function SaleRecoveryModal({ isOpen, recovery, isProcessing = false, error = null, onRecover, onDiscard }) {
  const monetary = useMonetaryProfile();
  const isDualMode = monetary?.profile?.mode === 'Dual' || monetary?.mode === 'Dual';

  if (!isOpen) return null;

  const customerName = recovery?.customerName?.trim() || 'Sin cliente asignado';
  const itemCount = Number(recovery?.itemCount ?? 0);
  const itemsLabel = `${itemCount} ${itemCount === 1 ? 'artículo' : 'artículos'}`;
  const totalUSD = Number(recovery?.totalUSD || 0);
  const hasDraftBsS = recovery?.totalBsS != null && Number.isFinite(Number(recovery.totalBsS)) && Number(recovery.totalBsS) > 0;

  return (
    <div className="modal-overlay srm-overlay">
      <div
        className="modal-container card srm-container"
        role="dialog"
        aria-modal="true"
        aria-labelledby="sale-recovery-title"
        aria-describedby="sale-recovery-detail"
      >
        <div className="srm-header">
          <span className="srm-icon-badge" aria-hidden="true">
            <Clock size={20} />
          </span>
          <h3 id="sale-recovery-title" className="srm-title">Venta sin finalizar detectada</h3>
        </div>

        <div className="srm-summary-card">
          <div className="srm-summary-row">
            <span className="srm-summary-label">Cliente</span>
            <span className="srm-summary-value">{customerName}</span>
          </div>
          <div className="srm-summary-row">
            <span className="srm-summary-label">Artículos</span>
            <span className="srm-summary-value srm-tabular">{itemsLabel}</span>
          </div>
          <div className="srm-summary-row srm-summary-total-row">
            <span className="srm-summary-label">Total</span>
            <div className="srm-total-group">
              <span className="srm-total-usd srm-tabular">{formatUSD(totalUSD)}</span>
              {isDualMode && hasDraftBsS && (
                <span className="srm-total-bss srm-tabular">{formatBsS(Number(recovery.totalBsS))}</span>
              )}
            </div>
          </div>
        </div>

        <p id="sale-recovery-detail" className="srm-detail">
          ¿Desea retomar esta venta donde la dejó?
        </p>

        {error && (
          <div className="alert alert-danger srm-alert" role="alert">{error}</div>
        )}

        <div className="srm-actions">
          <button
            type="button"
            className="btn btn-outline srm-btn-discard"
            onClick={onDiscard}
          >
            Descartar
          </button>

          <button
            type="button"
            className="btn srm-btn-recover"
            disabled={isProcessing}
            onClick={onRecover}
          >
            {isProcessing ? 'Recuperando...' : 'Recuperar venta'}
          </button>
        </div>
      </div>
    </div>
  );
}
