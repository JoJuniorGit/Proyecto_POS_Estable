/**
 * Rounds a USD monetary amount to 2 decimal places.
 * @param {number|string} amount
 * @returns {number}
 */
export function roundUsd(amount) {
  const num = Number(amount);
  if (!Number.isFinite(num)) return 0;
  return Math.round(num * 100) / 100;
}

/**
 * Rounds a Bs.S monetary amount to 2 decimal places.
 * @param {number|string} amount
 * @returns {number}
 */
export function roundBs(amount) {
  const num = Number(amount);
  if (!Number.isFinite(num)) return 0;
  return Math.round(num * 100) / 100;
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
  return u > 0 && r > 0 ? Math.ceil(u * r * 100) / 100 : 0;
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
  // Guarded to positive values above, so Math.round is AwayFromZero at 4 decimals.
  return Math.round((amountBs / exchangeRate) * 10000) / 10000;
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
