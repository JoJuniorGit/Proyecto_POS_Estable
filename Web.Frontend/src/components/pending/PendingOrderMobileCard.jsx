import {
  ChevronDown,
  ChevronRight,
  CheckCircle,
  Edit2,
  LockOpen,
  Package,
  ShieldCheck,
  User,
} from 'lucide-react';
import { formatQuantity, effectiveTotalUsd } from '../../utils/formatters';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import PendingOrderLockBadge from './PendingOrderLockBadge';
import RowActionsMenu from '../shared/RowActionsMenu';

export default function PendingOrderMobileCard({ sale, isExpanded, lockInfo, isElevated, exchangeRate, onToggle, onCheckout, onEdit, onForceRelease }) {
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual } = resolveLocalCurrencyProfile(profile);
  const totalPaidUsd = sale.totalPaidUSD || 0;
  const remainingUsd = sale.remainingBalanceUSD || 0;
  const totalPaidBsS = (sale.payments || []).reduce((acc, p) => acc + (p.amountBsS > 0 ? p.amountBsS : (p.amount || 0) * (p.exchangeRate || exchangeRate)), 0);
  const remainingBsS = Math.max(0, (sale.totalBsS !== undefined && sale.totalBsS > 0 ? sale.totalBsS : remainingUsd * exchangeRate) - totalPaidBsS);
  // ANEXO XV: la deuda mostrada en $ es el inverso del Bs.S restante efectivo (no el canonico).
  const effectiveRemainingUsd = exchangeRate > 0
    ? Math.round((remainingBsS / exchangeRate) * 100) / 100
    : remainingUsd;
  const customerName = sale.customerName || sale.customer?.name || 'Consumidor Final';
  const customerCedula = sale.customerCedula || sale.customer?.cedulaOrRif || 'V-00000000';

  return (
    <div className="ent-card pending-mobile-card ppo-mobile-card">
      {/* Card Header */}
      <div className="pending-mobile-card-header ppo-mobile-card-header">
        <div>
          <button
            type="button"
            className="ppo-mobile-order-toggle"
            onClick={() => onToggle(sale.id)}
            aria-expanded={isExpanded}
          >
            {isExpanded ? <ChevronDown size={18} aria-hidden="true" /> : <ChevronRight size={18} aria-hidden="true" />}
            Pedido #{sale.id}
          </button>
          <div className="ent-cell-meta ppo-mobile-date">
            {new Date(sale.date).toLocaleDateString()} {new Date(sale.date).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}
          </div>
          <PendingOrderLockBadge lockInfo={lockInfo} />
        </div>
      </div>

      {/* Customer Info Box */}
      <div className="pending-mobile-card-customer ppo-mobile-customer">
        <div className="d-flex flex-align-center gap-1 font-bold pending-mobile-card-customer-name overflow-hidden">
          <User size={15} className="text-muted flex-shrink-0" aria-hidden="true" />
          <span title={customerName} className="text-truncate ppo-maxw100">
            {customerName}
          </span>
        </div>
        <div className="text-xs text-muted mt-1 ml-4">
          RIF/Cédula: {customerCedula}
        </div>
      </div>

      {/* Financial Breakdown Grid */}
      <div className="pending-mobile-card-summary ppo-mobile-summary">
        <div>
          <div className="text-xs text-muted mb-1">Total Factura</div>
          <div className="font-bold ppo-total-bss">{formatSecondary(sale.totalBsS)}</div>
          {isDual && (
            <div className="text-xs amount-usd">{formatPrimary(effectiveTotalUsd(sale))}</div>
          )}
        </div>
        <div>
          <div className="text-xs text-muted mb-1">Abonado</div>
          <div className="font-bold amount-usd">+{formatPrimary(totalPaidUsd)}</div>
        </div>
        <div>
          <div className="text-xs text-muted mb-1">Deuda Pendiente</div>
          <div className="font-bold text-danger">{formatPrimary(effectiveRemainingUsd)}</div>
          {isDual && (
            <div className="text-xs amount-bss">≈ {formatSecondary(remainingBsS)}</div>
          )}
        </div>
      </div>

      {/* Full-width Touch-friendly Action Buttons */}
      <div className="pending-mobile-card-actions ppo-mobile-actions">
        <div className="d-flex gap-2 align-center">
          <button
            type="button"
            className="ent-btn ent-btn-primary flex-1"
            onClick={() => onCheckout(sale)}
            disabled={lockInfo.isLockedByOther}
            title={lockInfo.isLockedByOther ? lockInfo.label : undefined}
          >
            <CheckCircle size={17} aria-hidden="true" /> Cobrar
          </button>

          <RowActionsMenu
            buttonLabel={`Más opciones para pedido #${sale.id}`}
            buttonClassName="ent-btn ent-btn-secondary"
            items={[
              {
                key: 'toggle',
                label: isExpanded ? `Ocultar detalle (${sale.items.length})` : `Ver detalle (${sale.items.length})`,
                icon: isExpanded ? <ChevronDown size={15} /> : <ChevronRight size={15} />,
                onClick: () => onToggle(sale.id),
              },
              {
                key: 'edit',
                label: 'Editar Pedido',
                icon: <Edit2 size={15} />,
                disabled: lockInfo.isLockedByOther,
                title: lockInfo.isLockedByOther ? lockInfo.label : undefined,
                onClick: () => onEdit(sale),
              },
              {
                key: 'release',
                label: 'Liberar Pedido',
                icon: <LockOpen size={15} />,
                hidden: !(isElevated && lockInfo.isLockedByOther),
                title: `Liberar el bloqueo del pedido #${sale.id}`,
                onClick: () => onForceRelease(sale),
              },
            ]}
          />
        </div>
      </div>

      {/* Mobile Collapsible Detail */}
      {isExpanded && (
        <div className="ppo-mobile-detail">
          <h4 className="ppo-detail-h4">
            <Package size={15} aria-hidden="true" /> Productos del Pedido
          </h4>
          <div className="d-flex flex-column gap-1 ppo-items-list">
            {sale.items.map((item) => (
              <div key={item.id} className="d-flex flex-between align-start border-bottom ppo-item-row">
                <div className="ppo-item-main">
                  <div><strong>{item.displayProductName || item.productName}</strong></div>
                  <div className="text-xs text-muted">{formatQuantity(item.quantity)} x {formatSecondary(item.unitPriceBsS)}</div>
                </div>
                <div className="font-bold amount-bss text-right text-nowrap flex-shrink-0 ppo-item-total">{formatSecondary(item.subtotalBsS)}</div>
              </div>
            ))}
          </div>

          <h4 className="ppo-detail-h4">
            <ShieldCheck size={15} aria-hidden="true" /> Historial de Abonos
          </h4>
          {sale.payments.length === 0 ? (
            <p className="text-xs text-muted">Sin abonos previos.</p>
          ) : (
            <div className="d-flex flex-column gap-1">
              {sale.payments.map((p) => (
                <div key={p.id} className="d-flex flex-between align-start border-bottom ppo-item-row ppo-payment-row">
                  <div className="ppo-item-main">
                    <span>{p.paymentMethodName}</span>
                    <span className="text-muted ml-2">({formatSecondary(p.amountBsS)})</span>
                  </div>
                  {isDual && (
                    <div className="font-bold amount-usd text-right text-nowrap flex-shrink-0 ppo-item-total">+{formatPrimary(p.amount)}</div>
                  )}
                </div>
              ))}
            </div>
          )}
        </div>
      )}
    </div>
  );
}
