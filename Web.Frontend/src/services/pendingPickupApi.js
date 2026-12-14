import { api } from './api';

/**
 * Obtiene la lista de facturas pendientes de retiro (mercancía en custodia).
 * @returns {Promise<Array>} Lista de objetos PendingPickupDto
 */
export async function getPendingPickups() {
  return await api.get('/api/sales/pending-pickups');
}

/**
 * S1: si la respuesta llega sin las cabeceras `X-Total-Count`/`X-Not-Picked-Count`/
 * `X-Partial-Count` (mock, fixture o backend antiguo), `getWithMeta` devuelve 0 aunque haya
 * filas; se derivan de los ítems de la página visible. Con cabeceras reales manda el servidor.
 * @param {Array} items
 * @param {{totalCount: number, notPickedCount: number, partialCount: number}} meta
 */
function resolvePageCounts(items, { totalCount, notPickedCount, partialCount }) {
  const resolved = {
    totalCount: Number(totalCount) || 0,
    notPickedCount: Number(notPickedCount) || 0,
    partialCount: Number(partialCount) || 0,
  };

  if (items.length === 0) return resolved;
  if (resolved.totalCount === 0) resolved.totalCount = items.length;

  if (resolved.notPickedCount === 0 && resolved.partialCount === 0) {
    for (const pickup of items) {
      const { total, delivered } = getRowUnits(pickup);
      if (delivered > 0 && total - delivered > 0) resolved.partialCount += 1;
      else resolved.notPickedCount += 1;
    }
  }

  return resolved;
}

/** Unidades totales/entregadas de una fila; cae a las líneas cuando el agregado falta. */
function getRowUnits(pickup) {
  const items = Array.isArray(pickup?.items) ? pickup.items : [];
  let total = Number(pickup?.totalUnits) || 0;
  let delivered = Number(pickup?.deliveredUnits) || 0;
  if (total <= 0) {
    total = items.reduce((sum, item) => sum + (Number(item?.quantity) || 0), 0);
    delivered = items.reduce((sum, item) => sum + (Number(item?.deliveredQuantity) || 0), 0);
  }
  return { total, delivered };
}

/**
 * S2: server-side page of pending pickups. Search/status/sort execute on the whole
 * dataset; `totalCount` follows search + status, while the chip counts follow search
 * only (they travel as response headers from the backend).
 * @param {{limit?: number, offset?: number, search?: string, status?: string, sort?: string}} [options]
 * @returns {Promise<{items: Array, totalCount: number, notPickedCount: number, partialCount: number}>}
 */
export async function getPendingPickupsPage({
  limit = 200,
  offset = 0,
  search = '',
  status = '',
  sort = '',
} = {}) {
  const params = [`limit=${encodeURIComponent(limit)}`, `offset=${encodeURIComponent(offset)}`];
  const searchTerm = typeof search === 'string' ? search.trim() : '';
  if (searchTerm) params.push(`search=${encodeURIComponent(searchTerm)}`);

  const statusValue = typeof status === 'string' ? status.trim() : '';
  if (statusValue) params.push(`status=${encodeURIComponent(statusValue)}`);

  const sortValue = typeof sort === 'string' ? sort.trim() : '';
  if (sortValue) params.push(`sort=${encodeURIComponent(sortValue)}`);

  const { data, totalCount, notPickedCount, partialCount } = await api.getWithMeta(
    `/api/sales/pending-pickups?${params.join('&')}`
  );
  const items = Array.isArray(data) ? data : [];
  return {
    items,
    ...resolvePageCounts(items, { totalCount, notPickedCount, partialCount }),
  };
}

/**
 * Confirma la entrega física de la mercancía de un pedido en custodia.
 * @param {number} saleId - ID de la venta
 * @returns {Promise<Object>} Detalle actualizado de la venta (SaleHistoryDto)
 */
export async function confirmPickup(saleId, { claimToken = null } = {}) {
  const headers = claimToken ? { 'X-Claim-Token': claimToken } : undefined;
  return await api.post(`/api/sales/${saleId}/confirm-pickup`, null, headers ? { headers } : {});
}

/**
 * Registra las cantidades retiradas de una venta en custodia.
 * @param {number} saleId - ID de la venta
 * @param {Array<{ saleItemId: number, quantity: number }>} items - Cantidades retiradas por línea
 * @param {string|null} notes - Nota opcional del retiro
 * @param {string} idempotencyKey - Clave estable durante el intento de despacho
 * @param {{ claimToken?: string|null }} [options]
 * @returns {Promise<Object>} Comprobante de despacho en camelCase
 */
export async function deliverPartialPickup(saleId, items, notes, idempotencyKey, { claimToken = null } = {}) {
  if (typeof idempotencyKey !== 'string' || !idempotencyKey.trim()) {
    throw new TypeError('La clave de idempotencia es obligatoria.');
  }

  const headers = { 'Idempotency-Key': idempotencyKey };
  if (claimToken) {
    headers['X-Claim-Token'] = claimToken;
  }

  return await api.post(
    `/api/sales/${saleId}/deliveries`,
    { items, notes: notes || null },
    { headers }
  );
}

export async function claimPendingPickup(saleId, { action = 'Management', takeover = false, reason = null } = {}) {
  return await api.post(
    `/api/sales/pending-pickups/${saleId}/claim?force=${takeover ? 'true' : 'false'}`,
    { action, takeover, reason }
  );
}

export async function heartbeatPendingPickup(saleId, claimToken = null) {
  const headers = claimToken ? { 'X-Claim-Token': claimToken } : undefined;
  return await api.post(
    `/api/sales/pending-pickups/${saleId}/heartbeat`,
    claimToken ? { claimToken } : {},
    headers ? { headers } : {}
  );
}

export async function releasePendingPickup(saleId, { claimToken = null, force = false, reason = null } = {}) {
  const headers = claimToken ? { 'X-Claim-Token': claimToken } : undefined;
  return await api.post(
    `/api/sales/pending-pickups/${saleId}/release?force=${force ? 'true' : 'false'}`,
    { claimToken: claimToken || null, reason },
    headers ? { headers } : {}
  );
}

/**
 * Descarga con la sesión autenticada la nota PDF de un retiro específico.
 * @param {number} saleId - ID de la venta
 * @param {number} deliveryId - ID del evento de despacho
 * @returns {Promise<Blob>} Nota de despacho en PDF
 */
export async function getDeliveryNoteBlob(saleId, deliveryId) {
  return await api.getBlob(`/api/sales/${saleId}/deliveries/${deliveryId}/receipt`, {
    headers: { Accept: 'application/pdf' },
  });
}
