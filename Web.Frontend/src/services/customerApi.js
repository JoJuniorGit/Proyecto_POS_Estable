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
