import { api } from './api';

/**
 * Obtiene el historial de ventas paginado.
 * @param {number} page
 * @param {number} pageSize
 * @param {string} [startDate]
 * @param {string} [endDate]
 */
/**
 * Construye la ruta del historial con los filtros vigentes. `all`/vacío se omite para conservar
 * la URL legada; el resto se resuelve en el servidor junto con búsqueda y fechas.
 */
export function buildSalesHistoryQuery(page = 1, pageSize = 20, startDate, endDate, search, saleCondition) {
  let query = `/api/sales/history?page=${page}&pageSize=${pageSize}`;
  if (startDate) query += `&startDate=${encodeURIComponent(startDate)}`;
  if (endDate) query += `&endDate=${encodeURIComponent(endDate)}`;
  if (search) query += `&search=${encodeURIComponent(search)}`;
  if (saleCondition && saleCondition !== 'all') {
    query += `&saleCondition=${encodeURIComponent(saleCondition)}`;
  }
  return query;
}

export async function getSalesHistory(page = 1, pageSize = 20, startDate, endDate, search, signal, saleCondition) {
  return await api.get(buildSalesHistoryQuery(page, pageSize, startDate, endDate, search, saleCondition), signal);
}

/**
 * Obtiene el detalle completo de una venta pasada.
 * @param {number} saleId
 */
export async function getSaleHistoryDetail(saleId) {
  return await api.get(`/api/sales/${saleId}/history-detail`);
}
