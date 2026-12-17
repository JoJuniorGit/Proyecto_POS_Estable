import { api } from './api';
import { generateIdempotencyKey } from '../utils/idempotency.js';

/**
 * Inicia una nueva venta pendiente en el backend.
 * @param {number} [cashierId]
 * @returns {Promise<SaleDto>}
 */
export async function startSale(cashierId) {
  const url = cashierId ? `/api/sales/start?cashierId=${cashierId}` : '/api/sales/start';
  return await api.post(url);
}

/**
 * Obtiene el estado actual de una venta.
 * @param {number} saleId
 */
export async function getSale(saleId) {
  return await api.get(`/api/sales/${saleId}`);
}

/**
 * Agrega un producto a la venta.
 * 8.149 (SRE-02): el backend exige Idempotency-Key; api.js reutiliza la MISMA clave en su
 * reintento interno de POSTs con clave, de modo que un microcorte no duplica el item.
 * 8.150 (T7/S3): authorizationToken opcional viaja en X-Authorization-Token para reanudar
 * una accion protegida ya autorizada, sin alterar el contrato previo.
 * @param {number} saleId
 * @param {number} productId
 * @param {number} quantity
 * @param {number} exchangeRate
 * @param {string} [idempotencyKey]
 * @param {string} [authorizationToken]
 */
export async function addItemToSale(
  saleId,
  productId,
  quantity,
  exchangeRate,
  idempotencyKey = null,
  authorizationToken = null,
  customPrices = null,
) {
  const key = idempotencyKey || generateIdempotencyKey('sale-item');
  const headers = {
    'Idempotency-Key': key,
  };
  if (authorizationToken) {
    headers['X-Authorization-Token'] = authorizationToken;
  }
  const payload = {
    productId,
    quantity,
    exchangeRate,
  };
  if (customPrices?.customUnitPriceUsd != null) {
    payload.customUnitPriceUsd = customPrices.customUnitPriceUsd;
  }
  if (customPrices?.customUnitPriceLocal != null) {
    payload.customUnitPriceLocal = customPrices.customUnitPriceLocal;
  }
  return await api.post(`/api/sales/${saleId}/items`, payload, { headers });
}

/**
 * Actualiza la cantidad de un ítem en la venta.
 * @param {number} saleId
 * @param {number} itemId
 * @param {number} quantity
 * @param {number} exchangeRate
 */
export async function updateItemQuantity(saleId, itemId, quantity, exchangeRate) {
  return await api.put(`/api/sales/${saleId}/items/${itemId}`, {
    quantity,
    exchangeRate,
  });
}

/**
 * Elimina un ítem de la venta.
 * @param {number} saleId
 * @param {number} itemId
 * @param {number} exchangeRate
 */
export async function removeItemFromSale(saleId, itemId, exchangeRate) {
  return await api.delete(`/api/sales/${saleId}/items/${itemId}?exchangeRate=${exchangeRate}`);
}

/**
 * Actualiza la lista de precios de la venta ("Retail" o "Wholesale").
 * @param {number} saleId
 * @param {string} priceListType
 */
export async function updatePriceList(saleId, priceListType) {
  return await api.put(`/api/sales/${saleId}/price-list`, { priceListType });
}

/**
 * Recalcula la venta con una nueva tasa de cambio.
 * @param {number} saleId
 * @param {number} exchangeRate
 */
export async function updateSaleExchangeRate(saleId, exchangeRate) {
  return await api.put(`/api/sales/${saleId}/exchange-rate?exchangeRate=${exchangeRate}`);
}

/**
 * Pone una venta en espera asignando un cliente y opcionalmente un abono inicial.
 */
export async function holdSale(saleId, requestData, exchangeRate = 0, initialPayment = null, idempotencyKey = null) {
  const key = idempotencyKey || generateIdempotencyKey('hold');
  const payload = typeof requestData === 'object' && requestData !== null
    ? requestData
    : {
        customerId: requestData,
        exchangeRate,
        initialPayment,
      };
  return await api.post(`/api/sales/${saleId}/hold`, payload, {
    headers: {
      'Idempotency-Key': key,
    },
  });
}

/**
 * 8.29-A05: aplica varios abonos a una venta en espera de forma ATÓMICA (todo o nada)
 * en UNA sola transacción, con un ÚNICO Idempotency-Key para el lote completo.
 * Si un reintento alcanza al servidor, un replay no duplica NINGÚN abono del lote.
 * @param {number} saleId
 * @param {Array} paymentRequests - [{ paymentMethodId, amountBsS, exchangeRate, referenceNumber }]
 * @param {string} [idempotencyKey]
 */
export async function addPaymentsBatchToHoldSale(saleId, paymentRequests, idempotencyKey = null) {
  const key = idempotencyKey || generateIdempotencyKey('hold-pay-batch');
  return await api.post(`/api/sales/${saleId}/payments/batch`, paymentRequests, {
    headers: {
      'Idempotency-Key': key,
    },
  });
}

/**
 * Obtiene la previsualización canónica de cobro, redondeo y vuelto calculada por el backend.
 */
export async function getCheckoutPreview(saleId, exchangeRate, payments) {
  return await api.post(`/api/sales/${saleId}/checkout-preview`, {
    exchangeRate,
    payments,
  });
}

/**
 * S1: server-side page of OnHold sales. The backend filters by sale id, customer
 * name and customer cedula/RIF before counting, so `totalCount` matches the whole
 * search-filtered dataset instead of the current page.
 * @param {{limit?: number, offset?: number, search?: string}} [options]
 * @returns {Promise<{items: Array, totalCount: number}>}
 */
export async function getPendingSalesPage({ limit = 200, offset = 0, search = '' } = {}) {
  const params = [`limit=${encodeURIComponent(limit)}`, `offset=${encodeURIComponent(offset)}`];
  const searchTerm = typeof search === 'string' ? search.trim() : '';
  if (searchTerm) {
    params.push(`search=${encodeURIComponent(searchTerm)}`);
  }

  const { data, totalCount } = await api.getWithMeta(`/api/sales/pending?${params.join('&')}`);
  const items = Array.isArray(data) ? data : [];
  // Algunos hosts/proxies no exponen X-Total-Count. Nunca se reporta 0 con filas visibles:
  // el mínimo comprobable es el final de la página solicitada.
  const fallbackTotal = items.length > 0 ? (Number(offset) || 0) + items.length : 0;
  return { items, totalCount: totalCount > 0 ? totalCount : fallbackTotal };
}

/**
 * Completa la venta procesando los pagos finales.
 * @param {number} saleId
 * @param {number} exchangeRate
 * @param {Array} payments - [{ paymentMethodId, amount, amountLocal, referenceNumber }]
 * @param {number} roundingAdjustment
 * @param {number} [cashierId]
 * @param {boolean} [isPendingPickup]
 * @param {string} [idempotencyKey]
 * @param {Array<{paymentMethodId: number, amount: number, referenceNumber?: string}>} [changeLegs]
 *   Multi-leg change delivery; `amount` is expressed in each method's native currency.
 * @returns {Promise<number>} Número de factura
 */
export async function completeSale(
  saleId,
  exchangeRate,
  payments,
  roundingAdjustment = 0,
  cashierId = null,
  isPendingPickup = false,
  idempotencyKey = null,
  changeLegs = null
) {
  const key = idempotencyKey || generateIdempotencyKey('sale-complete');
  const payload = {
    exchangeRate,
    roundingAdjustment,
    cashierId,
    isPendingPickup,
    payments,
    ...(Array.isArray(changeLegs) && changeLegs.length > 0 ? { changeLegs } : {}),
  };
  return await api.post(`/api/sales/${saleId}/complete`, payload, {
    headers: {
      'Idempotency-Key': key,
    },
  });
}

/**
 * Actualiza el cliente asociado a una venta.
 * @param {number} saleId
 * @param {number} customerId
 */
export async function updateSaleCustomer(saleId, customerId) {
  return await api.put(`/api/sales/${saleId}/customer`, {
    customerId
  });
}

/**
 * Actualiza la lista de productos de una venta en espera (OnHold).
 * @param {number} saleId
 * @param {Array} items - [{ productId, quantity, unitPrice }]
 */
export async function updateSaleItems(saleId, items) {
  return await api.put(`/api/sales/${saleId}/items`, {
    items
  });
}

/**
 * Anula / elimina una venta en espera.
 * @param {number} saleId
 */
export async function cancelSale(saleId) {
  return await api.post(`/api/sales/${saleId}/cancel`);
}

export async function claimSale(saleId, action) {
  return await api.post(`/api/sales/${saleId}/claim`, { action });
}

export async function releaseSale(saleId, force = false) {
  return await api.post(`/api/sales/${saleId}/release?force=${force ? 'true' : 'false'}`);
}
