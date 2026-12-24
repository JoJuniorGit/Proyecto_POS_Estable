import { api } from './api';

/**
 * Auditoría de ventas por medio de pago (Admin/Manager). Sin `closureId`, el backend
 * selecciona la última caja cerrada y devuelve las tres listas completas (sin paginación).
 * @param {number|null} [closureId]
 * @param {AbortSignal} [signal]
 */
export async function getSalesAudit(closureId = null, signal) {
  const query = closureId !== null && closureId !== undefined && closureId !== ''
    ? `?closureId=${encodeURIComponent(closureId)}`
    : '';
  return await api.get(`/api/audit/sales${query}`, signal);
}
