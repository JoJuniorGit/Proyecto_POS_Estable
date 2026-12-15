// Pure input sanitizers for user-editable fields (typing + paste share the same path).
// Contract: empty input stays "" so fields can be cleared; invalid characters are stripped
// FIRST and the result is sliced to maxLength AFTER stripping, so an oversized paste is
// capped on the surviving (valid) characters instead of losing trailing valid ones.

// §6 numeric caps (shared with the WPF client): quantities int <= 9 chars, fractional
// <= 12 (<= 8 integer digits + separator + 3dp); money <= 15 (<= 18 with local thousands,
// <= 12 integer digits + 2dp); rates/factors <= 12 (4-6dp); percentages <= 6 chars.
export const QUANTITY_INTEGER_MAX_LENGTH = 9;
export const QUANTITY_FRACTIONAL_MAX_LENGTH = 12;
export const MONEY_MAX_LENGTH = 15;
export const MONEY_LOCAL_THOUSANDS_MAX_LENGTH = 18;
export const RATE_MAX_LENGTH = 12;
export const PERCENTAGE_MAX_LENGTH = 6;

const toCleanString = (raw) => (raw === null || raw === undefined ? '' : String(raw));

/**
 * Digits only (0-9). Letters, `e`/`E`, `+`/`-`, spaces and separators are removed.
 * @param {unknown} raw
 * @param {{ maxLength?: number, min?: number, max?: number }} [options]
 * @returns {string}
 */
export function sanitizeIntegerInput(raw, { maxLength, min, max } = {}) {
  let digits = toCleanString(raw).replace(/\D/g, '');
  if (maxLength != null) digits = digits.slice(0, maxLength);
  if (digits === '') return '';

  if (min == null && max == null) return digits;
  let value = Number.parseInt(digits, 10);
  if (!Number.isFinite(value)) return '';
  if (min != null) value = Math.max(min, value);
  if (max != null) value = Math.min(max, value);
  return String(value);
}

/**
 * Quantity input: digits only for integer products; digits plus a single `.`/`,`
 * separator and at most `maxDecimals` (default 3) decimal digits for fractional ones.
 * No letters, `e`, `+` or `-` ever survive.
 * @param {unknown} raw
 * @param {{ allowDecimal?: boolean, maxDecimals?: number, maxLength?: number }} [options]
 * @returns {string}
 */
export function sanitizeQuantityInput(raw, { allowDecimal = false, maxDecimals = 3, maxLength } = {}) {
  const resolvedMaxLength = maxLength ?? (allowDecimal ? QUANTITY_FRACTIONAL_MAX_LENGTH : QUANTITY_INTEGER_MAX_LENGTH);
  let text = toCleanString(raw).replace(/[^\d.,]/g, '');
  if (text === '') return '';

  if (!allowDecimal) {
    return text.replace(/[.,]/g, '').slice(0, resolvedMaxLength);
  }

  const separatorIndex = text.search(/[.,]/);
  if (separatorIndex === -1) {
    return text.slice(0, resolvedMaxLength);
  }

  const separator = text[separatorIndex];
  const integerPart = text.slice(0, separatorIndex).replace(/[.,]/g, '');
  const decimalPart = text.slice(separatorIndex + 1).replace(/[.,]/g, '').slice(0, maxDecimals);
  return `${integerPart}${separator}${decimalPart}`.slice(0, resolvedMaxLength);
}

/**
 * Decimal money/rate/percentage input.
 * Strict mode (default): digits plus a single `.`/`,` separator, decimals capped at
 * `maxDecimals` (default 2). No letters, symbols, spaces, `e`/`E`, `+` or `-`.
 * Local-thousands mode (`allowLocalThousands`): preserves VE-style grouping
 * (`1.234.567,89`) so `parseAmount`/`parseCreditAmount` local semantics stay untouched
 * (`"1.500"` = 1500 local, `1.5` USD); the part after the decimal comma is still capped.
 * @param {unknown} raw
 * @param {{ maxDecimals?: number, allowLocalThousands?: boolean, maxLength?: number }} [options]
 * @returns {string}
 */
export function sanitizeDecimalInput(raw, { maxDecimals = 2, allowLocalThousands = false, maxLength } = {}) {
  const resolvedMaxLength = maxLength ?? (allowLocalThousands ? MONEY_LOCAL_THOUSANDS_MAX_LENGTH : MONEY_MAX_LENGTH);
  let text = toCleanString(raw).replace(/[^\d.,]/g, '');
  if (text === '') return '';

  if (allowLocalThousands) {
    const commaIndex = text.lastIndexOf(',');
    if (commaIndex !== -1) {
      const integerPart = text.slice(0, commaIndex).replace(/,/g, '');
      const decimalPart = text.slice(commaIndex + 1).replace(/[.,]/g, '').slice(0, maxDecimals);
      text = `${integerPart},${decimalPart}`;
    } else {
      // No decimal comma: keep dot grouping/decimals as typed (parseAmount decides meaning).
      text = text.replace(/,/g, '');
    }
    return text.slice(0, resolvedMaxLength);
  }

  const separatorIndex = text.search(/[.,]/);
  if (separatorIndex === -1) {
    return text.slice(0, resolvedMaxLength);
  }

  const separator = text[separatorIndex];
  const integerPart = text.slice(0, separatorIndex).replace(/[.,]/g, '');
  const decimalPart = text.slice(separatorIndex + 1).replace(/[.,]/g, '').slice(0, maxDecimals);
  return `${integerPart}${separator}${decimalPart}`.slice(0, resolvedMaxLength);
}

/**
 * Venezuelan Cédula/RIF: uppercase letters V/E/J/G/P, digits and hyphen only.
 * Backend ceiling is 20 chars (`CustomerDto`/`Customer.CedulaOrRif`).
 * @param {unknown} raw
 * @param {{ maxLength?: number }} [options]
 * @returns {string}
 */
export function sanitizeCedulaRifInput(raw, { maxLength = 20 } = {}) {
  return toCleanString(raw)
    .toUpperCase()
    .replace(/[^VEJGP0-9-]/g, '')
    .slice(0, maxLength);
}

/**
 * Phone: digits, `+`, `-`, spaces and parentheses only. Backend DTO ceiling is 20 chars.
 * @param {unknown} raw
 * @param {{ maxLength?: number }} [options]
 * @returns {string}
 */
export function sanitizePhoneInput(raw, { maxLength = 20 } = {}) {
  return toCleanString(raw)
    .replace(/[^0-9+\-\s()]/g, '')
    .slice(0, maxLength);
}
