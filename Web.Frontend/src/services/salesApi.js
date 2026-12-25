import { api } from './api';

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
export async function addItemToSale(saleId, productId, quantity, exchangeRate, idempotencyKey = null, authorizationToken = null) {
  const key = idempotencyKey || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `add-item-${saleId}-${Date.now()}-${Math.random().toString(36).substring(2, 9)}`);
  const headers = {
    'Idempotency-Key': key,
  };
  if (authorizationToken) {
    headers['X-Authorization-Token'] = authorizationToken;
  }
  return await api.post(`/api/sales/${saleId}/items`, {
    productId,
    quantity,
    exchangeRate,
  }, { headers });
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
 * 8.254 (S4): agrega al carrito una línea cobrable de deuda CxC (total o parcial) sin tocar
 * inventario. Al completar la venta se imputa a la obligación y la venta entra al historial.
 */
export async function addReceivableLineToSale(saleId, { receivableId, amountUSD, exchangeRate }, idempotencyKey = null) {
  const key = idempotencyKey || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `add-debt-line-${saleId}-${Date.now()}-${Math.random().toString(36).substring(2, 9)}`);
  return await api.post(`/api/sales/${saleId}/receivable-lines`, {
    receivableId,
    amountUSD,
    exchangeRate,
  }, {
    headers: { 'Idempotency-Key': key },
  });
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
  const key = idempotencyKey || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `hold-${saleId}-${Date.now()}`);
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
 * Registra un abono parcial en una venta en espera.
 */
export async function addPaymentToHoldSale(saleId, paymentReq, idempotencyKey = null) {
  const key = idempotencyKey || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `pay-${saleId}-${Date.now()}`);
  return await api.post(`/api/sales/${saleId}/payments`, paymentReq, {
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
  const key = idempotencyKey || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `pay-batch-${saleId}-${Date.now()}`);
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
  return { items: Array.isArray(data) ? data : [], totalCount };
}

/**
 * Completa la venta procesando los pagos finales.
 * @param {number} saleId
 * @param {number} exchangeRate
 * @param {Array} payments - [{ paymentMethodId, amount, amountLocal, referenceNumber }]
 * @param {number} roundingAdjustment
 * @param {number} [cashierId]
 * @returns {Promise<number>} Número de factura
 */
export async function completeSale(saleId, exchangeRate, payments, roundingAdjustment = 0, cashierId = null, isPendingPickup = false, idempotencyKey = null) {
  const key = idempotencyKey || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : `web-${Date.now()}-${Math.random().toString(36).substring(2, 9)}`);
  return await api.post(`/api/sales/${saleId}/complete`, {
    exchangeRate,
    roundingAdjustment,
    cashierId,
    isPendingPickup,
    payments,
  }, {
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
