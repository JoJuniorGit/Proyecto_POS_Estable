import { api } from './api';

const HISTORY_PAGE_SIZE = 100;
const HISTORY_MAX_PAGES = 200;

/**
 * Obtiene una página del historial de ventas.
 * @param {number} page
 * @param {number} pageSize
 * @param {string} [startDate]
 * @param {string} [endDate]
 */
export async function getSalesHistory(page = 1, pageSize = 20, startDate, endDate, search, signal) {
  let query = `/api/sales/history?page=${page}&pageSize=${pageSize}`;
  if (startDate) query += `&startDate=${encodeURIComponent(startDate)}`;
  if (endDate) query += `&endDate=${encodeURIComponent(endDate)}`;
  if (search) query += `&search=${encodeURIComponent(search)}`;
  return await api.get(query, signal);
}

/**
 * Carga todas las ventas del filtro recorriendo las páginas del endpoint. El historial se
 * presenta sin paginación (solo scroll), así que el cliente reúne el resultado completo.
 * @param {string} [startDate]
 * @param {string} [endDate]
 * @param {string} [search]
 */
export async function getAllSalesHistory(startDate, endDate, search, signal) {
  const all = [];
  let total = 0;
  for (let page = 1; page <= HISTORY_MAX_PAGES; page++) {
    const data = await getSalesHistory(page, HISTORY_PAGE_SIZE, startDate, endDate, search, signal);
    const items = data?.items || data?.Items || (Array.isArray(data) ? data : []);
    total = data?.totalCount ?? data?.TotalCount ?? (all.length + items.length);
    all.push(...items);
    const hasMore = data?.hasMore ?? data?.HasMore;
    if (items.length === 0 || all.length >= total || hasMore === false) break;
  }
  return { items: all, totalCount: total || all.length };
}

/**
 * Obtiene el detalle completo de una venta pasada.
 * @param {number} saleId
 */
export async function getSaleHistoryDetail(saleId) {
  return await api.get(`/api/sales/${saleId}/history-detail`);
}
