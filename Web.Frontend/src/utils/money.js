import { resolveUnitOfMeasureLabel } from './unitOfMeasure.js';

/**
 * Canonical quantity step per unit of measure (WPF/docs rule): Und/Oz always 1, Kg/Lt 0.100,
 * Lb 0.250, Grs/Ml 100, unknown fallback 1. Unit normalization reuses
 * `resolveUnitOfMeasureLabel` (case/trim/numeric enum), the existing convention.
 * @param {string|number|null|undefined} unitOfMeasure
 * @returns {number}
 */
export function getQuantityStep(unitOfMeasure) {
  switch (resolveUnitOfMeasureLabel(unitOfMeasure)) {
    case 'Kg':
    case 'Lt':
      return 0.1;
    case 'Lb':
      return 0.25;
    case 'Grs':
    case 'Ml':
      return 100;
    default:
      return 1;
  }
}

/**
 * Quantity step for a cart/sale line. Purely unit-driven: Und/Oz stay at 1 even when
 * `isFractional` is true. Accepts a line object (or a raw unit) for stepper call sites.
 * @param {{unitOfMeasure?: string|number}|string|number|null|undefined} item
 * @returns {number}
 */
export function resolveQuantityStep(item) {
  if (item === null || item === undefined) return 1;
  const unitOfMeasure = typeof item === 'object' ? item.unitOfMeasure : item;
  return getQuantityStep(unitOfMeasure);
}

/**
 * Precision-safe AwayFromZero rounding at a fixed decimal scale. The 12-significant-digit snap
 * cancels IEEE-754 midpoint drift (e.g. 1.005 * 100 = 100.499999...) so a decimal
 * midpoint rounds like the backend `MidpointRounding.AwayFromZero`, including negatives.
 * @param {number|string} value
 * @param {number} [decimals=2]
 * @returns {number}
 */
export function roundAwayFromZero(value, decimals = 2) {
  const num = Number(value);
  if (!Number.isFinite(num) || num === 0) return 0;
  const factor = 10 ** decimals;
  const rounded = (Math.sign(num) * Math.round(Number((Math.abs(num) * factor).toPrecision(12)))) / factor;
  return rounded === 0 ? 0 : rounded;
}

/**
 * Rounds a USD monetary amount to 2 decimal places, AwayFromZero.
 * @param {number|string} amount
 * @returns {number}
 */
export function roundUsd(amount) {
  return roundAwayFromZero(amount, 2);
}

// Bs.S rounding is identical to USD rounding; alias keeps every call site untouched.
export { roundUsd as roundBs };

/**
 * Rounds a monetary amount to 4 decimal places, AwayFromZero (backend
 * `PricingCalculator.EffectiveUsdFromBsS` / `ToUSD` precision).
 * @param {number|string} amount
 * @returns {number}
 */
export function roundUsd4(amount) {
  return roundAwayFromZero(amount, 4);
}

/**
 * Rounds a quantity to 3 decimal places, AwayFromZero.
 * @param {number|string} value
 * @returns {number}
 */
export function roundQty(value) {
  return roundAwayFromZero(value, 3);
}

/**
 * Ceils a value to 2 decimal places. Scaling through 1e6 snaps binary drift at exact
 * cents (even on large Bs.S totals where a 1e-12 epsilon underflows the float ULP)
 * while genuine fractional cents still ceil up: 1.001 -> 1.01.
 * @param {number|string} value
 * @returns {number}
 */
export function ceilToTwoDecimals(value) {
  const num = Number(value);
  if (!Number.isFinite(num)) return 0;
  const rounded = Math.ceil(Math.round(num * 1e6) / 1e4) / 100;
  return rounded === 0 ? 0 : rounded;
}

/**
 * Converts a USD amount to Bs.S using ceiling rounding to 2 decimal places.
 * @param {number|string} usd
 * @param {number|string} rate
 * @returns {number}
 */
export function usdToBs(usd, rate) {
  const u = Number(usd) || 0;
  const r = Number(rate) || 0;
  return u > 0 && r > 0 ? ceilToTwoDecimals(u * r) : 0;
}

/**
 * Converts a Bs.S amount to USD with the SAME inverse as the backend
 * `PricingCalculator.EffectiveUsdFromBsS`: divide by the rate and round to 4 decimals
 * (away from zero for positive values). Single source of truth for the Web conversion.
 * @param {number|string} bs
 * @param {number|string} rate
 * @returns {number}
 */
export function bsToUsd(bs, rate) {
  const amountBs = Number(bs) || 0;
  const exchangeRate = Number(rate) || 0;
  if (exchangeRate <= 0 || amountBs <= 0) return 0;
  return roundUsd4(amountBs / exchangeRate);
}

/**
 * Resolves the suggested payment amount text based on payment method type (cash vs electronic).
 * Cash payments default to integer Bs.S, while non-cash payments default to 2 decimal places.
 * @param {number} remainingBsS
 * @param {boolean} isCash
 * @returns {string}
 */
export function resolveSuggestedPaymentAmount(remainingBsS, isCash) {
  const rem = Number(remainingBsS) || 0;
  if (rem <= 0) return '';
  return isCash ? Math.round(rem).toString() : rem.toFixed(2);
}
