import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'PendingOrdersPage.jsx'), 'utf-8');

describe('PendingOrdersPage — saved-order idempotency (13A / S14)', () => {
  it('1. rethrows the checkout error so the modal keeps the key and shows the error', () => {
    assert.match(source, /setError\(err\.message \|\| 'Error al procesar la operación\.'\);\s*\n\s*throw err;/);
  });

  it('2. clears the abono batch key when the checkout modal closes or is discarded', () => {
    assert.match(source, /handleCloseCheckout[\s\S]{0,220}abonoBatchKeysRef\.current\.delete\(selectedSaleForCheckout\.id\)/);
  });

  it('3. fingerprints the abono batch and rotates it when the payment payload changes', () => {
    assert.match(source, /generateIdempotencyKey\('abono-batch'\)/);
    assert.match(source, /abonoSignature/);
    assert.match(source, /batch\.signature !== abonoSignature/);
    assert.match(source, /addPaymentsBatchToHoldSale\([\s\S]{0,120}batch\.key/);
  });
});
