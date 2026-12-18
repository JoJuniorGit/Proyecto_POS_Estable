import { CreditCard, Loader2, Clock } from 'lucide-react';
import { useCart } from '../../context/CartContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { MONETARY_MODE_DUAL } from '../../utils/monetaryProfile';
import { SHIFT_LOCK_MESSAGES } from '../../hooks/useShiftOperationalLocks';
import './SummaryPanel.css';

export default function SummaryPanel({ onCheckout, onHold, salesLocked = false }) {
  // 8.211-T4b2b1 (S9): el total grande es la moneda local (secundaria en Dual, primaria en
  // Single). La referencia USD solo existe cuando el perfil es bimonetario.
  const { mode, formatPrimary, formatSecondary } = useMonetaryProfile();
  const isDual = mode === MONETARY_MODE_DUAL;
  const {
    currentSale,
    items,
    subtotalBsS,
    totalBsS,
    effectiveTotalUSD,
    changePriceList,
    loading,
    setError,
  } = useCart();

  const isEmpty = items.length === 0;
  const priceListType = currentSale?.priceListType || 'Retail';

  const handlePriceListChange = async (newType) => {
    if (newType === priceListType) return;
    try {
      await changePriceList(newType);
    } catch (err) {
      setError?.(err.message || 'No se pudo cambiar la lista de precios.');
    }
  };

  return (
    <div className="summary-panel card">
      <div className="summary-header">
        <h3 className="summary-title">Resumen de Venta</h3>
      </div>

      <div className="summary-details">
        <div className="summary-row align-center mb-3">
          <span className="summary-label">Lista de Precios</span>
          <div className="sp-price-list-toggle">
            <button
              type="button"
              className={`btn btn-sm ${priceListType === 'Retail' ? 'btn-pricelist-active' : 'btn-pricelist-inactive'}`}
              onClick={() => handlePriceListChange('Retail')}
              disabled={loading || currentSale?.status === 'Completed'}
            >
              Detal
            </button>
            <button
              type="button"
              className={`btn btn-sm ${priceListType === 'Wholesale' ? 'btn-pricelist-active' : 'btn-pricelist-inactive'}`}
              onClick={() => handlePriceListChange('Wholesale')}
              disabled={loading || currentSale?.status === 'Completed'}
            >
              Mayor
            </button>
          </div>
        </div>

        <div className="summary-row">
          <span className="summary-label">Subtotal</span>
          <span className="summary-val">{formatSecondary(subtotalBsS || 0)}</span>
        </div>

        <div className="summary-divider" />

        <div className="summary-total-container">
          <div className="summary-total-label">TOTAL</div>
          <div className="summary-total-primary">
            {formatSecondary(totalBsS || 0)}
          </div>
          {isDual && (
            <div className="summary-total-secondary">
              {formatPrimary(effectiveTotalUSD || 0)}
            </div>
          )}
        </div>
      </div>

      <div className="summary-actions">
        <button
          type="button"
          className="btn btn-primary btn-lg btn-block checkout-btn"
          disabled={isEmpty || loading || salesLocked}
          title={salesLocked ? SHIFT_LOCK_MESSAGES.salesLocked : undefined}
          onClick={onCheckout}
        >
          {loading ? (
            <>
              <Loader2 className="animate-spin" size={20} />
              Procesando...
            </>
          ) : (
            <>
              <CreditCard size={20} />
              Cobrar (F1)
            </>
          )}
        </button>

        <button
          type="button"
          className="btn btn-block btn-hold-action"
          disabled={isEmpty || loading || salesLocked}
          title={salesLocked ? SHIFT_LOCK_MESSAGES.salesLocked : undefined}
          onClick={onHold}
        >
          <Clock size={18} />
          Guardar (F4)
        </button>
      </div>
    </div>
  );
}
