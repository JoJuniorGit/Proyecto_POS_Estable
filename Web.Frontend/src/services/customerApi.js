import { api } from './api';
import { normalizeCustomerAddress } from '../utils/customer.js';

export const DEFAULT_CUSTOMERS_PAGE = 1;
export const DEFAULT_CUSTOMERS_PAGE_SIZE = 20;

export async function getCustomers(
  query = '',
  signal,
  { page = DEFAULT_CUSTOMERS_PAGE, pageSize = DEFAULT_CUSTOMERS_PAGE_SIZE } = {},
) {
  const params = new URLSearchParams();
  const trimmedQuery = typeof query === 'string' ? query.trim() : '';
  if (trimmedQuery) params.set('query', trimmedQuery);
  params.set('page', String(page));
  params.set('pageSize', String(pageSize));
  const url = `/api/sales/customers?${params.toString()}`;
  const data = await api.get(url, signal);
  if (data && Array.isArray(data.items)) {
    return data.items;
  }
  if (Array.isArray(data)) {
    return data;
  }
  return [];
}

export function normalizeCustomerPayload(customerData) {
  if (!customerData || typeof customerData !== 'object') return customerData;

  const payload = {
    ...customerData,
    // Dirección strictly optional: trimmed-or-null, absent address never fails.
    address: normalizeCustomerAddress(customerData.address),
  };
  if (typeof customerData.cedulaOrRif === 'string') {
    payload.cedulaOrRif = customerData.cedulaOrRif.trim().toUpperCase();
  }
  if (typeof customerData.name === 'string') {
    payload.name = customerData.name.trim();
  }
  if (typeof customerData.phone === 'string') {
    payload.phone = customerData.phone.trim();
  }
  return payload;
}

export async function createCustomer(customerData) {
  return await api.post('/api/sales/customers', normalizeCustomerPayload(customerData));
}

export async function updateCustomer(customerId, customerData) {
  return await api.put(`/api/sales/customers/${customerId}`, normalizeCustomerPayload(customerData));
}

export async function getDefaultCustomer() {
  return await api.get('/api/sales/customers/default');
}
