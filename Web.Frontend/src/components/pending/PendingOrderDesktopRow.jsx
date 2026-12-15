import { Eye } from 'lucide-react';
import { effectiveTotalUsd, formatDate, formatTime } from '../../utils/formatters';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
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

/**
 * Fila de Pedidos Guardados: solo consulta. La única acción visible es el ojo que abre el
 * detalle; pulsar cualquier otra parte de la fila no dispara ninguna navegación.
 */
export default function PendingOrderDesktopRow({
  sale,
  isSelected,
  lockInfo,
  onViewDetail,
}) {
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual } = resolveLocalCurrencyProfile(profile);

  const customerName = sale.customerName || sale.customer?.name || 'Consumidor Final';
  const hasCustomerName = Boolean(sale.customerName || sale.customer?.name);

  return (
    <tr className={`ppo-row${isSelected ? ' is-selected' : ''}`}>
      <td>
        <div className="ppo-order-cell">
          <div className="ppo-order-body">
            <strong className="ppo-order-id">Pedido #{sale.id}</strong>
            <span className="ent-cell-meta">
              {formatDate(sale.date)} · {formatTime(sale.date)}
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
            {sale.customer?.address && (
              <span className="ent-cell-meta" title={sale.customer.address}>{sale.customer.address}</span>
            )}
          </div>
        </div>
      </td>

      <td className="ent-cell-num">
        <span className="ppo-total-bss">{formatSecondary(sale.totalBsS)}</span>
        {isDual && (
          <span className="ppo-usd-sub amount-usd">{formatPrimary(effectiveTotalUsd(sale))}</span>
        )}
      </td>

      <td className="ent-cell-actions ppo-actions-cell">
        <div className="ppo-row-actions">
          <button
            type="button"
            className="ppo-eye-btn"
            onClick={() => onViewDetail(sale)}
            aria-label="Ver detalle del pedido"
            title="Ver detalle del pedido"
            data-testid="PendingOrders_ViewDetailButton"
          >
            <Eye size={16} aria-hidden="true" />
          </button>
        </div>
      </td>
    </tr>
  );
}
