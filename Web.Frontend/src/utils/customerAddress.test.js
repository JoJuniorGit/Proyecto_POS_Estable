import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { normalizeCustomerAddress } from './customer.js';
import { createCustomer } from '../services/customerApi.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const readSrc = (rel) => fs.readFileSync(path.resolve(__dirname, rel), 'utf-8');

describe('Customer Address (Dirección) — optional, trimmed-or-null', () => {
  it('normalizeCustomerAddress trims and maps blank/non-string to null', () => {
    assert.strictEqual(normalizeCustomerAddress('  Urb. El Centro, Calle 5  '), 'Urb. El Centro, Calle 5');
    assert.strictEqual(normalizeCustomerAddress('   '), null);
    assert.strictEqual(normalizeCustomerAddress(''), null);
    assert.strictEqual(normalizeCustomerAddress(null), null);
    assert.strictEqual(normalizeCustomerAddress(undefined), null);
    assert.strictEqual(normalizeCustomerAddress(123), null);
    // Free text: no numeric-only restriction
    assert.strictEqual(normalizeCustomerAddress('Casa #12-A ° 3/4'), 'Casa #12-A ° 3/4');
  });

  describe('createCustomer payload', () => {
    let originalFetch;
    let calls;

    beforeEach(() => {
      originalFetch = globalThis.fetch;
      calls = [];
      globalThis.fetch = async (url, config) => {
        calls.push({ url, body: config.body ? JSON.parse(config.body) : null });
        return {
          ok: true,
          status: 201,
          statusText: 'Created',
          headers: { get: (name) => (name.toLowerCase() === 'content-type' ? 'application/json' : null) },
          json: async () => ({ id: 7 }),
          text: async () => JSON.stringify({ id: 7 }),
        };
      };
    });

    afterEach(() => {
      globalThis.fetch = originalFetch;
    });

    it('includes trimmed address when provided', async () => {
      await createCustomer({ cedulaOrRif: 'V-12345678', name: 'Ana', address: '  Calle 5 #12  ' });
      assert.strictEqual(calls[0].body.address, 'Calle 5 #12');
    });

    it('sends null when address is blank, whitespace-only, or omitted (never blocks)', async () => {
      await createCustomer({ cedulaOrRif: 'V-12345678', name: 'Ana', address: '   ' });
      await createCustomer({ cedulaOrRif: 'V-12345678', name: 'Ana', address: '' });
      await createCustomer({ cedulaOrRif: 'V-12345678', name: 'Ana' });
      await createCustomer({ cedulaOrRif: 'V-12345678', name: 'Ana', address: null });
      assert.deepStrictEqual(calls.map((c) => c.body.address), [null, null, null, null]);
    });
  });

  it('CustomerModal: optional Dirección field, placeholder, maxLength 300, trimmed-or-null payload', () => {
    const source = readSrc('../components/pos/CustomerModal.jsx');
    assert.match(source, /Direcci[oó]n \(opcional\)/);
    assert.match(source, /placeholder="Ej\. Urb\. El Centro, Calle 5, Casa #12 \(opcional\)"/);
    assert.match(source, /name="address"[^>]*maxLength=\{300\}/s);
    assert.match(source, /address:\s*normalizeCustomerAddress\(address\)/);
    assert.doesNotMatch(source, /id="customer-address-input"[^>]*required/);
  });

  it('quick-create forms: compact optional Dirección input maxLength 300 + trimmed-or-null payload', () => {
    const selector = readSrc('../components/checkout/CustomerSelectorCard.jsx');
    assert.match(selector, /placeholder="Direcci[oó]n \(opcional\)"[^>]*maxLength=\{300\}/s);
    assert.match(selector, /address:\s*normalizeCustomerAddress\(newCustomer\.address\)/);

    const hold = readSrc('../components/pos/HoldSaleModal.jsx');
    assert.match(hold, /placeholder="Direcci[oó]n \(opcional\)"[^>]*maxLength=\{300\}/s);
    assert.match(hold, /address:\s*normalizeCustomerAddress\(newCustomer\.address\)/);
  });

  it('read-only display renders address only when truthy', () => {
    const selector = readSrc('../components/checkout/CustomerSelectorCard.jsx');
    assert.match(selector, /\{[^}]*\.address\s*&&/s);

    const credit = readSrc('../components/credit/CreditProfilePanel.jsx');
    assert.match(credit, /\{[^}]*\.address\s*&&/s);

    const desktop = readSrc('../components/pending/PendingOrderDesktopRow.jsx');
    assert.match(desktop, /customer\?\.address\s*&&/s);

    const mobile = readSrc('../components/pending/PendingOrderMobileCard.jsx');
    assert.match(mobile, /customer\?\.address\s*&&/s);
  });
});
