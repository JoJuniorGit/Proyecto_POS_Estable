import { Eye, User } from 'lucide-react';
import { effectiveTotalUsd, formatDate, formatTime } from '../../utils/formatters';
import { bsToUsd, roundUsd, usdToBs } from '../../utils/money';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import PendingOrderLockBadge from './PendingOrderLockBadge';

/**
 * Card móvil de Pedidos Guardados: solo consulta. El ojo es el único disparador del detalle;
 * el resto de la tarjeta no abre nada ni expande productos inline.
 */
export default function PendingOrderMobileCard({ sale, lockInfo, exchangeRate, onViewDetail }) {
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual } = resolveLocalCurrencyProfile(profile);
  const totalPaidUsd = sale.totalPaidUSD || 0;
  const remainingUsd = sale.remainingBalanceUSD || 0;
  const totalPaidBsS = (sale.payments || []).reduce(
    (acc, p) => acc + (p.amountBsS > 0 ? p.amountBsS : usdToBs(p.amount, p.exchangeRate || exchangeRate)),
    0
  );
  const remainingBsS = Math.max(
    0,
    (sale.totalBsS !== undefined && sale.totalBsS > 0 ? sale.totalBsS : usdToBs(remainingUsd, exchangeRate)) - totalPaidBsS
  );
  const effectiveRemainingUsd = exchangeRate > 0
    ? roundUsd(bsToUsd(remainingBsS, exchangeRate))
    : remainingUsd;
  const customerName = sale.customerName || sale.customer?.name || 'Consumidor Final';
  const customerCedula = sale.customerCedula || sale.customer?.cedulaOrRif || 'V-00000000';

  return (
    <div className="ent-card pending-mobile-card ppo-mobile-card">
      <div className="pending-mobile-card-header ppo-mobile-card-header">
        <div>
          <div className="ppo-mobile-order-id">Pedido #{sale.id}</div>
          <div className="ent-cell-meta ppo-mobile-date">
            {formatDate(sale.date)} · {formatTime(sale.date)}
          </div>
          <PendingOrderLockBadge lockInfo={lockInfo} />
        </div>
        <button
          type="button"
          className="ppo-eye-btn ppo-mobile-eye-btn"
          onClick={() => onViewDetail(sale)}
          aria-label="Ver detalle del pedido"
          title="Ver detalle del pedido"
          data-testid="PendingOrders_ViewDetailButton"
        >
          <Eye size={16} aria-hidden="true" />
        </button>
      </div>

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
        {sale.customer?.address && (
          <div className="text-xs text-muted mt-1 ml-4">
            Dirección: {sale.customer.address}
          </div>
        )}
      </div>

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
    </div>
  );
}
