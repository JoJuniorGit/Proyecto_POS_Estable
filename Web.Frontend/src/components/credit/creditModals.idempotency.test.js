import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const read = (name) => fs.readFileSync(path.resolve(__dirname, name), 'utf-8');

const returnSource = read('CreditReturnModal.jsx');
const paymentSource = read('CreditPaymentModal.jsx');

function assertCreditModalWiring(source, label) {
  assert.match(source, /createIdempotentAttemptHolder\(\)/, `${label}: shared holder`);
  assert.match(source, /attemptHolderRef\.current\.getKey\(JSON\.stringify\(\{/, `${label}: fingerprinted key`);
  assert.match(source, /attemptHolderRef\.current\.reset\(\);\s*\n\s*onSuccess\?\.\(result\)/, `${label}: reset after 2xx`);
  assert.match(source, /if \(!isOpen\) \{\s*attemptHolderRef\.current\.reset\(\)/, `${label}: reset on close`);
  assert.match(source, /const submitLockRef = useRef\(false\)/, `${label}: sync lock`);
  assert.match(source, /if \(submitLockRef\.current\) return;\s*submitLockRef\.current = true;/, `${label}: sync lock guard`);
}

describe('CxC modals — fingerprinted attempt holders (13A / S12)', () => {
  it('1. CreditReturnModal reuses the key on network retry and rotates on edited lines', () => {
    assertCreditModalWiring(returnSource, 'CreditReturnModal');
    assert.match(returnSource, /registerCreditReturn\(row\.saleId, \{[\s\S]{0,120}\}, idempotencyKey, \{ claimToken \}\)/);
    assert.doesNotMatch(returnSource, /\}, null, \{ claimToken \}\)/);
  });

  it('2. CreditPaymentModal no longer sends null per click', () => {
    assertCreditModalWiring(paymentSource, 'CreditPaymentModal');
    assert.match(paymentSource, /registerCreditPayment\(payload, idempotencyKey, \{ claimToken \}\)/);
    assert.doesNotMatch(paymentSource, /registerCreditPayment\(payload, null,/);
  });
});
