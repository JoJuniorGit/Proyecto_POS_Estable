import { api } from './api';
import { normalizeCustomerAddress } from '../utils/customer.js';

export async function getCustomers(query = '', signal) {
  const url = query ? `/api/sales/customers?query=${encodeURIComponent(query)}` : '/api/sales/customers';
  const data = await api.get(url, signal);
  if (data && Array.isArray(data.items)) {
    return data.items;
  }
  if (Array.isArray(data)) {
    return data;
  }
  return [];
}

export async function createCustomer(customerData) {
  // Dirección strictly optional: trimmed-or-null, absent address never fails.
  const payload = customerData && typeof customerData === 'object'
    ? { ...customerData, address: normalizeCustomerAddress(customerData.address) }
    : customerData;
  return await api.post('/api/sales/customers', payload);
}

export async function getDefaultCustomer() {
  return await api.get('/api/sales/customers/default');
}
