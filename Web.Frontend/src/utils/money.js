/**
 * Precision-safe AwayFromZero rounding at a fixed scale. The 12-significant-digit snap
 * cancels IEEE-754 midpoint drift (e.g. 1.005 * 100 = 100.499999...) so a decimal
 * midpoint rounds like the backend `MidpointRounding.AwayFromZero`, including negatives.
 * @param {number} value
 * @param {number} factor
 * @returns {number}
 */
function roundAwayFromZero(value, factor) {
  if (value === 0) return 0;
  const rounded = (Math.sign(value) * Math.round(Number((Math.abs(value) * factor).toPrecision(12)))) / factor;
  return rounded === 0 ? 0 : rounded;
}

/**
 * Rounds a USD monetary amount to 2 decimal places, AwayFromZero.
 * @param {number|string} amount
 * @returns {number}
 */
export function roundUsd(amount) {
  const num = Number(amount);
  if (!Number.isFinite(num)) return 0;
  return roundAwayFromZero(num, 100);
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
  const num = Number(amount);
  if (!Number.isFinite(num)) return 0;
  return roundAwayFromZero(num, 10000);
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
