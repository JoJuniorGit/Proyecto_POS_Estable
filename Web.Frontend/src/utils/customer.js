/**
 * Normalizes the optional customer address (Dirección): trims whitespace and
 * maps empty/whitespace-only or non-string values to `null`. Free text is
 * preserved as-is (no numeric-only restriction); the 300-char limit is
 * enforced by `maxLength={300}` on the inputs.
 * @param {unknown} value
 * @returns {string | null}
 */
export function normalizeCustomerAddress(value) {
  if (typeof value !== 'string') return null;
  const trimmed = value.trim();
  return trimmed ? trimmed : null;
}

export const CUSTOMER_NAME_MIN_LENGTH = 2;
export const CUSTOMER_NAME_MAX_LENGTH = 50;
export const CUSTOMER_ADDRESS_MAX_LENGTH = 300;

export const VALID_CUSTOMER_RIF_PREFIXES = Object.freeze(['V', 'E', 'J', 'G', 'P']);
export const VALID_CUSTOMER_PHONE_PREFIXES = Object.freeze([
  '0412', '0414', '0424', '0416', '0426', '0212', '0241', '0242', '0243', '0244', '0245', '0251', '0276', '0261'
]);

// Mismas reglas que Core/DTOs/CustomerDto.cs y los validadores WPF.
const CUSTOMER_RIF_PATTERN = /^(?:[VE]-\d{7,8}|[JGP]-\d{6,9}(?:-\d)?)$/i;
const CUSTOMER_PHONE_PATTERN = /^(?:(?:0(?:212|241|242|243|244|245|251|261|276|412|414|416|424|426))-?\d{7}|\+?\d{10,15})$/;

export function isValidCustomerCedulaOrRif(value) {
  const normalized = String(value ?? '').trim().toUpperCase();
  return CUSTOMER_RIF_PATTERN.test(normalized);
}

export function isValidCustomerPhone(value) {
  const normalized = String(value ?? '').trim();
  return normalized === '' || CUSTOMER_PHONE_PATTERN.test(normalized);
}

/**
 * Valida el contacto básico con las mismas reglas que el backend. Devuelve el primer error en
 * español o null si el formulario es válido.
 * @param {{ cedulaOrRif?: unknown, name?: unknown, phone?: unknown }} contact
 * @returns {string | null}
 */
export function validateCustomerContact({ cedulaOrRif, name, phone } = {}) {
  const cedula = String(cedulaOrRif ?? '').trim();
  if (!cedula) return 'La Cédula o RIF es obligatoria.';
  if (!isValidCustomerCedulaOrRif(cedula)) {
    return 'La Cédula o RIF debe tener el formato oficial (ej. V-12345678 o J-12345678-9).';
  }

  const trimmedName = String(name ?? '').trim();
  if (!trimmedName) return 'El Nombre o Razón Social es obligatorio.';
  if (trimmedName.length < CUSTOMER_NAME_MIN_LENGTH || trimmedName.length > CUSTOMER_NAME_MAX_LENGTH) {
    return 'El Nombre o Razón Social debe tener entre 2 y 50 caracteres.';
  }

  if (phone != null && String(phone).trim() !== '' && !isValidCustomerPhone(phone)) {
    return 'El teléfono debe tener 11 dígitos y una operadora válida (ej. 0412-1234567).';
  }

  return null;
}

export const GENERIC_CUSTOMER_DOCUMENT = 'V-00000000';
export const GENERIC_CUSTOMER_NAME_PREFIXES = Object.freeze([
  'consumidor final',
  'cliente general',
]);

/**
 * Checks exact server markers for the generic / walk-in customer (`isDefault === true`,
 * `V-00000000`, or name starting strictly with "Consumidor Final" or "Cliente General").
 * Deliberately avoids substring `includes('general')` so real businesses like
 * "Comercial General C.A." (`isDefault: false`, `J-12345678`) are not misclassified.
 * @param {object | null | undefined} customer
 * @returns {boolean}
 */
export function hasGenericCustomerMarker(customer) {
  if (!customer || typeof customer !== 'object') return false;
  if (customer.isDefault === true) return true;

  const doc = String(customer.cedulaOrRif ?? customer.customerCedula ?? '')
    .trim()
    .toUpperCase();
  if (doc === GENERIC_CUSTOMER_DOCUMENT) return true;

  const name = String(customer.name ?? customer.customerName ?? '')
    .trim()
    .normalize('NFD')
    .replace(/[\u0300-\u036f]/g, '')
    .toLowerCase();
  if (!name) return false;

  return GENERIC_CUSTOMER_NAME_PREFIXES.some((prefix) => name.startsWith(prefix));
}

/**
 * True when a customer object represents an unassigned or generic/default customer.
 * @param {object | null | undefined} customer
 * @returns {boolean}
 */
export function isDefaultCustomer(customer) {
  if (!customer || typeof customer !== 'object') return true;
  const id = Number(customer.id ?? customer.customerId);
  if (!Number.isFinite(id) || id <= 0) return true;
  return hasGenericCustomerMarker(customer);
}

/**
 * True when a sale's active customer is missing or matches the generic/default customer.
 * @param {object | null | undefined} sale
 * @returns {boolean}
 */
export function isDefaultSaleCustomer(sale) {
  if (!sale || typeof sale !== 'object') return true;
  const customerId = Number(sale.customerId);
  if (!Number.isFinite(customerId) || customerId <= 0) return true;

  if (sale.customer && hasGenericCustomerMarker(sale.customer)) {
    return true;
  }

  return hasGenericCustomerMarker({
    name: sale.customerName,
    cedulaOrRif: sale.customerCedula,
  });
}
