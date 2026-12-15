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
