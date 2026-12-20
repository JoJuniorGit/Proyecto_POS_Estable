export const MIN_PAYMENT_REFERENCE_LENGTH = 5;
export const PAYMENT_REFERENCE_MIN_LENGTH_MESSAGE =
  `El número de referencia debe tener al menos ${MIN_PAYMENT_REFERENCE_LENGTH} dígitos.`;
export const PAYMENT_REFERENCE_DIGITS_ONLY_MESSAGE =
  'El número de referencia debe contener solo números.';

export function normalizePaymentReference(reference) {
  return typeof reference === 'string' ? reference.trim() : '';
}

export function normalizeOptionalPaymentReference(reference) {
  const normalized = normalizePaymentReference(reference);
  return normalized.length > 0 ? normalized : null;
}

/**
 * Filtro de entrada para los campos de referencia: deja pasar solo dígitos, igual que
 * NumericInputBehavior (Kind=Integer) en el cliente WPF.
 */
export function sanitizePaymentReferenceInput(value) {
  return typeof value === 'string' ? value.replace(/[^0-9]/g, '') : '';
}

export function isDigitsOnlyPaymentReference(reference) {
  const normalized = normalizePaymentReference(reference);
  return normalized.length > 0 && /^[0-9]+$/.test(normalized);
}

export function hasMinimumPaymentReferenceLength(reference) {
  return normalizePaymentReference(reference).length >= MIN_PAYMENT_REFERENCE_LENGTH;
}

export function isPaymentReferenceRequired(method) {
  return Boolean(method?.requiresReference);
}

export function paymentReferenceRequiredMessage(method) {
  const name = typeof method?.name === 'string' ? method.name.trim() : '';
  return name
    ? `El método de pago '${name}' requiere un número de referencia.`
    : 'El método de pago seleccionado requiere un número de referencia.';
}

export function paymentReferenceMinimumLengthMessage(method) {
  const name = typeof method?.name === 'string' ? method.name.trim() : '';
  return name
    ? `El número de referencia del método '${name}' debe tener al menos ${MIN_PAYMENT_REFERENCE_LENGTH} dígitos.`
    : PAYMENT_REFERENCE_MIN_LENGTH_MESSAGE;
}

export function paymentReferenceDigitsOnlyMessage(method) {
  const name = typeof method?.name === 'string' ? method.name.trim() : '';
  return name
    ? `El número de referencia del método '${name}' debe contener solo números.`
    : PAYMENT_REFERENCE_DIGITS_ONLY_MESSAGE;
}

export function validatePaymentReference(method, reference) {
  const normalized = normalizePaymentReference(reference);
  if (normalized && !isDigitsOnlyPaymentReference(normalized)) {
    return paymentReferenceDigitsOnlyMessage(method);
  }
  if (!isPaymentReferenceRequired(method)) {
    return null;
  }
  if (!normalized) {
    return paymentReferenceRequiredMessage(method);
  }
  return hasMinimumPaymentReferenceLength(normalized)
    ? null
    : paymentReferenceMinimumLengthMessage(method);
}
