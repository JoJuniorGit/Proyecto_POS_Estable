import { bsToUsd, roundBs, roundUsd, usdToBs } from './money.js';

/**
 * Formats product quantity (integer or fractional up to 3 decimals without trailing zeroes)
 * 1.000 -> "1"
 * 1.500 -> "1.5"
 * 1.750 -> "1.75"
 */
export function formatQuantity(qty) {
  if (qty === null || qty === undefined || isNaN(qty)) return '0';
  const num = typeof qty === 'number' ? qty : parseFloat(qty);
  if (isNaN(num)) return '0';
  return num % 1 === 0 ? num.toString() : num.toFixed(3).replace(/\.?0+$/, '');
}



let cachedCurrencyFormat = 'Venezuelan';
if (typeof window !== 'undefined' && window.localStorage) {
  const saved = window.localStorage.getItem('currency_format_preference');
  if (saved === 'Venezuelan' || saved === 'International') {
    cachedCurrencyFormat = saved;
  }
}

// 8.211-T4b2 (S9): el formato numérico sigue siendo independiente del régimen monetario; solo
// el símbolo de presentación viaja desde el perfil. Las pantallas que importan formatBsS/formatUSD
// directamente se actualizan sin duplicar aritmética ni reescribir cada componente.
let cachedMonetaryProfile = null;

export function setCachedMonetaryProfile(profile) {
  cachedMonetaryProfile = profile && typeof profile === 'object' ? profile : null;
}

export function getCachedMonetaryProfile() {
  return cachedMonetaryProfile;
}

/**
 * Retorna la preferencia actual de formato de moneda ('Venezuelan' | 'International').
 * @returns {'Venezuelan' | 'International'}
 */
export function getCurrencyFormat() {
  return cachedCurrencyFormat;
}

/**
 * Actualiza la preferencia en caché en memoria y en localStorage.
 * @param {'Venezuelan' | 'International'} format
 */
export function setCachedCurrencyFormat(format) {
  if (format === 'Venezuelan' || format === 'International') {
    cachedCurrencyFormat = format;
    if (typeof window !== 'undefined' && window.localStorage) {
      window.localStorage.setItem('currency_format_preference', format);
    }
  }
}

/**
 * Formats a numeric value according to the specified or active format:
 * - Venezuelan: 1250.5 -> "1.250,50", 172786.94 -> "172.786,94"
 * - International: 1250.5 -> "1,250.50", 172786.94 -> "172,786.94"
 *
 * @param {number|string} value
 * @param {'Venezuelan'|'International'} [format]
 * @param {number} [decimals]
 * @returns {string}
 */
export function formatAmount(value, format = getCurrencyFormat(), decimals = 2) {
  const effectiveFormat = (format === 'International') ? 'International' : 'Venezuelan';
  const dec = typeof decimals === 'number' && decimals >= 0 ? decimals : 2;

  if (value === null || value === undefined || value === '') {
    return effectiveFormat === 'Venezuelan'
      ? (0).toFixed(dec).replace('.', ',')
      : (0).toFixed(dec);
  }

  const num = typeof value === 'number' ? value : parseFloat(value);
  if (isNaN(num)) {
    return effectiveFormat === 'Venezuelan'
      ? (0).toFixed(dec).replace('.', ',')
      : (0).toFixed(dec);
  }

  const isNegative = num < 0;
  const absNum = Math.abs(num);
  const parts = absNum.toFixed(dec).split('.');
  const integerPartRaw = parts[0];
  const decimalPartRaw = parts[1];

  let integerPartFormatted = '';
  if (effectiveFormat === 'Venezuelan') {
    // Miles con punto .
    integerPartFormatted = integerPartRaw.replace(/\B(?=(\d{3})+(?!\d))/g, '.');
    const result = dec > 0 ? `${integerPartFormatted},${decimalPartRaw}` : integerPartFormatted;
    return isNegative ? `-${result}` : result;
  } else {
    // Miles con coma ,
    integerPartFormatted = integerPartRaw.replace(/\B(?=(\d{3})+(?!\d))/g, ',');
    const result = dec > 0 ? `${integerPartFormatted}.${decimalPartRaw}` : integerPartFormatted;
    return isNegative ? `-${result}` : result;
  }
}

/**
 * Compatibilidad con código existente: Formatea un valor numérico usando el formato activo
 * @param {number|string} amount
 * @param {number} decimals
 * @param {'Venezuelan'|'International'} [format]
 * @returns {string}
 */
export function formatNumberEs(amount, decimals = 2, format = getCurrencyFormat()) {
  return formatAmount(amount, format, decimals);
}

/**
 * Formats Bolívares: 1250.5 -> "Bs.S 1.250,50" (Venezolano) o "Bs.S 1,250.50" (Internacional)
 * @param {number|string} amount
 * @param {number} decimals
 * @param {'Venezuelan'|'International'} [format]
 * @returns {string}
 */
export function formatBsS(amount, decimals = 2, format = getCurrencyFormat(), profile = cachedMonetaryProfile) {
  const symbol = profile
    ? (profile.mode === 'Single' || !profile.secondaryCurrencyCode
      ? profile.primaryCurrencySymbol
      : profile.secondaryCurrencySymbol)
    : 'Bs.S';
  return `${symbol} ${formatAmount(amount, format, decimals)}`;
}

/**
 * Formats USD: 1250.5 -> "$ 1.250,50" (Venezolano) o "$ 1,250.50" (Internacional)
 * @param {number|string} amount
 * @param {number} decimals
 * @param {'Venezuelan'|'International'} [format]
 * @returns {string}
 */
export function formatUSD(amount, decimals = 2, format = getCurrencyFormat(), profile = cachedMonetaryProfile) {
  const symbol = profile ? profile.primaryCurrencySymbol : '$';
  return `${symbol} ${formatAmount(amount, format, decimals)}`;
}

function resolveParseMode(options) {
  if (!options) return 'local';
  if (typeof options === 'string') {
    const normalized = options.trim().toUpperCase();
    return normalized === 'DECIMAL' || normalized === 'USD' ? 'decimal' : 'local';
  }
  if (options.mode === 'decimal') return 'decimal';
  if (typeof options.currency === 'string' && options.currency.trim().toUpperCase() === 'USD') {
    return 'decimal';
  }
  return 'local';
}

/**
 * Parsea cadenas numéricas de forma flexible y segura según el modo de entrada:
 * - 'local' (default): preserva la regla inequívoca VE (`"1.500"` -> 1500, `"12.345,67"` -> 12345.67).
 * - 'decimal' (o currency `'USD'`): un único separador `.` o `,` es SIEMPRE decimal (`"1.500"` -> 1.5,
 *   `"12,50"` -> 12.5, `"36.500"` -> 36.5), conservando agrupamientos multi-separador válidos
 *   (`"1.234,56"` y `"1,234.56"` -> 1234.56) y rechazando secuencias inválidas (`"1.2.3"` -> 0).
 *
 * @param {number|string} rawValue
 * @param {{ mode?: 'local'|'decimal', currency?: string }|string} [options]
 * @returns {number}
 */
export function parseAmount(rawValue, options = {}) {
  if (rawValue === null || rawValue === undefined) return 0;
  if (typeof rawValue === 'number') return isNaN(rawValue) ? 0 : rawValue;

  let str = String(rawValue).trim();
  if (!str) return 0;

  // Manejar signo negativo
  const isNegative = str.startsWith('-');
  if (isNegative) {
    str = str.substring(1).trim();
  }

  // Eliminar prefijos de moneda como "Bs.S", "Bs", "$"
  str = str.replace(/^(Bs\.S|Bs|\$)\s*/i, '').trim();
  if (!str) return 0;

  // Separadores consecutivos inválidos (ej. ",,", "..", ".,", ",.")
  if (/[,.]{2,}/.test(str)) {
    return 0;
  }

  // Si contiene caracteres extraños (no dígitos ni . ni ,)
  if (/[^\d.,]/.test(str)) {
    return 0;
  }

  const hasDot = str.includes('.');
  const hasComma = str.includes(',');

  // Caso 1: Sin separadores
  if (!hasDot && !hasComma) {
    const num = parseFloat(str);
    return isNaN(num) ? 0 : (isNegative ? -num : num);
  }

  const parseMode = resolveParseMode(options);
  const matches = str.match(/[,.]/g) || [];

  // En modo decimal/USD, un único separador (. o ,) es siempre decimal ("1.500" -> 1.5).
  if (parseMode === 'decimal' && matches.length === 1) {
    const num = parseFloat(str.replace(',', '.'));
    return isNaN(num) ? 0 : (isNegative ? -num : num);
  }

  // Regla inequívoca (S1): punto en grupos de 3 y coma decimal opcional es miles.
  // En modo local se evalúa antes del caso de un solo separador para que "1.500" no caiga en 1.5.
  if (/^\d{1,3}(\.\d{3})+(,\d+)?$/.test(str)) {
    const [intPartRaw, decPartRaw] = str.split(',');
    const normalized = `${intPartRaw.replace(/\./g, '')}${decPartRaw ? `.${decPartRaw}` : ''}`;
    const num = parseFloat(normalized);
    return isNaN(num) ? 0 : (isNegative ? -num : num);
  }

  // Caso 2: Exactamente un separador -> se asume decimal
  if (matches.length === 1) {
    const normalized = str.replace(/[,.]/, '.');
    const num = parseFloat(normalized);
    return isNaN(num) ? 0 : (isNegative ? -num : num);
  }

  // Caso 3: Dos o más separadores -> solo formato internacional con miles válidos
  // (el formato VE ya fue capturado en el paso anterior).
  if (/^\d{1,3}(,\d{3})+(\.\d+)?$/.test(str)) {
    const [intPartRaw, decPartRaw] = str.split('.');
    const normalized = `${intPartRaw.replace(/,/g, '')}${decPartRaw ? `.${decPartRaw}` : ''}`;
    const num = parseFloat(normalized);
    return isNaN(num) ? 0 : (isNegative ? -num : num);
  }

  return 0;
}

/**
 * Parsea un número en modo decimal estricto conservando `null` para vacío y `NaN` para
 * entradas inválidas (como `"abc"` o `"1.2.3"`), evitando confundir texto inválido con `0`.
 * @param {number|string|null|undefined} rawValue
 * @returns {number|null}
 */
export function parseDecimalStrict(rawValue) {
  if (rawValue === null || rawValue === undefined) return null;
  if (typeof rawValue === 'number') return Number.isFinite(rawValue) ? rawValue : NaN;
  const trimmed = String(rawValue).trim();
  if (!trimmed) return null;
  const parsed = parseAmount(trimmed, { mode: 'decimal' });
  if (parsed === 0 && !/^-?(?:Bs\.S|Bs|\$)?\s*(?:0+(?:[.,]0*)?|[.,]0+)$/i.test(trimmed)) {
    return NaN;
  }
  return Object.is(parsed, -0) ? 0 : parsed;
}

/**
 * Alias de compatibilidad hacia atrás
 */
export function parseFormattedNumber(val, options = {}) {
  return parseAmount(val, options);
}

/**
 * 8.9-M18: normalización canónica de montos a escala entera de centésimas.
 * Convierte cualquier entrada que parseAmount entienda (incluido >2 decimales) al valor
 * monetario redondeado al céntimo más próximo (regla única usada por AtmAmountInput y
 * PaymentForm para que ambos redondeen idéntico).
 * @param {number|string} rawValue
 * @param {{ mode?: 'local'|'decimal', currency?: string }|string} [options]
 * @returns {number} centésimas (ej: "172.786" -> 17279)
 */
export function amountToCents(rawValue, options = {}) {
  const num = parseAmount(rawValue, options);
  if (!isFinite(num)) return 0;
  return Math.round(roundUsd(num) * 100);
}

/**
 * Convierte centésimas al número decimal equivalente (ej: 17279 -> 172.79).
 * @param {number} cents
 * @returns {number}
 */
export function centsToAmount(cents) {
  const n = Number(cents);
  return isFinite(n) ? n / 100 : 0;
}

/**
 * ATM-style input formatting: shifts typed digits to cents
 */
export function formatAtmInput(rawValue, decimals = 2) {
  const digits = String(rawValue || '').replace(/\D/g, '');
  if (!digits) return '';
  const num = parseInt(digits, 10) / (decimals > 0 ? 100 : 1);
  return formatNumberEs(num, decimals);
}

/**
 * Formats a date value (ISO string / Date) as es-VE locale date: "2026-08-13" -> "13/8/2026"
 */
export function formatDate(value) {
  if (!value) return '-';
  const d = new Date(value);
  return isNaN(d.getTime()) ? '-' : d.toLocaleDateString('es-VE', { day: '2-digit', month: '2-digit', year: 'numeric' });
}

/**
 * Formats a date value (ISO string / Date) as es-VE locale time (HH:mm): "2026-08-13T23:16:41" -> "11:16 p. m."
 */
export function formatTime(value) {
  if (!value) return '';
  const d = new Date(value);
  return isNaN(d.getTime()) ? '' : d.toLocaleTimeString('es-VE', { hour: '2-digit', minute: '2-digit' });
}

/**
 * Calculates exact line amounts in Bs.S and USD for cart/order items,
 * prioritizing persistent local currency values (unitPriceBsS, subtotalBsS)
 * and falling back gracefully when not available.
 * 
 * @param {object} item
 * @param {number} fallbackExchangeRate
 * @returns {{ unitBsS: number, subtotalBsS: number, unitUSD: number, subtotalUSD: number }}
 */
export function getLineAmounts(item, fallbackExchangeRate = 1) {
  if (!item) return { unitBsS: 0, subtotalBsS: 0, unitUSD: 0, subtotalUSD: 0 };
  
  const qty = Number(item.quantity) || 0;
  const rate = Number(item.appliedRate || fallbackExchangeRate || 1);
  
  const unitUSD = Number(item.unitPrice) || 0;
  const subtotalUSD = item.subtotal !== undefined ? Number(item.subtotal) : (qty * unitUSD);

  const unitBsS = Number(item.unitPriceBsS) > 0
    ? Number(item.unitPriceBsS)
    : (unitUSD > 0 ? usdToBs(unitUSD, rate) : 0);

  const subtotalBsS = Number(item.subtotalBsS) > 0
    ? Number(item.subtotalBsS)
    : (unitBsS > 0 ? roundBs(qty * unitBsS) : usdToBs(subtotalUSD, rate));

  return { unitBsS, subtotalBsS, unitUSD, subtotalUSD };
}

/**
 * 8.143: resuelve el precio en Bs.S derivándolo SIEMPRE de USD × tasa vigente
 * (ceiling a 2 decimales). El snapshot persistido `priceBsS` es solo fallback
 * cuando no hay USD o la tasa no es válida.
 * @param {number} priceUSD
 * @param {number} priceBsS
 * @param {number} exchangeRate
 * @returns {number}
 */
export function resolveBsSPrice(priceUSD, priceBsS, exchangeRate) {
  const usd = Number(priceUSD) || 0;
  const rate = Number(exchangeRate) || 0;
  if (usd > 0 && rate > 0) return usdToBs(usd, rate);
  const stored = Number(priceBsS) || 0;
  return stored > 0 ? stored : 0;
}

/**
 * 8.186 (S1/S3): precio Bs.S EFECTIVO ya proyectado por el servidor con el motor único de
 * redondeo (PricingRoundingPolicy + tasa vigente). Web NO replica la política (pasos/techo):
 * solo consume y formatea. Devuelve `effectiveBsS` cuando es un número > 0; si falta o viene
 * <= 0 usa el fallback canónico (`canonicalFallback`) — documentado como compatibilidad de
 * legado con respuestas sin el campo (el canónico es el de 8.143: USD × tasa con techo 2dp o
 * snapshot persistido).
 * @param {number} effectiveBsS Campo `effectivePriceBsS`/`effectiveWholesalePriceBsS` del DTO
 * @param {number} canonicalFallback Valor canónico local (solo legado)
 * @returns {number}
 */
export function resolveEffectiveBsS(effectiveBsS, canonicalFallback = 0) {
  const effective = Number(effectiveBsS);
  if (Number.isFinite(effective) && effective > 0) return effective;
  const fallback = Number(canonicalFallback);
  return Number.isFinite(fallback) && fallback > 0 ? fallback : 0;
}

/**
 * 8.186 (S1): decide si un cambio de tasa vigente (SignalR) debe relanzar un fetch que el
 * servidor reproyecta (catálogo, sugerencias). Ignora la transición inicial 0 → tasa (el fetch
 * de montaje ya usó la tasa del servidor) y los valores repetidos: evita el doble fetch inicial
 * y los loops de refetch.
 * @param {number} previousRate
 * @param {number} nextRate
 * @returns {boolean}
 */
export function shouldRefetchOnRateChange(previousRate, nextRate) {
  return previousRate > 0 && nextRate > 0 && previousRate !== nextRate;
}

/**
 * Formats a product's price for catalog views, returning '—' if it's a group header with independent pricing.
 * 8.186 (S1/S3): muestra el Bs.S EFECTIVO del servidor (`effectivePriceBsS`/`effectiveWholesalePriceBsS`);
 * el canónico local queda solo como fallback documentado si el campo no viene.
 * @param {object} product
 * @param {boolean} isWholesale
 * @param {string} currency 'Bs.S' | 'USD'
 * @param {number} exchangeRate
 * @returns {string}
 */
export function formatProductDisplayPrice(product, isWholesale = false, currency = 'Bs.S', exchangeRate = 1) {
  if (!product) return '—';
  if (product.isGroupHeader && product.hasIndependentPricing) {
    return '—';
  }

  const retailUSD = product.priceUSD || 0;
  const retailBsS = resolveEffectiveBsS(
    product.effectivePriceBsS,
    resolveBsSPrice(product.priceUSD, product.priceBsS, exchangeRate)
  );

  if (!isWholesale) {
    return currency === 'USD' ? formatUSD(retailUSD) : formatBsS(retailBsS);
  }

  const hasRealWholesale = (product.hasWholesale || product.priceWholesaleUSD > 0) && product.priceWholesaleUSD > 0 && product.priceWholesaleUSD < retailUSD;
  const wholesaleUSD = hasRealWholesale ? product.priceWholesaleUSD : retailUSD;
  const wholesaleBsS = hasRealWholesale
    ? resolveEffectiveBsS(product.effectiveWholesalePriceBsS, resolveBsSPrice(product.priceWholesaleUSD, 0, exchangeRate))
    : retailBsS;

  return currency === 'USD' ? formatUSD(wholesaleUSD) : formatBsS(wholesaleBsS);
}

/**
 * Sincronización USD efectivo (ANEXO XV): el $ mostrado en historial/cuentas abiertas es el
 * inverso del Bs.S EFECTIVO (monto realmente transado), no la suma canónica de precios base.
 * Prefiere el valor derivado del servidor y cae al cálculo local / canónico si viniera incompleto.
 * La inversa local delega en `bsToUsd` (4 decimales contables, misma precisión que el backend);
 * las vistas la formatean a 2 decimales.
 * @param {object} entity venta/retiro con totalBsS, appliedRate, totalUSD y/o effectiveTotalUSD
 * @returns {number} monto USD efectivo (4 decimales)
 */
export function effectiveTotalUsd(entity) {
  if (!entity) return 0;
  if (entity.effectiveTotalUSD > 0) return entity.effectiveTotalUSD;
  if (entity.totalBsS > 0 && entity.appliedRate > 0) {
    return bsToUsd(entity.totalBsS, entity.appliedRate);
  }
  return entity.totalUSD || 0;
}
