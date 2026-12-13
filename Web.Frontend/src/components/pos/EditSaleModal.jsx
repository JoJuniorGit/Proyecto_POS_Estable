import React, { useState, useEffect, useRef } from 'react';
import Modal from '../ui/Modal';
import SearchBar from './SearchBar';
import QuantityInput from './QuantityInput';
import { updateSaleItems } from '../../services/salesApi';
import { formatNumberEs, formatQuantity } from '../../utils/formatters';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { Trash2, AlertTriangle, Save, Loader2, Plus, Minus, Pencil, Lock } from 'lucide-react';
import '../register/RegisterModals.css';
import './EditSaleModal.css';

const toBsSCeiling = (usd, rate) => (usd > 0 && rate > 0 ? Math.ceil(usd * rate * 100) / 100 : 0);

/** Conversión exacta a 2dp (sin techo ni regla de efectivo): USD × tasa. */
const toBsSExact = (usd, rate) => (usd > 0 && rate > 0 ? Math.round(usd * rate * 100) / 100 : 0);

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
 * Bs.S unitario de una línea DENTRO del modal de edición. Una línea con precio manual autorizado
 * no pasa por el helper de redondeo de efectivo (enteros/psicológicos) ni por el snapshot que
 * ese helper pudo escribir: se usa el valor exacto USD × tasa a 2 decimales. Las líneas de
 * catálogo conservan su snapshots/techo canónico.
 */
export function resolveEditUnitPriceBsS(item, rate) {
  if (item?.isManualPrice || item?.isCustomPrice) {
    return toBsSExact(Number(item?.unitPrice) || 0, rate);
  }

  return resolveUnitPriceBsS(item?.unitPriceBsS, item?.unitPrice, rate);
}

/**
 * Precio unitario de una línea con la MISMA regla del backend (`RecalculateTotalAsync`): una
 * línea con precio manual conserva el monto aprobado; el resto aplica Mayor solo si el pedido es
 * al mayor, el producto admite Mayor y la cantidad alcanza el mínimo exigido. Devuelve también la
 * tarifa aplicada para el indicador compacto de la fila.
 */
export function resolveLinePrice(item) {
  if (item?.isCustomPrice) {
    return { unitPrice: Number(item.unitPrice) || 0, priceSource: 'Manual' };
  }

  const retail = Number(item?.retailUnitPrice) > 0
    ? Number(item.retailUnitPrice)
    : (Number(item?.unitPrice) || 0);
  const wholesale = Number(item?.wholesaleUnitPrice) || 0;
  const minWholesale = Number(item?.minWholesaleQuantity) || 0;
  const appliesWholesale = Boolean(item?.isWholesaleSale)
    && Boolean(item?.hasWholesale)
    && minWholesale > 0
    && (Number(item?.quantity) || 0) >= minWholesale
    && wholesale > 0;

  return {
    unitPrice: appliesWholesale ? wholesale : retail,
    priceSource: appliesWholesale ? 'Wholesale' : 'Retail',
  };
}

/** La línea al mayor bajó del mínimo y recibió Detal: se muestra el indicador de la fila. */
export function showsRetailFallback(item) {
  return Boolean(item?.isWholesaleSale)
    && Boolean(item?.hasWholesale)
    && !item?.isCustomPrice
    && Number(item?.minWholesaleQuantity) > 0
    && (Number(item?.quantity) || 0) < Number(item.minWholesaleQuantity);
}

/**
 * Aplica la regla de precio sobre una línea y devuelve la línea con precio, Bs.S y subtotales
 * recalculados. Si la tarifa no cambió conserva el snapshot Bs.S persistido (la matemática cash
 * del server); si cambió, lo re-deriva con el techo canónico.
 */
function repriceLine(item, rate) {
  const { unitPrice } = resolveLinePrice(item);
  const currentPrice = Number(item?.unitPrice) || 0;
  const priceChanged = Math.round(unitPrice * 10000) !== Math.round(currentPrice * 10000);
  const unitPriceBsS = priceChanged
    ? toBsSCeiling(unitPrice, rate)
    : resolveEditUnitPriceBsS({ ...item, unitPrice }, rate);
  const quantity = Number(item?.quantity) || 0;

  return {
    ...item,
    unitPrice,
    unitPriceBsS,
    subtotal: Math.round(quantity * unitPrice * 100) / 100,
    subtotalBsS: Math.round(quantity * unitPriceBsS * 100) / 100,
  };
}

/**
 * Cambia la cantidad de una línea y recalcula en vivo precio unitario, subtotal y Bs.S con la
 * regla del backend. Función pura: el modal solo reemplaza el estado con el resultado.
 */
export function updateItemQuantity(items, idx, newQty, rate) {
  const current = items[idx];
  if (!current) return items;

  // Precio manual autorizado: la cantidad no se edita; solo se permite eliminar la fila.
  if (isLineQuantityLocked(current)) return items;

  if (newQty === '') {
    const updated = [...items];
    updated[idx] = { ...current, quantity: '' };
    return updated;
  }

  const rawNum = typeof newQty === 'number' ? newQty : parseFloat(String(newQty).replace(',', '.'));
  const isFrac = Boolean(
    current.isFractional ||
    current.isFractionable ||
    (current.unitOfMeasure && current.unitOfMeasure !== 'Und' && current.unitOfMeasure !== 0)
  );
  const qty = isNaN(rawNum) ? 1 : rawNum;
  const validatedQty = isFrac ? Math.round(qty * 1000) / 1000 : Math.max(1, Math.trunc(qty));

  const updated = [...items];
  updated[idx] = repriceLine({ ...current, quantity: validatedQty }, rate);
  return updated;
}

/**
 * Agrega un producto desde el buscador. Si ya existe una línea del mismo SKU a precio de
 * catálogo la incrementa; si la única línea existente tiene precio manual autorizado, agrega
 * una línea NUEVA a catálogo y deja la bloqueada intacta (jamás se fusiona con ella).
 */
export function addOrIncrementProduct(items, prod, accountRate, isWholesaleSale = false) {
  if (!prod) return items;

  const retailUnitPrice = Number(prod.priceRetailUSD) > 0
    ? Number(prod.priceRetailUSD)
    : Number(prod.priceUSD || prod.unitPriceUSD || 0);
  const wholesaleUnitPrice = Number(prod.priceWholesaleUSD) || 0;
  const minWholesaleQuantity = Number(prod.minWholesaleQuantity) || 0;
  const isFrac = Boolean(
    prod.isFractional ||
    prod.isFractionable ||
    (prod.unitOfMeasure && prod.unitOfMeasure !== 'Und' && prod.unitOfMeasure !== 0)
  );
  const unitOfMeasure = prod.unitOfMeasure || 'Und';

  const existingIdx = items.findIndex(i => i.productId === prod.id && !isLineQuantityLocked(i));
  if (existingIdx >= 0) {
    const updated = [...items];
    const current = updated[existingIdx];
    const step = !current.isFractional ? 1 : (current.unitOfMeasure === 'Grs' || current.unitOfMeasure === 'Ml' ? 100 : current.unitOfMeasure === 'Lb' ? 0.25 : 0.100);
    const newQty = Math.round(((Number(current.quantity) || 0) + step) * 1000) / 1000;

    updated[existingIdx] = repriceLine({ ...current, quantity: newQty }, accountRate);
    return updated;
  }

  const initialQty = isFrac && (unitOfMeasure === 'Grs' || unitOfMeasure === 'Ml') ? 100 : (isFrac && unitOfMeasure === 'Lb' ? 0.25 : (isFrac ? 0.100 : 1));
  const newItem = {
    saleItemId: 0,
    productId: prod.id,
    productName: prod.name,
    displayProductName: prod.displayProductName || (unitOfMeasure !== 'Und' ? `${prod.name} (${unitOfMeasure})` : prod.name),
    isFractional: isFrac,
    unitOfMeasure: unitOfMeasure,
    quantity: initialQty,
    unitPrice: retailUnitPrice,
    unitPriceBsS: toBsSCeiling(retailUnitPrice, accountRate),
    retailUnitPrice,
    wholesaleUnitPrice,
    minWholesaleQuantity,
    hasWholesale: Boolean(prod.hasWholesale),
    isManualPrice: false,
    isCustomPrice: false,
    isWholesaleSale
  };

  return [...items, repriceLine(newItem, accountRate)];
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
    const unitBsS = resolveEditUnitPriceBsS(i, accountRate);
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
        const unitBsS = resolveEditUnitPriceBsS(item, accountRate);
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
export function buildEditableItems(sale, accountRate) {  if (!sale?.items) return [];
  const isWholesaleSale = String(sale.priceListType || '').toLowerCase() === 'wholesale';

  return sale.items.map(i => {
    const unitPriceUSD = Number(i.unitPrice ?? i.unitPriceUSD ?? 0);
    const qty = Number(i.quantity) || 1;
    const isManualPrice = Boolean(i.isManualPrice || i.isCustomPrice || i.priceSource === 'Manual');
    const unitPriceBsS = resolveEditUnitPriceBsS(
      { unitPrice: unitPriceUSD, unitPriceBsS: i.unitPriceBsS, isManualPrice },
      accountRate
    );
    const isFractional = Boolean(
      i.isFractional ||
      i.isFractionable ||
      (i.unitOfMeasure && i.unitOfMeasure !== 'Und' && i.unitOfMeasure !== 0)
    );

    return {
      saleItemId: Number(i.id) || 0,
      productId: i.productId,
      productName: i.productName,
      displayProductName: i.displayProductName || (i.unitOfMeasure && i.unitOfMeasure !== 'Und' ? `${i.productName} (${i.unitOfMeasure})` : i.productName),
      isFractional,
      unitOfMeasure: i.unitOfMeasure || 'Und',
      quantity: qty,
      unitPrice: unitPriceUSD,
      unitPriceBsS: unitPriceBsS,
      subtotal: Math.round(qty * unitPriceUSD * 100) / 100,
      subtotalBsS: Math.round(qty * unitPriceBsS * 100) / 100,
      // Referencias de catálogo para recalcular en vivo sin confiar en el precio al guardar.
      retailUnitPrice: Number(i.retailUnitPrice) > 0 ? Number(i.retailUnitPrice) : unitPriceUSD,
      wholesaleUnitPrice: Number(i.wholesaleUnitPrice) || 0,
      minWholesaleQuantity: Number(i.minWholesaleQuantity) || 0,
      hasWholesale: Boolean(i.hasWholesale),
      isManualPrice: Boolean(i.isManualPrice || i.isCustomPrice || i.priceSource === 'Manual'),
      isCustomPrice: Boolean(i.isCustomPrice),      isWholesaleSale
    };
  });
}

/**
 * Las líneas con precio manual autorizado solo se pueden eliminar: su cantidad y su precio
 * quedan bloqueados, así que el stepper nunca debe disparar un recálculo sobre ellas.
 */
function isLineQuantityLocked(item) {
  return Boolean(item?.isManualPrice || item?.isCustomPrice);
}

/**
 * Paso de cantidad de una línea: el mismo que usan el stepper y el alta de productos
 * (unidades enteras, 100 Grs/Ml, 0,25 Lb, 0,100 Kg/Lt). Función pura para teclado y render.
 */
export function resolveItemStep(item) {
  const isFrac = Boolean(
    item?.isFractional ||
    item?.isFractionable ||
    (item?.unitOfMeasure && item?.unitOfMeasure !== 'Und' && item?.unitOfMeasure !== 0)
  );
  if (!isFrac) return 1;
  if (item?.unitOfMeasure === 'Grs' || item?.unitOfMeasure === 'Ml') return 100;
  if (item?.unitOfMeasure === 'Lb') return 0.25;
  return 0.100;
}

/** Fila activa tras agregar: la última si el producto entró nuevo, o la línea de catálogo tocada. */
export function findActiveIndexForProduct(items, productId, previousLength) {
  if (items.length > previousLength) return items.length - 1;
  const index = items.findIndex(
    item => item?.productId === productId && !isLineQuantityLocked(item)
  );
  return index >= 0 ? index : items.length - 1;
}

/** Fila activa tras eliminar: la adyacente, o la última si se borró el final. */
export function nextActiveIndexAfterRemoval(removedIndex, remainingCount) {
  if (remainingCount <= 0) return -1;
  return Math.min(removedIndex, remainingCount - 1);
}

/**
 * Contrato de teclado del modal de edición. Devuelve null cuando la tecla pertenece al control
 * enfocado (texto editable); F2/F4/F8 siempre se consumen para que no lleguen al POS de fondo.
 * @param {{ key?: string, code?: string, isEditableTarget?: boolean, isDropdownOpen?: boolean, itemCount?: number, activeIndex?: number, isQuantityLocked?: boolean, canSave?: boolean, isSaving?: boolean }} state
 * @returns {{ action: 'focusSearch'|'save'|'cancel'|'moveSelection'|'increaseQuantity'|'decreaseQuantity'|'removeItem'|null, preventDefault: boolean, stopPropagation: boolean, delta?: number } | null}
 */
export function resolveEditSaleShortcut({
  key = '',
  code = '',
  isEditableTarget = false,
  isDropdownOpen = false,
  itemCount = 0,
  activeIndex = -1,
  isQuantityLocked = false,
  canSave = false,
  isSaving = false,
} = {}) {
  const handled = { action: null, preventDefault: true, stopPropagation: true };

  if (key === 'F2') return { ...handled, action: 'focusSearch' };
  if (key === 'F4') return { ...handled, action: canSave && !isSaving ? 'save' : null };
  if (key === 'F8') return { ...handled, action: isSaving ? null : 'cancel' };

  if (key === 'ArrowUp' || key === 'ArrowDown') {
    if (isDropdownOpen || itemCount <= 0) return null;
    return {
      ...handled,
      action: 'moveSelection',
      delta: key === 'ArrowUp' ? -1 : 1,
    };
  }

  // Supr/+/- pertenecen al texto cuando el foco está en un campo editable.
  if (isEditableTarget) return null;

  const hasActiveItem = activeIndex >= 0 && activeIndex < itemCount;

  if (key === 'Delete' || key === 'Del') {
    return hasActiveItem ? { ...handled, action: 'removeItem' } : null;
  }

  if (key === '+' || key === 'Add' || code === 'NumpadAdd') {
    if (!hasActiveItem || isQuantityLocked) return handled;
    return { ...handled, action: 'increaseQuantity' };
  }

  if (key === '-' || key === 'Subtract' || code === 'NumpadSubtract') {
    if (!hasActiveItem || isQuantityLocked) return handled;
    return { ...handled, action: 'decreaseQuantity' };
  }

  return null;
}

/**
 * Firma de las líneas bloqueadas (producto + cantidad) para que "Guardar cambios" detecte la
 * eliminación de una línea manual aunque el producto vuelva a entrar a catálogo con la misma
 * cantidad, y para no marcar cambios cuando el pedido queda intacto.
 */
function manualLinesSignature(list = []) {
  return list
    .filter(item => isLineQuantityLocked(item))
    .map(item => `${item?.productId}:${Math.round((Number(item?.quantity) || 0) * 1000)}`)
    .sort()
    .join('|');
}

/**
 * ¿La lista editada difiere del pedido persistido? Compara por producto la cantidad sumada:
 * agregar, quitar o modificar cantidades habilita "Guardar cambios"; con las mismas cantidades
 * (tolerancia de 0.0005 para las fracciones de 3 decimales) no hay nada que persistir.
 */
export function hasEditSaleChanges(items = [], sale = null, accountRate) {
  const originalItems = buildEditableItems(sale, accountRate);
  if (items.length !== originalItems.length) return true;
  if (manualLinesSignature(items) !== manualLinesSignature(originalItems)) return true;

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
  const [activeIndex, setActiveIndex] = useState(() => (sale?.items?.length > 0 ? 0 : -1));
  const [isSaving, setIsSaving] = useState(false);
  const [error, setError] = useState(null);
  const searchRef = useRef(null);
  const isSavingRef = useRef(false);

  useEffect(() => {
    const nextItems = buildEditableItems(sale, accountRate);
    setItems(nextItems);
    setActiveIndex(nextItems.length > 0 ? 0 : -1);
    setError(null);
  }, [sale, exchangeRate, accountRate]);

  const handleAddProduct = (prod) => {
    if (!prod) return;
    const isWholesaleSale = String(sale?.priceListType || '').toLowerCase() === 'wholesale';
    const nextItems = addOrIncrementProduct(items, prod, accountRate, isWholesaleSale);
    setItems(nextItems);
    setActiveIndex(findActiveIndexForProduct(nextItems, prod.id, items.length));
  };

  const handleUpdateQuantity = (idx, newQty) => {
    setItems(prev => updateItemQuantity(prev, idx, newQty, accountRate));
  };

  const handleRemoveItem = (idx) => {
    if (idx < 0 || idx >= items.length) return;
    const nextItems = items.filter((_, i) => i !== idx);
    setItems(nextItems);
    setActiveIndex(nextActiveIndexAfterRemoval(idx, nextItems.length));
  };

  // +/- con el mismo paso del stepper y recálculo Mayor/Detal; la línea manual queda intacta.
  const handleStepQuantity = (idx, direction) => {
    setItems(prev => {
      const current = prev[idx];
      if (!current || isLineQuantityLocked(current)) return prev;

      const step = resolveItemStep(current);
      const currentQty = Number(current.quantity) || 0;
      const newQty = direction > 0
        ? Math.round((currentQty + step) * 1000) / 1000
        : Math.max(step, Math.round((currentQty - step) * 1000) / 1000);
      return updateItemQuantity(prev, idx, newQty, accountRate);
    });
  };

  // Cálculos financieros reactivos en tiempo real (8.186-T7b: resumen puro y testeable)
  const {
    totalPaidUSD,
    newTotalUSD,
    newTotalBsS,
    newTotalEffectiveUsd,
    previousTotalBsS,
    isBelowPaidAmount,
  } = computeEditSaleSummary({ items, sale, exchangeRate });

  // El Total se resalta solo cuando difiere del total persistido del pedido.
  const newTotalChanged = Math.abs(newTotalBsS - previousTotalBsS) > 0.005;

  // Mismo resumen del pie WPF: "N productos · M unidades" del pedido editado.
  const productCount = items.length;
  const unitCount = items.reduce((acc, i) => acc + (Number(i.quantity) || 0), 0);
  const productCountLabel = `${productCount} ${productCount === 1 ? 'producto' : 'productos'} · ${formatQuantity(unitCount)} ${unitCount === 1 ? 'unidad' : 'unidades'}`;

  // Validaciones: sin cambios reales no hay nada que guardar; tampoco con líneas en cero.
  const canSave = hasEditSaleChanges(items, sale, accountRate)
    && items.length > 0
    && items.every(i => Number(i.quantity) > 0)
    && !isBelowPaidAmount;

  const handleSave = async () => {
    if (isSavingRef.current || !sale?.id || !canSave) return;
    isSavingRef.current = true;
    setIsSaving(true);
    setError(null);
    try {
      const payloadItems = items.map(i => ({
        saleItemId: i.saleItemId || 0,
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
      isSavingRef.current = false;
      setIsSaving(false);
    }
  };

  const handleClose = () => {
    if (!isSavingRef.current) {
      onClose?.();
    }
  };

  // Estado vivo para el listener capture sin re-suscribirlo en cada tecla.
  const keyboardStateRef = useRef(null);
  keyboardStateRef.current = {
    itemCount: items.length,
    activeIndex,
    isQuantityLocked: isLineQuantityLocked(items[activeIndex]),
    canSave,
    isSaving,
    isDropdownOpen: () => searchRef.current?.isDropdownOpen?.() === true,
    focusSearch: () => searchRef.current?.focus(),
    save: handleSave,
    cancel: handleClose,
    remove: () => handleRemoveItem(activeIndex),
    step: (direction) => handleStepQuantity(activeIndex, direction),
    move: (delta) => setActiveIndex(prev => {
      const count = items.length;
      if (count === 0) return -1;
      if (prev < 0) return 0;
      return Math.min(count - 1, Math.max(0, prev + delta));
    }),
  };

  // Captura global con limpieza: el modal consume F2/F4/F8, ↑/↓, +/− y Supr antes del POS.
  useEffect(() => {
    if (!isOpen) return undefined;

    const handleKeyDown = (event) => {
      const state = keyboardStateRef.current;
      if (!state) return;

      const isEditableTarget = Boolean(
        event.target?.closest?.('input, textarea, select, [contenteditable="true"]')
      );
      const directive = resolveEditSaleShortcut({
        key: event.key,
        code: event.code,
        isEditableTarget,
        isDropdownOpen: state.isDropdownOpen(),
        itemCount: state.itemCount,
        activeIndex: state.activeIndex,
        isQuantityLocked: state.isQuantityLocked,
        canSave: state.canSave,
        isSaving: state.isSaving,
      });
      if (!directive) return;

      event.preventDefault();
      if (directive.stopPropagation) event.stopPropagation();

      switch (directive.action) {
        case 'focusSearch':
          state.focusSearch();
          break;
        case 'save':
          state.save();
          break;
        case 'cancel':
          state.cancel();
          break;
        case 'moveSelection':
          state.move(directive.delta);
          break;
        case 'increaseQuantity':
          state.step(1);
          break;
        case 'decreaseQuantity':
          state.step(-1);
          break;
        case 'removeItem':
          state.remove();
          break;
        default:
          break;
      }
    };

    window.addEventListener('keydown', handleKeyDown, true);
    return () => window.removeEventListener('keydown', handleKeyDown, true);
  }, [isOpen]);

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
        <div className="es-footer">
          <div className="es-footer-total">
            <div className="es-footer-meta">
              <span className="es-footer-count">{productCountLabel}</span>
              <span
                className="es-shortcut-legend"
                title="↑/↓: seleccionar línea · +/−: ajustar cantidad · Supr: eliminar"
              >
                ↑/↓ · +/− · Supr
              </span>
            </div>
            <span className="es-footer-total-label">Total</span>
            <span className={`es-footer-total-value${newTotalChanged ? ' is-changed' : ''}`}>
              {formatSecondary(newTotalBsS)}
              {isDual && (
                <span className="es-footer-total-secondary">({formatPrimary(newTotalEffectiveUsd)})</span>
              )}
            </span>
          </div>
          <div className="es-footer-actions">
            <button type="button" className="regmod-btn regmod-btn--secondary" onClick={onClose} disabled={isSaving}>
              Cancelar (F8)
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
                  <Save size={16} /> Guardar cambios (F4)
                </>
              )}
            </button>
          </div>
        </div>
      )}
    >
      {error && (
        <div className="alert alert-danger text-sm">
          {error}
        </div>
      )}

      {/* Buscador de Productos (Mismo componente del POS) */}
      <div className="es-search-area">
        <SearchBar ref={searchRef} onSelectProduct={handleAddProduct} ariaLabel="Agregar producto al pedido" />
      </div>

      {/* Tabla de Productos Editables con Estilo del Carrito del POS */}
      <div className="cart-table-wrapper custom-scrollbar es-table-wrapper">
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
                const unitBsS = resolveEditUnitPriceBsS(item, accountRate);
                const subtotalBsS = Math.round(qty * unitBsS * 100) / 100;
                const isFrac = Boolean(
                  item.isFractional ||
                  item.isFractionable ||
                  (item.unitOfMeasure && item.unitOfMeasure !== 'Und' && item.unitOfMeasure !== 0)
                );
                const step = resolveItemStep(item);
                const isActive = activeIndex === idx;

                return (
                  <tr
                    key={`${item.saleItemId || 'new'}-${item.productId}-${idx}`}
                    className={`cart-row${isActive ? ' selected' : ''}`}
                    aria-selected={isActive}
                    onClick={() => setActiveIndex(idx)}
                  >
                    <td className="font-medium">
                      <span className="es-product-name">{item.displayProductName || item.productName}</span>
                      {isLineQuantityLocked(item) && (
                        <span className="es-manual-badge" title="Precio manual autorizado">
                          Precio manual
                        </span>
                      )}
                      {showsRetailFallback(item) && (
                        <span className="es-price-source">
                          {`Aplicó Detal · mín. mayor: ${formatQuantity(item.minWholesaleQuantity)}`}
                        </span>
                      )}
                    </td>

                    <td className="text-center">
                      {isLineQuantityLocked(item) ? (
                        <span
                          className="es-qty-locked"
                          title="Cantidad bloqueada por precio manual autorizado"
                          aria-label={`Cantidad bloqueada por precio manual autorizado: ${formatQuantity(item.quantity)}`}
                        >
                          <Lock size={12} aria-hidden="true" />
                          <span>{formatQuantity(item.quantity)}</span>
                        </span>
                      ) : (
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
                      )}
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
        <div className="alert alert-warning flex-align-center gap-2 es-warning">
          <AlertTriangle size={18} className="flex-shrink-0" />
          <span>El nuevo total ({formatPrimary(newTotalUSD)}) no puede ser menor a lo ya abonado por el cliente ({formatPrimary(totalPaidUSD)}).</span>
        </div>
      )}
    </Modal>
  );
}
