// Free-text payment method support for the fee-rules card. The atomic method+commission payload
// reuses the builder used by "Métodos de Pago Aceptados" so both screens send the same
// POST /api/PaymentMethods contract: no new backend fields and no duplicate matching rules.
import { buildPaymentMethodCommission } from '../../pages/SettingsPaymentMethods';

export const PAYMENT_METHOD_NAME_MIN_LENGTH = 2;
export const PAYMENT_METHOD_NAME_MAX_LENGTH = 80;

/** Trim and collapse inner whitespace; the backend unique index compares LOWER(TRIM(Name)). */
export function normalizePaymentMethodName(value) {
  return String(value ?? '').trim().replace(/\s+/g, ' ');
}

export function validatePaymentMethodName(value) {
  const length = normalizePaymentMethodName(value).length;
  if (length < PAYMENT_METHOD_NAME_MIN_LENGTH || length > PAYMENT_METHOD_NAME_MAX_LENGTH) {
    return `El nombre del método de pago debe tener entre ${PAYMENT_METHOD_NAME_MIN_LENGTH} y ${PAYMENT_METHOD_NAME_MAX_LENGTH} caracteres.`;
  }
  return null;
}

/** Case-insensitive match against the configured methods (deleted rows are ignored). */
export function resolvePaymentMethodByName(name, methods = []) {
  const normalized = normalizePaymentMethodName(name).toLowerCase();
  if (!normalized) return null;

  return (Array.isArray(methods) ? methods : []).find((method) => (
    method
    && !method.isDeleted
    && normalizePaymentMethodName(method.name).toLowerCase() === normalized
  )) ?? null;
}

/** Suggestions: configured digital methods first, then names already used by fee rules. */
export function buildPaymentMethodSuggestions(methods = [], rules = []) {
  const seen = new Set();
  const suggestions = [];

  const push = (value) => {
    const name = normalizePaymentMethodName(value);
    if (!name) return;
    const key = name.toLowerCase();
    if (seen.has(key)) return;
    seen.add(key);
    suggestions.push(name);
  };

  for (const method of Array.isArray(methods) ? methods : []) {
    if (method && !method.isDeleted && !method.isCash) push(method.name);
  }
  for (const rule of Array.isArray(rules) ? rules : []) {
    if (rule) push(rule.paymentMethodName);
  }

  return suggestions;
}

/**
 * Payload for the atomic POST /api/PaymentMethods. The commission block reuses the existing
 * builder and adds the vigencia already supported by PaymentMethodCommissionDto.
 */
export function buildNewPaymentMethodPayload({
  name,
  feeType,
  percentage,
  fixedAmount,
  currencyCode,
  effectiveFrom,
  effectiveTo,
  isActive = true,
  displayOrder = 0,
} = {}) {
  const { commission } = buildPaymentMethodCommission({
    isCash: false,
    feeType,
    percentage,
    fixedAmount,
    currencyCode,
  });

  if (!commission) {
    throw new Error('La comisión debe ser mayor que cero para crear el método de pago.');
  }

  return {
    name: normalizePaymentMethodName(name),
    isActive: true,
    isCash: false,
    requiresReference: false,
    currency: String(currencyCode ?? '').trim() || undefined,
    displayOrder,
    commission: {
      ...commission,
      effectiveFromUtc: `${String(effectiveFrom).trim()}T00:00:00.000Z`,
      effectiveToUtc: String(effectiveTo ?? '').trim()
        ? `${String(effectiveTo).trim()}T00:00:00.000Z`
        : null,
      isActive: isActive !== false,
    },
  };
}
