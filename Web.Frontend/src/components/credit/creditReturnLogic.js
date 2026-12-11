// Lógica pura de la devolución a crédito (17): captura, formato y resumen de líneas.
// Delega en `returnQtyRules` para compartir exactamente las mismas reglas de cantidad
// (enteros vs. fraccionarios, 3 decimales POS y clamp contra lo vendido).
import {
  clampQty,
  formatQtyDisplay,
  isQtyDecimalAllowed,
  parseQtyInput,
  sanitizeQtyInput,
  stepForQty,
} from '../returns/returnQtyRules';

export function isCreditReturnFractional(item) {
  return isQtyDecimalAllowed(item);
}

export function sanitizeCreditReturnQty(raw, isFractional) {
  return sanitizeQtyInput(raw, isFractional === true);
}

export function parseCreditReturnQty(raw, isFractional) {
  return parseQtyInput(raw, isFractional === true);
}

export function clampCreditReturnQty(value, sold, isFractional) {
  if (isFractional !== true) return clampQty(value, sold, false);

  // `clampQty` redondea a 3 decimales; el clamp fraccional trunca como
  // `sanitizeQtyInput`/`formatQtyDisplay` para no inflar la cifra tecleada.
  const truncated = Math.floor(Number(value) * 1000 + 1e-7) / 1000;
  return clampQty(truncated, sold, true);
}

export function stepCreditReturnQty(isFractional) {
  return stepForQty(isFractional === true);
}

export function formatCreditReturnQty(value, isFractional) {
  return formatQtyDisplay(value, isFractional === true);
}

export function formatCreditReturnInputValue(raw, isFractional) {
  const text = String(raw ?? '');
  return isFractional === true ? text.replace('.', ',') : text;
}

/**
 * Totaliza la selección actual sin tocar el servidor: cantidad sumada y valor estimado
 * a la primaria monetaria. El backend sigue siendo la autoridad del monto efectivo.
 */
export function computeCreditReturnSummary(lines, quantities) {
  let totalQuantity = 0;
  let estimatedPrimary = 0;
  let selectedCount = 0;

  for (const item of Array.isArray(lines) ? lines : []) {
    const quantity = parseCreditReturnQty(quantities?.[item?.id], isCreditReturnFractional(item));
    if (quantity <= 0) continue;

    totalQuantity += quantity;
    estimatedPrimary += quantity * (Number(item?.unitPrice) || 0);
    selectedCount += 1;
  }

  return {
    totalQuantity,
    estimatedPrimary,
    selectedCount,
    canSubmit: totalQuantity > 0,
  };
}

/** Contrato del endpoint: solo líneas con cantidad > 0, con `saleItemId` = id de la línea. */
export function buildCreditReturnItems(lines, quantities) {
  const items = [];
  for (const item of Array.isArray(lines) ? lines : []) {
    const quantity = parseCreditReturnQty(quantities?.[item?.id], isCreditReturnFractional(item));
    if (quantity > 0) {
      items.push({ saleItemId: item.id, quantity });
    }
  }
  return items;
}

export function formatCreditReturnUnits(totalQuantity) {
  const quantity = Number(totalQuantity);
  const safe = Number.isFinite(quantity) && quantity > 0 ? quantity : 0;
  return `${formatCreditReturnQty(safe, true)} ${safe === 1 ? 'unidad' : 'unidades'}`;
}
