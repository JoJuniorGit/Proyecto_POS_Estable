import { Plus, Minus, Trash2 } from 'lucide-react';
import { useExchangeRate } from '../../context/ExchangeRateContext';
import QuantityInput from './QuantityInput';
import { useCart, selectEffectiveRate } from '../../context/CartContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { getLineAmounts } from '../../utils/formatters';

export default function CartList({ items, selectedItemId, onSelectItem, onUpdateQty, onRemoveItem }) {
  const { exchangeRate } = useExchangeRate();
  const { currentSale } = useCart();
  const { formatSecondary } = useMonetaryProfile();
  const updateQty = onUpdateQty;

  return (
    <div className="cart-list-mobile">
      {items.map((item) => {
        const { unitBsS, subtotalBsS } = getLineAmounts(item, selectEffectiveRate(exchangeRate, currentSale?.appliedRate));

        const isSelected = selectedItemId === item.id;
        const isReceivableLine = item.lineKind === 'ReceivableCollection';

        return (
          <div
            key={item.id}
            className={`cart-card-mobile ${isSelected ? 'selected' : ''}`}
            onClick={() => onSelectItem(item.id)}
          >
            <div className="cart-card-header">
              <span className="cart-card-title">
                {item.productName}
                {isReceivableLine && <span className="ct-badge ct-badge-debt">Deuda</span>}
              </span>
              <button
                type="button"
                className="delete-btn"
                onClick={(e) => {
                  e.stopPropagation();
                  onRemoveItem(item.id);
                }}
              >
                <Trash2 size={16} />
              </button>
            </div>

            <div className="cart-card-body">
              <div className="cart-card-unit-price">
                {formatSecondary(unitBsS)} c/u
              </div>

              <div className="cart-card-bottom">
                <div className="qty-controls" onClick={(e) => e.stopPropagation()}>
                  {isReceivableLine ? (
                    <span className="ct-debt-qty" title="La línea de deuda es de monto fijo">1</span>
                  ) : (
                  <>
                  {(() => {
                    const step = !item.isFractional ? 1 : (item.unitOfMeasure === 'Grs' || item.unitOfMeasure === 'Ml' ? 100 : item.unitOfMeasure === 'Lb' ? 0.25 : 0.100);
                    const isAtMin = item.quantity <= step;
                    return (
                      <button
                        type="button"
                        className="qty-btn"
                        disabled={isAtMin}
                        onClick={() => {
                          const newQty = Math.round((item.quantity - step) * 1000) / 1000;
                          if (newQty >= step) {
                            updateQty?.(item.id, newQty);
                          }
                        }}
                        title={isAtMin ? "Cantidad mínima" : "Disminuir cantidad"}
                      >
                        <Minus size={14} />
                      </button>
                    );
                  })()}
                  <QuantityInput item={item} isFractional={item.isFractional} onUpdateQty={updateQty} className="cart-qty-input" />
                  <button
                    type="button"
                    className="qty-btn"
                    onClick={() => {
                      const step = !item.isFractional ? 1 : (item.unitOfMeasure === 'Grs' || item.unitOfMeasure === 'Ml' ? 100 : item.unitOfMeasure === 'Lb' ? 0.25 : 0.100);
                      const newQty = Math.round((item.quantity + step) * 1000) / 1000;
                      updateQty?.(item.id, newQty);
                    }}
                  >
                    <Plus size={14} />
                  </button>
                  </>
                  )}
                </div>

                <div className="cart-card-subtotal">
                  {formatSecondary(subtotalBsS)}
                </div>
              </div>
            </div>
          </div>
        );
      })}
    </div>
  );
}
