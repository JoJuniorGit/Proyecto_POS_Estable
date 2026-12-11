import React, { useState, useEffect } from 'react';
import Modal from '../ui/Modal';
import SearchBar from './SearchBar';
import QuantityInput from './QuantityInput';
import { updateSaleItems } from '../../services/salesApi';
import { formatNumberEs } from '../../utils/formatters';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { Trash2, AlertTriangle, Save, Loader2, Plus, Minus, Pencil } from 'lucide-react';
import '../register/RegisterModals.css';
import './EditSaleModal.css';

const toBsSCeiling = (usd, rate) => (usd > 0 && rate > 0 ? Math.ceil(usd * rate * 100) / 100 : 0);

/**
 * 8.186-T7b (S2 ext. cuentas abiertas): tasa anclada de la cuenta — la MISMA que el server
 * persiste al editar los ítems (`sale.AppliedRate`) y la que usa el POS local. La tasa vigente
 * (SignalR) puede haber cambiado después de abrir la cuenta; usarla aquí desfasaría el display
 * de lo que se persiste. Fallback a la tasa vigente solo si la venta no trae una anclada.
 */
export function resolveAccountRate(sale, exchangeRate) {
  const appliedRate = Number(sale?.appliedRate);
  return appliedRate > 0 ? appliedRate : exchangeRate;
}

/**
 * Bs.S unitario de una línea: snapshot persistido si existe; si no, techo canónico (2dp)
 * USD × tasa — la misma matemática de display que aplica el server.
 */
export function resolveUnitPriceBsS(unitPriceBsS, unitPriceUSD, rate) {
  const stored = Number(unitPriceBsS);
  if (stored > 0) return stored;
  return toBsSCeiling(Number(unitPriceUSD) || 0, rate);
}

/**
 * Resumen financiero reactivo del modal de edición. Toda la matemática de la cuenta ancla a su
 * tasa (`accountRate`): fallback Bs.S de ítems sin snapshot, abonos sin `amountBsS` e inversas
 * de display. "Total Ya Abonado" consume el Bs.S REAL ya registrado (`totalPaidBsS`), nunca una
 * síntesis USD × tasa vigente: tras un cambio de tasa las tres filas reconcilian
 * (`newTotalBsS == totalPaidBsS + newRemainingBalanceBsS`, con clamp del restante en 0).
 */
export function computeEditSaleSummary({ items = [], sale = null, exchangeRate } = {}) {
  const accountRate = resolveAccountRate(sale, exchangeRate);

  const totalPaidUSD = Number(sale?.totalPaidUSD || (sale?.payments?.reduce((acc, p) => acc + (Number(p.amount) || 0), 0)) || 0);
  const newTotalUSD = items.reduce((acc, i) => acc + ((Number(i.quantity) || 0) * (Number(i.unitPrice) || 0)), 0);
  const newTotalBsS = Math.round(items.reduce((acc, i) => {
    const unitBsS = resolveUnitPriceBsS(i.unitPriceBsS, i.unitPrice, accountRate);
    return acc + ((Number(i.quantity) || 0) * unitBsS);
  }, 0) * 100) / 100;
  const newRemainingBalanceUSD = Math.max(0, newTotalUSD - totalPaidUSD);

  // ANEXO XV: paridad del monto redondeado en cuentas abiertas — el restante Bs.S es la deuda
  // efectiva (nuevo total por linea ya redondeado menos abonos Bs.S) y su $ es el inverso.
  const totalPaidBsS = (sale?.payments || []).reduce((acc, p) => acc + (Number(p.amountBsS) > 0 ? Number(p.amountBsS) : (Number(p.amount) || 0) * (Number(p.exchangeRate) || accountRate)), 0);
  const newRemainingBalanceBsS = Math.max(0, newTotalBsS - totalPaidBsS);
  const newTotalEffectiveUsd = accountRate > 0 && newTotalBsS > 0 ? Math.round((newTotalBsS / accountRate) * 100) / 100 : newTotalUSD;
  const newRemainingEffectiveUsd = accountRate > 0 ? Math.round((newRemainingBalanceBsS / accountRate) * 100) / 100 : newRemainingBalanceUSD;

  // Total anterior del pedido: el snapshot persistido antes de esta edición. Si el backend no
  // envió el total, se reconstruye desde las líneas originales a la tasa anclada de la cuenta.
  const previousTotalBsS = Number(sale?.totalBsS) > 0
    ? Number(sale.totalBsS)
    : Math.round((sale?.items || []).reduce((acc, item) => {
        const unitBsS = resolveUnitPriceBsS(item.unitPriceBsS, item.unitPrice, accountRate);
        return acc + ((Number(item.quantity) || 0) * unitBsS);
      }, 0) * 100) / 100;
  const previousTotalUsd = Number(sale?.effectiveTotalUSD) > 0
    ? Number(sale.effectiveTotalUSD)
    : (accountRate > 0
        ? Math.round((previousTotalBsS / accountRate) * 100) / 100
        : Number(sale?.totalUSD) || 0);

  const isBelowPaidAmount = newTotalUSD < (totalPaidUSD - 0.01);

  return {
    accountRate,
    totalPaidUSD,
    newTotalUSD,
    newTotalBsS,
    totalPaidBsS,
    newRemainingBalanceBsS,
    newTotalEffectiveUsd,
    newRemainingEffectiveUsd,
    previousTotalBsS,
    previousTotalUsd,
    isBelowPaidAmount,
  };
}

/**
 * Líneas editables del pedido: normaliza los ítems persistidos de la venta con la misma
 * matemática del modal (snapshot Bs.S o techo a la tasa anclada) para que el primer render
 * muestre el pedido real, sin esperar al efecto.
 */
function buildEditableItems(sale, accountRate) {
  if (!sale?.items) return [];
  return sale.items.map(i => {
    const unitPriceUSD = Number(i.unitPrice ?? i.unitPriceUSD ?? 0);
    const qty = Number(i.quantity) || 1;
    const unitPriceBsS = resolveUnitPriceBsS(i.unitPriceBsS, unitPriceUSD, accountRate);
    const isFractional = Boolean(
      i.isFractional ||
      i.isFractionable ||
      (i.unitOfMeasure && i.unitOfMeasure !== 'Und' && i.unitOfMeasure !== 0)
    );

    return {
      productId: i.productId,
      productName: i.productName,
      displayProductName: i.displayProductName || (i.unitOfMeasure && i.unitOfMeasure !== 'Und' ? `${i.productName} (${i.unitOfMeasure})` : i.productName),
      isFractional,
      unitOfMeasure: i.unitOfMeasure || 'Und',
      quantity: qty,
      unitPrice: unitPriceUSD,
      unitPriceBsS: unitPriceBsS,
      subtotal: Math.round(qty * unitPriceUSD * 100) / 100,
      subtotalBsS: Math.round(qty * unitPriceBsS * 100) / 100
    };
  });
}

/**
 * ¿La lista editada difiere del pedido persistido? Compara por producto la cantidad sumada:
 * agregar, quitar o modificar cantidades habilita "Guardar cambios"; con las mismas cantidades
 * (tolerancia de 0.0005 para las fracciones de 3 decimales) no hay nada que persistir.
 */
export function hasEditSaleChanges(items = [], sale = null, accountRate) {
  const originalItems = buildEditableItems(sale, accountRate);
  if (items.length !== originalItems.length) return true;

  const sumByProduct = (list) => {
    const quantities = new Map();
    for (const item of list) {
      const key = item?.productId;
      quantities.set(key, (quantities.get(key) || 0) + (Number(item?.quantity) || 0));
    }
    return quantities;
  };

  const edited = sumByProduct(items);
  const original = sumByProduct(originalItems);
  if (edited.size !== original.size) return true;

  for (const [productId, originalQty] of original) {
    if (!edited.has(productId)) return true;
    if (Math.abs(edited.get(productId) - originalQty) > 0.0005) return true;
  }

  return false;
}

export default function EditSaleModal({ isOpen, onClose, sale, exchangeRate, onSuccess }) {
  const { mode, formatPrimary, formatSecondary } = useMonetaryProfile();
  const isDual = mode === 'Dual';
  const accountRate = resolveAccountRate(sale, exchangeRate);
  const [items, setItems] = useState(() => buildEditableItems(sale, accountRate));
  const [isSaving, setIsSaving] = useState(false);
  const [error, setError] = useState(null);

  useEffect(() => {
    setItems(buildEditableItems(sale, accountRate));
    setError(null);
  }, [sale, exchangeRate, accountRate]);

  const handleAddProduct = (prod) => {
    if (!prod) return;
    const price = Number(prod.priceUSD || prod.unitPriceUSD || prod.priceRetailUSD || 0);
    const isFrac = Boolean(
      prod.isFractional ||
      prod.isFractionable ||
      (prod.unitOfMeasure && prod.unitOfMeasure !== 'Und' && prod.unitOfMeasure !== 0)
    );
    const unitOfMeasure = prod.unitOfMeasure || 'Und';
    const unitBsS = toBsSCeiling(price, accountRate);

    setItems(prev => {
      const existingIdx = prev.findIndex(i => i.productId === prod.id);
      if (existingIdx >= 0) {
        const updated = [...prev];
        const current = updated[existingIdx];
        const step = !current.isFractional ? 1 : (current.unitOfMeasure === 'Grs' || current.unitOfMeasure === 'Ml' ? 100 : current.unitOfMeasure === 'Lb' ? 0.25 : 0.100);
        const newQty = Math.round(((Number(current.quantity) || 0) + step) * 1000) / 1000;
        const currentUnitBsS = resolveUnitPriceBsS(current.unitPriceBsS, current.unitPrice, accountRate);

        updated[existingIdx] = {
          ...current,
          quantity: newQty,
          unitPriceBsS: currentUnitBsS,
          subtotal: Math.round(newQty * current.unitPrice * 100) / 100,
          subtotalBsS: Math.round(newQty * currentUnitBsS * 100) / 100
        };
        return updated;
      } else {
        const initialQty = isFrac && (unitOfMeasure === 'Grs' || unitOfMeasure === 'Ml') ? 100 : (isFrac && unitOfMeasure === 'Lb' ? 0.25 : (isFrac ? 0.100 : 1));
        return [...prev, {
          productId: prod.id,
          productName: prod.name,
          displayProductName: prod.displayProductName || (unitOfMeasure !== 'Und' ? `${prod.name} (${unitOfMeasure})` : prod.name),
          isFractional: isFrac,
          unitOfMeasure: unitOfMeasure,
          quantity: initialQty,
          unitPrice: price,
          unitPriceBsS: unitBsS,
          subtotal: Math.round(initialQty * price * 100) / 100,
          subtotalBsS: Math.round(initialQty * unitBsS * 100) / 100
        }];
      }
    });
  };

  const handleUpdateQuantity = (idx, newQty) => {
    if (newQty === '') {
      setItems(prev => {
        const updated = [...prev];
        updated[idx] = { ...updated[idx], quantity: '' };
        return updated;
      });
      return;
    }
    const rawNum = typeof newQty === 'number' ? newQty : parseFloat(String(newQty).replace(',', '.'));
    const targetItem = items[idx];
    const isFrac = Boolean(
      targetItem?.isFractional ||
      targetItem?.isFractionable ||
      (targetItem?.unitOfMeasure && targetItem.unitOfMeasure !== 'Und' && targetItem.unitOfMeasure !== 0)
    );
    const qty = isNaN(rawNum) ? 1 : rawNum;
    const validatedQty = isFrac ? Math.round(qty * 1000) / 1000 : Math.max(1, Math.trunc(qty));
    setItems(prev => {
      const updated = [...prev];
      const current = updated[idx];
      const unitBsS = resolveUnitPriceBsS(current.unitPriceBsS, current.unitPrice, accountRate);
      const subUSD = Math.round(validatedQty * (current.unitPrice || 0) * 100) / 100;
      const subBsS = Math.round(validatedQty * unitBsS * 100) / 100;

      updated[idx] = {
        ...current,
        quantity: validatedQty,
        unitPriceBsS: unitBsS,
        subtotal: subUSD,
        subtotalBsS: subBsS
      };
      return updated;
    });
  };

  const handleRemoveItem = (idx) => {
    setItems(prev => prev.filter((_, i) => i !== idx));
  };

  // Cálculos financieros reactivos en tiempo real (8.186-T7b: resumen puro y testeable)
  const {
    totalPaidUSD,
    newTotalUSD,
    newTotalBsS,
    newTotalEffectiveUsd,
    newRemainingBalanceBsS,
    newRemainingEffectiveUsd,
    previousTotalBsS,
    previousTotalUsd,
    isBelowPaidAmount,
  } = computeEditSaleSummary({ items, sale, exchangeRate });

  // S5: el "Nuevo total" se destaca solo cuando difiere del total persistido del pedido.
  const newTotalChanged = Math.abs(newTotalBsS - previousTotalBsS) > 0.005;

  // Validaciones: sin cambios reales no hay nada que guardar; tampoco con líneas en cero.
  const canSave = hasEditSaleChanges(items, sale, accountRate)
    && items.length > 0
    && items.every(i => Number(i.quantity) > 0)
    && !isBelowPaidAmount;

  const handleSave = async () => {
    if (!sale?.id || !canSave) return;
    setIsSaving(true);
    setError(null);
    try {
      const payloadItems = items.map(i => ({
        productId: i.productId,
        quantity: i.quantity,
        unitPrice: i.unitPrice
      }));
      await updateSaleItems(sale.id, payloadItems);
      if (onSuccess) onSuccess();
      onClose();
    } catch (err) {
      console.error('[EditSaleModal] Error al guardar cambios:', err);
      setError(err.message || 'Error al guardar las modificaciones del pedido.');
    } finally {
      setIsSaving(false);
    }
  };

  const handleClose = () => {
    if (!isSaving) {
      onClose?.();
    }
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={handleClose}
      title="Editar productos del pedido"
      maxWidth="680px"
      overflowVisible={true}
      className="es-modal-shell"
      icon={<Pencil size={17} />}
      iconTone="primary"
      headerExtra={<span className="modal-header-pill">#{sale?.id || ''}</span>}
      footer={(
        <>
          <button type="button" className="regmod-btn regmod-btn--secondary" onClick={onClose} disabled={isSaving}>
            Cancelar
          </button>
          <button
            type="button"
            className="regmod-btn regmod-btn--primary"
            onClick={handleSave}
            disabled={!canSave || isSaving}
          >
            {isSaving ? (
              <>
                <Loader2 size={16} className="animate-spin" /> Guardando...
              </>
            ) : (
              <>
                <Save size={16} /> Guardar cambios
              </>
            )}
          </button>
        </>
      )}
    >
      {error && (
        <div className="alert alert-danger mb-3 text-sm">
          {error}
        </div>
      )}

      {/* Buscador de Productos (Mismo componente del POS) */}
      <div className="mb-3 es-search-area">
        <label className="font-medium text-sm mb-1 d-block text-muted">Agregar producto al pedido</label>
        <SearchBar onSelectProduct={handleAddProduct} />
      </div>

      {/* Tabla de Productos Editables con Estilo del Carrito del POS */}
      <div className="cart-table-wrapper custom-scrollbar mb-4 es-table-wrapper">
        {items.length === 0 ? (
          <div className="text-center py-4 text-muted border-dashed es-empty-table">
            No hay productos en la lista.
          </div>
        ) : (
          <table className="cart-table">
            <thead>
              <tr>
                <th>Producto</th>
                <th className="text-center">Cant.</th>
                <th className="text-right">Precio Bs.S</th>
                <th className="text-right">Subtotal Bs.S</th>
                <th className="text-center es-th-action">Acción</th>
              </tr>
            </thead>
            <tbody>
              {items.map((item, idx) => {
                const qty = Number(item.quantity) || 0;
                const unitBsS = resolveUnitPriceBsS(item.unitPriceBsS, item.unitPrice, accountRate);
                const subtotalBsS = Math.round(qty * unitBsS * 100) / 100;
                const isFrac = Boolean(
                  item.isFractional ||
                  item.isFractionable ||
                  (item.unitOfMeasure && item.unitOfMeasure !== 'Und' && item.unitOfMeasure !== 0)
                );
                const step = !isFrac ? 1 : (item.unitOfMeasure === 'Grs' || item.unitOfMeasure === 'Ml' ? 100 : item.unitOfMeasure === 'Lb' ? 0.25 : 0.100);

                return (
                  <tr key={item.productId != null ? item.productId : item.productName} className="cart-row">
                    <td className="font-medium">{item.displayProductName || item.productName}</td>

                    <td className="text-center">
                      <div className="qty-controls">
                        <button
                          type="button"
                          className="qty-btn"
                          disabled={item.quantity <= step}
                          onClick={() => {
                            const newQty = Math.max(step, Math.round(((Number(item.quantity) || 0) - step) * 1000) / 1000);
                            handleUpdateQuantity(idx, newQty);
                          }}
                          title={item.quantity <= step ? "Cantidad mínima" : "Disminuir cantidad"}
                        >
                          <Minus size={14} />
                        </button>
                        <QuantityInput
                          className="es-qty-input"
                          item={{ ...item, isFractional: isFrac }}
                          value={item.quantity}
                          isFractional={isFrac}
                          unitOfMeasure={item.unitOfMeasure}
                          onChange={(newQty) => handleUpdateQuantity(idx, newQty)}
                          onUpdateQty={(_, newQty) => handleUpdateQuantity(idx, newQty)}
                        />
                        <button
                          type="button"
                          className="qty-btn"
                          onClick={() => {
                            const newQty = Math.round(((Number(item.quantity) || 0) + step) * 1000) / 1000;
                            handleUpdateQuantity(idx, newQty);
                          }}
                          title="Aumentar cantidad"
                        >
                          <Plus size={14} />
                        </button>
                      </div>
                    </td>

                    <td className="text-right">{formatNumberEs(unitBsS)}</td>

                    <td className="text-right font-bold color-primary">
                      {formatNumberEs(subtotalBsS)}
                    </td>

                    <td className="text-center">
                      <button
                        type="button"
                        className="delete-btn"
                        onClick={() => handleRemoveItem(idx)}
                        title="Eliminar producto"
                      >
                        <Trash2 size={16} />
                      </button>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        )}
      </div>

      {/* Alertas de Validación */}
      {isBelowPaidAmount && (
        <div className="alert alert-warning mb-3 flex-align-center gap-2 es-warning">
          <AlertTriangle size={18} className="flex-shrink-0" />
          <span>El nuevo total ({formatPrimary(newTotalUSD)}) no puede ser menor a lo ya abonado por el cliente ({formatPrimary(totalPaidUSD)}).</span>
        </div>
      )}

      {/* Resumen Financiero: moneda local como principal; sin "Ya abonado" */}
      <div className="border text-sm mb-4 es-summary-box">
        <div className="flex-between mb-1">
          <span className="text-muted">Total anterior</span>
          <span className="es-summary-previous-total">
            <span className="es-total-bs">{formatSecondary(previousTotalBsS)}</span>
            {isDual && <span className="text-muted text-xs font-normal"> ({formatPrimary(previousTotalUsd)})</span>}
          </span>
        </div>
        <div className="flex-between mb-1">
          <span className="text-muted">Nuevo total</span>
          <span className={`es-summary-new-total${newTotalChanged ? ' is-changed' : ''}`}>
            <span className="es-total-bs">{formatSecondary(newTotalBsS)}</span>
            {isDual && <span className="text-muted text-xs font-normal"> ({formatPrimary(newTotalEffectiveUsd)})</span>}
          </span>
        </div>
        <div className="flex-between es-summary-remaining">
          <span className="text-muted">Saldo restante</span>
          <span className={`es-summary-remaining-value${newRemainingBalanceBsS > 0 ? ' is-due' : ' is-settled'}`}>
            <span className="es-total-bs">{formatSecondary(newRemainingBalanceBsS)}</span>
            {isDual && <span className="text-muted text-xs font-normal"> ({formatPrimary(newRemainingEffectiveUsd)})</span>}
          </span>
        </div>
      </div>
    </Modal>
  );
}
