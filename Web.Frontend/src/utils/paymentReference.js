export const MIN_PAYMENT_REFERENCE_LENGTH = 5;
export const PAYMENT_REFERENCE_MIN_LENGTH_MESSAGE =
  `El número de referencia debe tener al menos ${MIN_PAYMENT_REFERENCE_LENGTH} dígitos.`;

export function normalizePaymentReference(reference) {
  return typeof reference === 'string' ? reference.trim() : '';
}

export function normalizeOptionalPaymentReference(reference) {
  const normalized = normalizePaymentReference(reference);
  return normalized.length > 0 ? normalized : null;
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

export function validatePaymentReference(method, reference) {
  if (!isPaymentReferenceRequired(method)) {
    return null;
  }
  const normalized = normalizePaymentReference(reference);
  if (!normalized) {
    return paymentReferenceRequiredMessage(method);
  }
  return hasMinimumPaymentReferenceLength(normalized)
    ? null
    : paymentReferenceMinimumLengthMessage(method);
}
