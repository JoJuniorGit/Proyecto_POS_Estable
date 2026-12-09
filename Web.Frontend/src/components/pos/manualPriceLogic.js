/**
 * Pure calculation, bidirectional currency sync, Base vs. Manual comparison,
 * and submission orchestration for POS manual price override.
 * Parity with WPF ManualPriceDialogViewModel (2-decimal ceiling in Bs.S, 4-decimal USD,
 * Single & Dual monetary profiles, stable Idempotency-Key across 403 -> startWait -> retry).
 */

export function parsePositiveNumber(raw) {
  if (raw === null || raw === undefined) return null;
  const normalized = String(raw).trim().replace(',', '.');
  if (!normalized) return null;
  const num = Number(normalized);
  if (!Number.isFinite(num)) return NaN;
  return num;
}

export const MAX_QUANTITY_DECIMALS = 3;

/**
 * Devuelve el texto editable de cantidad o null si la entrada debe rechazarse.
 * - No fraccionario: solo dígitos (sin punto/coma).
 * - Fraccionario: dígitos con un separador `.` o `,` y hasta 3 decimales; permite estados
 *   intermedios como "", "0.", "0," o "1." mientras el usuario teclea.
 */
export function sanitizeQuantityText(raw, isFractional) {
  const text = raw === null || raw === undefined ? '' : String(raw);
  if (!isFractional) {
    return /^\d*$/.test(text) ? text : null;
  }
  return new RegExp(`^\\d*[.,]?\\d{0,${MAX_QUANTITY_DECIMALS}}$`).test(text) ? text : null;
}

/** Fuerza una cantidad válida al cambiar de producto (un decimal colado pasa a "1"). */
export function coerceQuantityTextForProduct(quantityText, isFractional) {
  const sanitized = sanitizeQuantityText(quantityText, isFractional);
  if (sanitized === null || sanitized === '') return '1';
  const parsed = parsePositiveNumber(sanitized);
  if (parsed === null || Number.isNaN(parsed) || parsed <= 0) return '1';
  return sanitized;
}

/** Validación compartida por el modal y los tests: entero >= 1 o decimal > 0 con máx. 3 decimales. */
export function validateManualPriceQuantity(quantityText, isFractional) {
  const sanitized = sanitizeQuantityText(quantityText, isFractional);
  if (sanitized === null) {
    return {
      ok: false,
      quantity: null,
      error: isFractional
        ? 'La cantidad admite hasta 3 decimales.'
        : 'Este producto solo admite cantidades enteras.',
    };
  }

  const parsed = parsePositiveNumber(sanitized);
  if (parsed === null || Number.isNaN(parsed) || parsed <= 0) {
    return { ok: false, quantity: null, error: 'Ingrese una cantidad válida mayor a cero.' };
  }

  if (!isFractional) {
    if (!Number.isInteger(parsed)) {
      return { ok: false, quantity: null, error: 'Este producto solo admite cantidades enteras.' };
    }
    return { ok: true, quantity: Math.trunc(parsed), error: null };
  }

  return { ok: true, quantity: Math.round(parsed * 1000) / 1000, error: null };
}

export function ceilToTwoDecimals(value) {
  return Math.ceil((value - 1e-12) * 100) / 100;
}

export function roundToFourDecimals(value) {
  return Math.round(value * 10000) / 10000;
}

function formatDerivedUsd(value) {
  const rounded = roundToFourDecimals(value);
  const fixed4 = rounded.toFixed(4);
  const trimmed = fixed4.replace(/0+$/, '');
  const parts = trimmed.split('.');
  if (!parts[1] || parts[1].length < 2) {
    return rounded.toFixed(2);
  }
  return trimmed;
}

/**
 * Source-driven update when the user edits USD (primary currency).
 * Preserves the exact text typed by the user and updates only the opposite field (Bs.S).
 */
export function syncManualPriceOnUsdChange(rawUsdText, { exchangeRate = 0, isSingleMode = false } = {}) {
  const text = rawUsdText == null ? '' : String(rawUsdText);
  const trimmed = text.trim();
  if (!trimmed) {
    return { usdText: text, localText: '', lastEditedCurrency: null };
  }

  const parsed = parsePositiveNumber(trimmed);
  const rate = Number(exchangeRate) || 0;
  if (isSingleMode || Number.isNaN(parsed) || parsed === null || parsed <= 0 || rate <= 0) {
    return { usdText: text, localText: '', lastEditedCurrency: 'USD' };
  }

  const derivedLocal = ceilToTwoDecimals(parsed * rate);
  return {
    usdText: text,
    localText: derivedLocal.toFixed(2),
    lastEditedCurrency: 'USD',
  };
}

/**
 * Source-driven update when the user edits Bs.S (secondary currency).
 * Preserves the exact text typed in Bs.S and updates only USD (zero ping-pong).
 */
export function syncManualPriceOnLocalChange(rawLocalText, { exchangeRate = 0 } = {}) {
  const text = rawLocalText == null ? '' : String(rawLocalText);
  const trimmed = text.trim();
  if (!trimmed) {
    return { usdText: '', localText: text, lastEditedCurrency: null };
  }

  const parsed = parsePositiveNumber(trimmed);
  const rate = Number(exchangeRate) || 0;
  if (Number.isNaN(parsed) || parsed === null || parsed <= 0 || rate <= 0) {
    return { usdText: '', localText: text, lastEditedCurrency: 'VES' };
  }

  const derivedUsd = roundToFourDecimals(parsed / rate);
  return {
    usdText: derivedUsd > 0 ? formatDerivedUsd(derivedUsd) : '',
    localText: text,
    lastEditedCurrency: 'VES',
  };
}

export function deriveManualPriceValues({
  usdText = '',
  localText = '',
  exchangeRate = 0,
  isSingleMode = false,
  quantityText = '1',
  isFractional = false,
  lastEditedCurrency = null,
} = {}) {
  const quantityValidation = validateManualPriceQuantity(quantityText, isFractional);
  if (!quantityValidation.ok) {
    return { ok: false, error: quantityValidation.error };
  }

  const usdParsed = parsePositiveNumber(usdText);
  const localParsed = isSingleMode ? null : parsePositiveNumber(localText);

  if (Number.isNaN(usdParsed) || (usdParsed !== null && usdParsed <= 0)) {
    return { ok: false, error: 'El precio en moneda primaria debe ser mayor a cero.' };
  }
  if (Number.isNaN(localParsed) || (localParsed !== null && localParsed <= 0)) {
    return { ok: false, error: 'El precio en moneda local debe ser mayor a cero.' };
  }
  if (usdParsed === null && localParsed === null) {
    return { ok: false, error: 'Ingrese al menos un precio positivo.' };
  }

  const rate = Number(exchangeRate) || 0;
  const normalizedQty = quantityValidation.quantity;

  if (isSingleMode) {
    const unitPriceUsd = roundToFourDecimals(usdParsed);
    const unitPriceLocal = rate > 0 ? ceilToTwoDecimals(unitPriceUsd * rate) : unitPriceUsd;
    return {
      ok: true,
      quantity: normalizedQty,
      unitPriceUsd,
      unitPriceLocal,
      error: null,
    };
  }

  let unitPriceUsd = usdParsed;
  let unitPriceLocal = localParsed;

  if (lastEditedCurrency === 'USD' && unitPriceUsd !== null && rate > 0) {
    unitPriceUsd = roundToFourDecimals(unitPriceUsd);
    unitPriceLocal = ceilToTwoDecimals(unitPriceUsd * rate);
  } else if (lastEditedCurrency === 'VES' && unitPriceLocal !== null && rate > 0) {
    unitPriceLocal = ceilToTwoDecimals(unitPriceLocal);
    unitPriceUsd = roundToFourDecimals(unitPriceLocal / rate);
  } else if (unitPriceUsd !== null && unitPriceLocal === null) {
    if (rate <= 0) {
      return { ok: false, error: 'No hay tasa de cambio vigente para calcular el monto local.' };
    }
    unitPriceUsd = roundToFourDecimals(unitPriceUsd);
    unitPriceLocal = ceilToTwoDecimals(unitPriceUsd * rate);
  } else if (unitPriceLocal !== null && unitPriceUsd === null) {
    if (rate <= 0) {
      return { ok: false, error: 'No hay tasa de cambio vigente para calcular el monto en USD.' };
    }
    unitPriceLocal = ceilToTwoDecimals(unitPriceLocal);
    unitPriceUsd = roundToFourDecimals(unitPriceLocal / rate);
  } else {
    unitPriceUsd = roundToFourDecimals(unitPriceUsd);
    unitPriceLocal = ceilToTwoDecimals(unitPriceLocal);
  }

  if (unitPriceUsd <= 0 || unitPriceLocal <= 0) {
    return { ok: false, error: 'Los precios resultantes deben ser mayores a cero.' };
  }

  return {
    ok: true,
    quantity: normalizedQty,
    unitPriceUsd,
    unitPriceLocal,
    error: null,
  };
}

export function computeManualPriceComparison({
  product = null,
  derived = null,
  exchangeRate = 0,
  isSingleMode = false,
} = {}) {
  const rate = Number(exchangeRate) || 0;
  const baseUsdRaw = Number(product?.priceUSD ?? product?.unitPriceUSD ?? 0);
  const baseUsd = Number.isFinite(baseUsdRaw) && baseUsdRaw > 0 ? roundToFourDecimals(baseUsdRaw) : 0;
  const baseLocalRaw = Number(product?.priceBsS ?? product?.unitPriceBsS ?? 0);
  const baseLocal = Number.isFinite(baseLocalRaw) && baseLocalRaw > 0
    ? ceilToTwoDecimals(baseLocalRaw)
    : (!isSingleMode && baseUsd > 0 && rate > 0 ? ceilToTwoDecimals(baseUsd * rate) : baseUsd);

  if (!derived?.ok) {
    return {
      baseUsd,
      baseLocal,
      hasDesired: false,
      desiredUsd: null,
      desiredLocal: null,
      direction: 'none',
      deltaUsd: 0,
      deltaPct: 0,
      quantity: 1,
      lineTotalUsd: 0,
      lineTotalLocal: 0,
    };
  }

  const desiredUsd = derived.unitPriceUsd;
  const desiredLocal = derived.unitPriceLocal;
  const deltaUsd = baseUsd > 0 ? roundToFourDecimals(desiredUsd - baseUsd) : 0;
  const deltaPct = baseUsd > 0 ? ((desiredUsd - baseUsd) / baseUsd) * 100 : 0;

  let direction = 'same';
  if (baseUsd > 0 && deltaUsd < -0.0001) direction = 'lower';
  else if (baseUsd > 0 && deltaUsd > 0.0001) direction = 'higher';

  const quantity = derived.quantity;
  const lineTotalUsd = roundToFourDecimals(desiredUsd * quantity);
  const lineTotalLocal = Math.round(desiredLocal * quantity * 100) / 100;

  return {
    baseUsd,
    baseLocal,
    hasDesired: true,
    desiredUsd,
    desiredLocal,
    direction,
    deltaUsd,
    deltaPct,
    quantity,
    lineTotalUsd,
    lineTotalLocal,
  };
}

export function isManualPriceAuthorizationError(err) {
  if (!err || err.status !== 403) return false;
  const action = err.authorizationAction || err.data?.authorizationAction;
  const required = err.authorizationRequired ?? err.data?.authorizationRequired;
  return Boolean(required) && action === 'ManualPriceOverride';
}

export async function submitManualPriceItem({
  saleId,
  product,
  quantity,
  unitPriceUsd,
  unitPriceLocal,
  exchangeRate,
  idempotencyHolder,
  addItemFn,
  startWait,
  terminal = 'POS-Web',
}) {
  const signature = `${saleId}|${product.id}|${quantity}|${unitPriceUsd}|${unitPriceLocal}`;
  const idempotencyKey = idempotencyHolder.getKey(signature);
  const customPrices = {
    customUnitPriceUsd: unitPriceUsd,
    customUnitPriceLocal: unitPriceLocal,
  };

  try {
    const updatedSale = await addItemFn(
      saleId,
      product.id,
      quantity,
      exchangeRate,
      idempotencyKey,
      null,
      customPrices,
    );
    idempotencyHolder.reset();
    return { status: 'succeeded', sale: updatedSale };
  } catch (err) {
    if (!isManualPriceAuthorizationError(err) || typeof startWait !== 'function') {
      throw err;
    }

    let retrySale = null;
    const waitResult = await startWait({
      context: {
        actionType: 'ManualPriceOverride',
        saleId,
        productId: product.id,
        productName: product.name,
        quantity,
        customUnitPriceUsd: unitPriceUsd,
        customUnitPriceLocal: unitPriceLocal,
        terminal,
      },
      retry: async (token) => {
        retrySale = await addItemFn(
          saleId,
          product.id,
          quantity,
          exchangeRate,
          idempotencyKey,
          token,
          customPrices,
        );
        return retrySale;
      },
    });

    // El provider liquida el grant con `{ ok: true }` (contrato compartido con CxC, caja chica
    // y devoluciones); `outcome: 'granted'` se acepta por compatibilidad con dobles de prueba.
    const granted = waitResult?.ok === true || waitResult?.outcome === 'granted';
    if (granted && retrySale) {
      idempotencyHolder.reset();
      return { status: 'succeeded', sale: retrySale };
    }

    return {
      status: waitResult?.outcome || 'cancelled',
      sale: null,
      reason: waitResult?.reason || null,
    };
  }
}
