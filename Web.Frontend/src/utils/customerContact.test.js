import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import {
  isValidCustomerCedulaOrRif,
  isValidCustomerPhone,
  validateCustomerContact,
} from './customer.js';
import { updateCustomer } from '../services/customerApi.js';
import { apiFetch } from '../services/api.js';

describe('Customer contact validation and API parity', () => {
  it('1. accepts the same RIF formats as Backend/WPF and rejects invalid ones', () => {
    for (const rif of ['J-53165465', 'J-12345678-9', 'G-1234567', 'P-1234567', 'V-12345678', 'E-1234567']) {
      assert.strictEqual(isValidCustomerCedulaOrRif(rif), true, `${rif} debe ser válido`);
    }
    for (const rif of ['', 'XYZ-123', 'V-123456', 'J-12', 'V-ABCDEFGH']) {
      assert.strictEqual(isValidCustomerCedulaOrRif(rif), false, `${rif} debe ser inválido`);
    }
  });

  it('2. accepts formatted and unformatted Venezuelan phones, including optional empty', () => {
    for (const phone of ['0426-8888888', '04268888888', '0212-1234567', '+584121234567', '', '   ']) {
      assert.strictEqual(isValidCustomerPhone(phone), true, `${phone} debe ser válido`);
    }
    for (const phone of ['no-es-telefono', '0412-12345', '9999-1234567']) {
      assert.strictEqual(isValidCustomerPhone(phone), false, `${phone} debe ser inválido`);
    }
  });

  it('3. validates name 2..50 with punctuation and reports Spanish errors', () => {
    const name50 = `${'Comercial Los Andes, C.A. & Hnos - '.padEnd(50, 'X')}`.slice(0, 50);
    assert.strictEqual(validateCustomerContact({
      cedulaOrRif: 'J-53165465',
      name: name50,
      phone: '0426-8888888',
    }), null);
    assert.match(validateCustomerContact({ cedulaOrRif: '', name: 'Ana', phone: '' }), /Cédula o RIF/);
    assert.match(validateCustomerContact({ cedulaOrRif: 'XYZ-123', name: 'Ana', phone: '' }), /formato oficial/);
    assert.match(validateCustomerContact({ cedulaOrRif: 'V-12345678', name: 'A', phone: '' }), /entre 2 y 50/);
    assert.match(validateCustomerContact({ cedulaOrRif: 'V-12345678', name: 'N'.repeat(51), phone: '' }), /entre 2 y 50/);
    assert.match(validateCustomerContact({ cedulaOrRif: 'V-12345678', name: 'Ana', phone: '123' }), /teléfono/);
  });

  describe('customerApi payload normalization', () => {
    let originalFetch;
    let calls;

    beforeEach(() => {
      originalFetch = globalThis.fetch;
      calls = [];
      globalThis.fetch = async (url, config) => {
        calls.push({ url, config, body: config.body ? JSON.parse(config.body) : null });
        return {
          ok: true,
          status: 200,
          statusText: 'OK',
          headers: { get: (name) => (name.toLowerCase() === 'content-type' ? 'application/json' : null) },
          json: async () => ({ id: 7 }),
          text: async () => JSON.stringify({ id: 7 }),
        };
      };
    });

    afterEach(() => {
      globalThis.fetch = originalFetch;
    });

    it('4. updateCustomer PUTs trimmed/uppercased fields and null for blank address', async () => {
      await updateCustomer(7, {
        cedulaOrRif: ' j-53165465 ',
        name: '  Comercial Los Andes, C.A. & Hnos - Test  ',
        phone: ' 0426-8888888 ',
        address: '   ',
        isActive: false,
      });

      assert.strictEqual(calls.length, 1);
      assert.match(calls[0].url, /\/api\/sales\/customers\/7$/);
      assert.strictEqual(calls[0].config.method, 'PUT');
      assert.deepStrictEqual(calls[0].body, {
        cedulaOrRif: 'J-53165465',
        name: 'Comercial Los Andes, C.A. & Hnos - Test',
        phone: '0426-8888888',
        address: null,
        isActive: false,
      });
    });

    it('5. apiFetch surfaces ValidationProblemDetails field errors over generic message/title', async () => {
      globalThis.fetch = async () => ({
        ok: false,
        status: 400,
        statusText: 'Bad Request',
        headers: { get: (name) => (name.toLowerCase() === 'content-type' ? 'application/json' : null) },
        text: async () => JSON.stringify({
          type: 'https://tools.ietf.org/html/rfc9110#section-15.5.1',
          title: 'One or more validation errors occurred.',
          status: 400,
          message: 'Validación fallida en los datos enviados.',
          errors: {
            Phone: ['Formato de teléfono inválido. Use 11 dígitos, por ejemplo 0412-1234567.'],
          },
        }),
        json: async () => ({}),
      });

      await assert.rejects(
        () => apiFetch('/api/sales/customers/7', { method: 'PUT', body: '{}' }),
        (err) => {
          assert.strictEqual(err.status, 400);
          assert.strictEqual(
            err.message,
            'Formato de teléfono inválido. Use 11 dígitos, por ejemplo 0412-1234567.'
          );
          return true;
        }
      );
    });
  });
});
