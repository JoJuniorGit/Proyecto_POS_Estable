import {
  ChevronDown,
  ChevronRight,
  CheckCircle,
  Edit2,
  Eye,
  EyeOff,
  LockOpen,
  Ban,
  Package,
  ShieldCheck,
} from 'lucide-react';
import { formatNumberEs, formatQuantity, effectiveTotalUsd } from '../../utils/formatters';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import PendingOrderLockBadge from './PendingOrderLockBadge';

/**
 * Iniciales del cliente para el avatar de la fila (equivalente a `InitialsConverter` de la WPF).
 * @param {string|null|undefined} name
 * @returns {string}
 */
export function getCustomerInitials(name) {
  const parts = String(name || '').trim().split(/\s+/).filter(Boolean);
  if (parts.length === 0) return '?';
  if (parts.length === 1) return parts[0].slice(0, 2).toUpperCase();
  return `${parts[0][0]}${parts[parts.length - 1][0]}`.toUpperCase();
}

export default function PendingOrderDesktopRow({
  sale,
  isExpanded,
  isSelected,
  lockInfo,
  isElevated,
  onToggle,
  onCheckout,
  onEdit,
  onCancel,
  onForceRelease,
}) {
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const local = resolveLocalCurrencyProfile(profile);
  const { isDual } = local;
  const primaryLabel = displayCurrencyCode(profile.primaryCurrencyCode) || 'USD';
  const localLabel = local.label || 'Bs.S';

  const customerName = sale.customerName || sale.customer?.name || 'Consumidor Final';
  const hasCustomerName = Boolean(sale.customerName || sale.customer?.name);
  const hasPayments = (sale.payments?.length || 0) > 0 || (sale.totalPaidUSD || 0) > 0;
  const rowDate = new Date(sale.date);
  const rowSelected = Boolean(isSelected || isExpanded);

  return (
    <>
      <tr
        className={`cursor-pointer ppo-row${rowSelected ? ' is-selected' : ''}`}
        onClick={() => onToggle(sale.id)}
      >
        <td>
          <div className="ppo-order-cell">
            <span className="ppo-row-chevron" aria-hidden="true">
              {isExpanded ? <ChevronDown size={16} /> : <ChevronRight size={16} />}
            </span>
            <div className="ppo-order-body">
              <strong className="ppo-order-id">Pedido #{sale.id}</strong>
              <span className="ent-cell-meta">
                {rowDate.toLocaleDateString()} · {rowDate.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}
              </span>
              <PendingOrderLockBadge lockInfo={lockInfo} />
            </div>
          </div>
        </td>

        <td>
          <div className="ppo-customer-cell">
            {hasCustomerName && (
              <span className="ppo-avatar" aria-hidden="true">
                {getCustomerInitials(customerName)}
              </span>
            )}
            <div className="ppo-customer-body">
              <span className="ent-cell-main ppo-customer-name" title={customerName}>
                {customerName}
              </span>
              <span className="ent-cell-meta">{sale.customerCedula || sale.customer?.cedulaOrRif || 'V-00000000'}</span>
            </div>
          </div>
        </td>

        <td className="ent-cell-num">
          <span className="ppo-total-bss">{formatSecondary(sale.totalBsS)}</span>
          {isDual && (
            <span className="ppo-usd-sub amount-usd">{formatPrimary(effectiveTotalUsd(sale))}</span>
          )}
        </td>

        <td className="ent-cell-actions" onClick={(e) => e.stopPropagation()}>
          <div className="ppo-row-actions">
            <button
              type="button"
              className={`ent-btn-icon ppo-eye-btn${isExpanded ? ' is-open' : ''}`}
              onClick={() => onToggle(sale.id)}
              title={isExpanded ? 'Ocultar productos del pedido' : 'Ver productos del pedido'}
              aria-label={isExpanded ? 'Ocultar productos del pedido' : 'Ver productos del pedido'}
              aria-expanded={isExpanded}
            >
              {isExpanded ? <EyeOff size={16} aria-hidden="true" /> : <Eye size={16} aria-hidden="true" />}
            </button>

            <button
              type="button"
              className="ent-btn ent-btn-primary ent-btn-sm"
              onClick={() => onCheckout(sale)}
              disabled={lockInfo.isLockedByOther}
              title={lockInfo.isLockedByOther ? lockInfo.label : undefined}
            >
              <CheckCircle size={14} aria-hidden="true" /> Cobrar
            </button>

            <button
              type="button"
              className="ent-btn ent-btn-secondary ent-btn-sm"
              onClick={() => onEdit(sale)}
              disabled={lockInfo.isLockedByOther}
              title={lockInfo.isLockedByOther ? lockInfo.label : undefined}
            >
              <Edit2 size={14} aria-hidden="true" /> Editar
            </button>

            {!hasPayments && (
              <button
                type="button"
                className="ent-btn ent-btn-secondary ent-btn-sm ppo-danger-btn-sm"
                onClick={() => onCancel?.(sale)}
                disabled={lockInfo.isLockedByOther}
                title={lockInfo.isLockedByOther ? lockInfo.label : `Anular pedido #${sale.id}`}
              >
                <Ban size={14} aria-hidden="true" /> Anular
              </button>
            )}

            {isElevated && lockInfo.isLockedByOther && (
              <button
                type="button"
                className="ent-btn ent-btn-secondary ent-btn-sm"
                onClick={() => onForceRelease(sale)}
                title={`Liberar el bloqueo del pedido #${sale.id}`}
              >
                <LockOpen size={14} aria-hidden="true" /> Liberar
              </button>
            )}
          </div>
        </td>
      </tr>

      {/* Expanded Detail Desktop — same card, enterprise sub-table chrome */}
      {isExpanded && (
        <tr className="ppo-detail-row">
          <td colSpan="4" className="ppo-detail-cell">
            <div className="ppo-detail-grid">
              {/* Products Section */}
              <section>
                <h4 className="ppo-detail-h4">
                  <Package size={15} aria-hidden="true" /> Productos del Pedido
                </h4>
                <table className="ppo-detail-table">
                  <thead>
                    <tr>
                      <th>Producto</th>
                      <th className="text-right">Cant.</th>
                      <th className="text-right">P. Unidad</th>
                      <th className="text-right">Subtotal</th>
                    </tr>
                  </thead>
                  <tbody>
                    {sale.items.map((item) => (
                      <tr key={item.id}>
                        <td>
                          {item.displayProductName
                            || (item.unitOfMeasure && item.unitOfMeasure !== 'Und'
                              ? `${item.productName} (${item.unitOfMeasure})`
                              : item.productName)}
                        </td>
                        <td className="text-right text-nowrap">{formatQuantity(item.quantity)}</td>
                        <td className="amount-bss text-right text-nowrap">{formatSecondary(item.unitPriceBsS)}</td>
                        <td className="amount-bss text-right text-nowrap font-semibold">{formatSecondary(item.subtotalBsS)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </section>

              {/* Payments / Abonos Section */}
              <section>
                <h4 className="ppo-detail-h4">
                  <ShieldCheck size={15} aria-hidden="true" /> Historial de Abonos
                </h4>
                {sale.payments.length === 0 ? (
                  <p className="ppo-no-abonos">No hay abonos registrados para este pedido aún.</p>
                ) : (
                  <table className="ppo-detail-table">
                    <thead>
                      <tr>
                        <th>Fecha</th>
                        <th>Método</th>
                        <th className="text-right">Monto {localLabel}</th>
                        {isDual && (
                          <>
                            <th className="text-right">Tasa Usada</th>
                            <th className="text-right">Abono {primaryLabel}</th>
                          </>
                        )}
                      </tr>
                    </thead>
                    <tbody>
                      {sale.payments.map((p) => (
                        <tr key={p.id}>
                          <td>{new Date(p.createdAt || sale.date).toLocaleDateString()}</td>
                          <td>{p.paymentMethodName}</td>
                          <td className="amount-bss text-right text-nowrap">{formatSecondary(p.amountBsS)}</td>
                          {isDual && (
                            <>
                              <td className="text-right text-nowrap">
                                {formatNumberEs(p.exchangeRate)} {localLabel}/{primaryLabel}
                              </td>
                              <td className="amount-usd text-right text-nowrap font-bold">+{formatPrimary(p.amount)}</td>
                            </>
                          )}
                        </tr>
                      ))}
                    </tbody>
                  </table>
                )}
              </section>
            </div>
          </td>
        </tr>
      )}
    </>
  );
}
