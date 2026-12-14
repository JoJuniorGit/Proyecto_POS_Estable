// Reglas puras de cantidad para el registro de devoluciones (S3/S4/S6/S7).
// Sin React ni JSX: el modal y las pruebas focales comparten exactamente la misma verdad.
import { roundUsd4 } from '../../utils/money.js';

const MAX_DECIMALS = 3;
const QTY_TOLERANCE = 0.0005;
const INTEGER_ONLY_MESSAGE = 'Este producto se vende por unidad; ingrese solo cantidades enteras.';
const MERMA_CUSTODY_MESSAGE = 'No aplica merma a mercancía en custodia.';

/**
 * Filas visuales del modal: un SaleItem con entregado y custodia se parte en dos filas para que
 * cada origen tenga su propio stepper y su propio máximo. El payload se consolida después.
 * @param {object[]} items
 * @returns {{ key: string, item: object, origin: 'delivered'|'custody', availableQuantity: number, allowsDecimals: boolean }[]}
 */
export function buildReturnRows(items = []) {
  const rows = [];
  for (const item of Array.isArray(items) ? items : []) {
    const delivered = toAvailable(item?.availableDeliveredQuantity ?? item?.deliveredAvailableQty);
    const custody = toAvailable(item?.availableCustodyQuantity ?? item?.custodyAvailableQty);
    if (delivered > 0) {
      rows.push({
        key: `${item.originalOrderItemId}-delivered`,
        item,
        origin: 'delivered',
        availableQuantity: delivered,
        allowsDecimals: isQtyDecimalAllowed(item),
      });
    }
    if (custody > 0) {
      rows.push({
        key: `${item.originalOrderItemId}-custody`,
        item,
        origin: 'custody',
        availableQuantity: custody,
        allowsDecimals: isQtyDecimalAllowed(item),
      });
    }
  }
  return rows;
}

export function isQtyDecimalAllowed(item) {
  return item?.isFractional === true;
}

/**
 * Sanitiza texto de entrada de cantidad.
 * - Entero: conserva dígitos; si hay separador, solo la parte entera previa al primero.
 * - Decimal: normaliza coma a punto, un solo separador y hasta 3 decimales.
 * @param {unknown} rawValue
 * @param {boolean} allowsDecimals
 * @returns {string}
 */
export function sanitizeQtyInput(rawValue, allowsDecimals) {
  const raw = String(rawValue ?? '');

  // S4: negativos y notación científica se rechazan por completo; nunca se
  // transforman en otra cantidad válida (p. ej. "-1.5" no debe convertirse en "1.5").
  if (/[-+eE]/.test(raw)) return '';

  if (!allowsDecimals) {
    const separatorIndex = raw.search(/[.,]/);
    const integerPart = separatorIndex === -1 ? raw : raw.slice(0, separatorIndex);
    return integerPart.replace(/\D/g, '');
  }

  let normalized = raw.replace(/,/g, '.').replace(/[^\d.]/g, '');
  const firstDot = normalized.indexOf('.');
  if (firstDot !== -1) {
    const integerPart = normalized.slice(0, firstDot);
    const decimalPart = normalized.slice(firstDot + 1).replace(/\./g, '').slice(0, MAX_DECIMALS);
    normalized = `${integerPart}.${decimalPart}`;
  }
  return normalized;
}

/**
 * Convierte la entrada en número. Entrada vacía, inválida o negativa devuelve 0.
 * @param {unknown} rawValue
 * @param {boolean} allowsDecimals
 * @returns {number}
 */
export function parseQtyInput(rawValue, allowsDecimals) {
  const trimmed = String(rawValue ?? '').trim();
  if (!trimmed || trimmed.startsWith('-')) return 0;

  const sanitized = sanitizeQtyInput(trimmed, allowsDecimals);
  if (!sanitized || sanitized === '.') return 0;

  const parsed = Number(sanitized);
  if (!Number.isFinite(parsed) || parsed < 0) return 0;
  return allowsDecimals ? parsed : Math.trunc(parsed);
}

export function stepForQty(allowsDecimals) {
  return allowsDecimals ? 0.5 : 1;
}

function floorQtyScale(value) {
  return Math.floor(value * 1000 + 1e-7) / 1000;
}

/**
 * Limita la cantidad a [0, max] y a la escala permitida.
 * @param {unknown} value
 * @param {unknown} max
 * @param {boolean} allowsDecimals
 * @returns {number}
 */
export function clampQty(value, max, allowsDecimals) {
  const numericMax = Number(max);
  const safeMax = Number.isFinite(numericMax) && numericMax > 0 ? numericMax : 0;
  const numericValue = Number(value);

  if (!Number.isFinite(numericValue) || numericValue <= 0 || safeMax === 0) return 0;

  if (allowsDecimals) {
    // El máximo se recorta hacia abajo: el input admite 3 decimales y nunca debe
    // superar una disponibilidad de 4 decimales devuelta por el backend.
    const roundedValue = Math.round(numericValue * 1000) / 1000;
    return Math.min(roundedValue, floorQtyScale(safeMax));
  }

  return Math.min(Math.trunc(numericValue), Math.trunc(safeMax));
}

/**
 * Formato de exhibición: entero limpio o decimal con coma y ceros finales recortados.
 * @param {unknown} value
 * @param {boolean} allowsDecimals
 * @returns {string}
 */
export function formatQtyDisplay(value, allowsDecimals) {
  const numeric = Number(value);
  if (!Number.isFinite(numeric)) return '0';

  if (!allowsDecimals) return String(Math.trunc(numeric));

  return String(floorQtyScale(numeric)).replace('.', ',');
}

function toAvailable(value) {
  const numeric = Number(value);
  return Number.isFinite(numeric) && numeric > 0 ? numeric : 0;
}

function toQtyNumber(value) {
  const raw = String(value ?? '').trim().replace(',', '.');
  if (!raw || /[-+eE]/.test(raw)) return 0;
  const numeric = Number(raw);
  return Number.isFinite(numeric) && numeric > 0 ? numeric : 0;
}

function round4(value) {
  return roundUsd4(value);
}

/**
 * Descompone la línea visual (reingreso/merma) en el contrato del backend.
 * La custodia se libera primero; el resto del reingreso es mercancía en buen estado.
 * @param {object} item
 * @param {unknown} reingresoValue
 * @param {unknown} mermaValue
 * @returns {{
 *   error: string|null,
 *   payload: { originalOrderItemId: number, goodConditionQty: number, damagedMermaQty: number, custodyReleasedQty: number }|null,
 *   reingreso: number,
 *   merma: number,
 *   custodyReleased: number,
 *   good: number,
 *   total: number
 * }}
 */
export function buildReturnLinePayload(item, reingresoValue, mermaValue) {
  const allowsDecimals = isQtyDecimalAllowed(item);
  const deliveredAvail = toAvailable(item?.availableDeliveredQuantity);
  const custodyAvail = toAvailable(item?.availableCustodyQuantity);
  const totalAvail = deliveredAvail + custodyAvail;
  const rawReingreso = toQtyNumber(reingresoValue);
  const rawMerma = toQtyNumber(mermaValue);

  const emptyResult = {
    error: null,
    payload: null,
    reingreso: 0,
    merma: 0,
    custodyReleased: 0,
    good: 0,
    total: 0,
  };

  if (!allowsDecimals && (!Number.isInteger(rawReingreso) || !Number.isInteger(rawMerma))) {
    return { ...emptyResult, error: INTEGER_ONLY_MESSAGE };
  }

  const reingreso = allowsDecimals ? Math.round(rawReingreso * 1000) / 1000 : Math.trunc(rawReingreso);
  const merma = allowsDecimals ? Math.round(rawMerma * 1000) / 1000 : Math.trunc(rawMerma);

  if (reingreso + merma > totalAvail + QTY_TOLERANCE) {
    return {
      ...emptyResult,
      reingreso,
      merma,
      error: `Reingreso + merma excede lo disponible para devolver (${formatQtyDisplay(totalAvail, allowsDecimals)}).`,
    };
  }

  if (merma > deliveredAvail + QTY_TOLERANCE) {
    return {
      ...emptyResult,
      reingreso,
      merma,
      error: `La merma excede las unidades entregadas disponibles (${formatQtyDisplay(deliveredAvail, allowsDecimals)}).`,
    };
  }

  const custodyReleased = Math.min(reingreso, custodyAvail);
  const good = reingreso - custodyReleased;
  const total = reingreso + merma;

  if (total <= 0) {
    return { ...emptyResult, reingreso, merma, custodyReleased, good, total };
  }

  return {
    error: null,
    payload: {
      originalOrderItemId: item?.originalOrderItemId,
      goodConditionQty: round4(good),
      damagedMermaQty: round4(merma),
      custodyReleasedQty: round4(custodyReleased),
    },
    reingreso,
    merma,
    custodyReleased,
    good,
    total,
  };
}

/**
 * Payload desde las dos filas separadas: `reingreso` es la cantidad entregada que vuelve a stock,
 * `merma` la pérdida de entregado y `custody` la liberación sin impacto de stock. A diferencia
 * del contrato legado, aquí no se infiere el origen: cada fila manda su propia cantidad.
 * @param {object} item
 * @param {{ reingreso?: unknown, merma?: unknown, custody?: unknown }} entry
 * @returns {{ error: string|null, payload: object|null, good: number, merma: number, custody: number, total: number }}
 */
export function buildReturnLinePayloadParts(item, { reingreso = '0', merma = '0', custody = '0' } = {}) {
  const allowsDecimals = isQtyDecimalAllowed(item);
  const deliveredAvail = toAvailable(item?.availableDeliveredQuantity ?? item?.deliveredAvailableQty);
  const custodyAvail = toAvailable(item?.availableCustodyQuantity ?? item?.custodyAvailableQty);
  const rawGood = toQtyNumber(reingreso);
  const rawMerma = toQtyNumber(merma);
  const rawCustody = toQtyNumber(custody);

  const emptyResult = { error: null, payload: null, good: 0, merma: 0, custody: 0, total: 0 };

  if (!allowsDecimals
    && (!Number.isInteger(rawGood) || !Number.isInteger(rawMerma) || !Number.isInteger(rawCustody))) {
    return { ...emptyResult, error: INTEGER_ONLY_MESSAGE };
  }

  const good = allowsDecimals ? round4(rawGood) : Math.trunc(rawGood);
  const damaged = allowsDecimals ? round4(rawMerma) : Math.trunc(rawMerma);
  const released = allowsDecimals ? round4(rawCustody) : Math.trunc(rawCustody);
  const total = good + damaged + released;
  const quantities = { good, merma: damaged, custody: released, total };

  if (total <= 0) {
    return { ...emptyResult, ...quantities };
  }

  if (damaged > 0 && deliveredAvail <= 0) {
    return { ...emptyResult, ...quantities, error: MERMA_CUSTODY_MESSAGE };
  }

  if (damaged > deliveredAvail + QTY_TOLERANCE) {
    return {
      ...emptyResult,
      ...quantities,
      error: `La merma excede las unidades entregadas disponibles (${formatQtyDisplay(deliveredAvail, allowsDecimals)}).`,
    };
  }

  if (good + damaged > deliveredAvail + QTY_TOLERANCE) {
    return {
      ...emptyResult,
      ...quantities,
      error: `Reingreso + merma excede lo disponible entregado (${formatQtyDisplay(deliveredAvail, allowsDecimals)}).`,
    };
  }

  if (released > custodyAvail + QTY_TOLERANCE) {
    return {
      ...emptyResult,
      ...quantities,
      error: `La liberación de custodia excede lo pendiente (${formatQtyDisplay(custodyAvail, allowsDecimals)}).`,
    };
  }

  return {
    error: null,
    ...quantities,
    payload: {
      originalOrderItemId: item?.originalOrderItemId,
      goodConditionQty: round4(good),
      damagedMermaQty: round4(damaged),
      custodyReleasedQty: round4(released),
    },
  };
}

/**
 * Separa las líneas editables de las que ya no tienen disponibilidad (S7).
 * @param {object[]} items
 * @returns {{ editable: object[], exhausted: object[] }}
 */
export function partitionReturnableItems(items) {
  const editable = [];
  const exhausted = [];

  for (const item of Array.isArray(items) ? items : []) {
    if (Number(item?.totalAvailableToReturnQuantity) > 0) {
      editable.push(item);
    } else {
      exhausted.push(item);
    }
  }

  return { editable, exhausted };
}

/**
 * S7: el acordeón de agotados inicia expandido solo cuando ya no queda nada elegible;
 * con artículos disponibles arranca colapsado.
 * @param {object[]} editableItems
 * @param {object[]} exhaustedItems
 * @returns {boolean}
 */
export function shouldExpandExhaustedByDefault(editableItems, exhaustedItems) {
  const editableCount = Array.isArray(editableItems) ? editableItems.length : 0;
  const exhaustedCount = Array.isArray(exhaustedItems) ? exhaustedItems.length : 0;
  return exhaustedCount > 0 && editableCount === 0;
}
