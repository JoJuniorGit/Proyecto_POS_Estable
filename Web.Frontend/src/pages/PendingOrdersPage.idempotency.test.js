import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  resolvePendingAbonoAttempt,
  isConfirmedPendingAbonoRejection,
} from './PendingOrdersPage.jsx';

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

describe('PendingOrdersPage — frozen partial abono attempt (S3 / #3)', () => {
  const paymentList = [
    { paymentMethodId: 1, amount: 20, amountBsS: 0, referenceNumber: 'REF-USD-1' },
    { paymentMethodId: 3, amount: 0, amountBsS: 730, referenceNumber: null },
  ];

  it('1. reuses the same Idempotency-Key and original payload snapshot after timeout + BCV rate tick', () => {
    const first = resolvePendingAbonoAttempt(undefined, {
      saleId: 77,
      paymentList,
      exchangeRate: 36.5,
    });

    assert.match(first.key, /^abono-batch-/);
    assert.ok(first.payloadSnapshot.every((payment) => payment.exchangeRate === 36.5));

    // Network/timeout keeps the frozen attempt; the live rate ticks before the retry.
    const retry = resolvePendingAbonoAttempt(first, {
      saleId: 77,
      paymentList,
      exchangeRate: 41.2,
    });

    assert.strictEqual(retry.key, first.key);
    assert.strictEqual(retry.payloadSnapshot, first.payloadSnapshot);
    assert.strictEqual(retry.payloadSnapshot[0].amountUSD, 20);
    assert.strictEqual(retry.payloadSnapshot[1].amountBsS, 730);
    assert.ok(retry.payloadSnapshot.every((payment) => payment.exchangeRate === 36.5));
    assert.match(
      source,
      /addPaymentsBatchToHoldSale\(\s*targetSaleId,\s*batch\.payloadSnapshot,\s*batch\.key\s*\)/
    );
  });

  it('2. rotates the frozen attempt when the cashier edits payment amount or method', () => {
    const first = resolvePendingAbonoAttempt(undefined, {
      saleId: 77,
      paymentList,
      exchangeRate: 36.5,
    });

    const changedAmount = resolvePendingAbonoAttempt(first, {
      saleId: 77,
      paymentList: [{ ...paymentList[0], amount: 25 }, paymentList[1]],
      exchangeRate: 41.2,
    });
    assert.notStrictEqual(changedAmount.key, first.key);
    assert.strictEqual(changedAmount.payloadSnapshot[0].amountUSD, 25);
    assert.strictEqual(changedAmount.payloadSnapshot[0].exchangeRate, 41.2);

    const changedMethod = resolvePendingAbonoAttempt(changedAmount, {
      saleId: 77,
      paymentList: [{ ...paymentList[0], paymentMethodId: 2 }, paymentList[1]],
      exchangeRate: 41.2,
    });
    assert.notStrictEqual(changedMethod.key, changedAmount.key);
    assert.strictEqual(changedMethod.payloadSnapshot[0].paymentMethodId, 2);
  });

  it('3. resets cleanly after 2xx confirmation or confirmed 4xx rejection, preserving transient failures', () => {
    const first = resolvePendingAbonoAttempt(undefined, {
      saleId: 77,
      paymentList,
      exchangeRate: 36.5,
    });

    const afterSuccess = resolvePendingAbonoAttempt(undefined, {
      saleId: 77,
      paymentList,
      exchangeRate: 36.5,
    });
    assert.notStrictEqual(afterSuccess.key, first.key);

    assert.strictEqual(isConfirmedPendingAbonoRejection({ status: 400 }), true);
    assert.strictEqual(isConfirmedPendingAbonoRejection({ status: 422 }), true);
    assert.strictEqual(isConfirmedPendingAbonoRejection({ status: 0, isNetworkError: true }), false);
    assert.strictEqual(isConfirmedPendingAbonoRejection({ status: 503 }), false);
    assert.strictEqual(
      isConfirmedPendingAbonoRejection(Object.assign(new Error('timeout'), { name: 'TimeoutError' })),
      false
    );

    assert.match(
      source,
      /if \(isConfirmedPendingAbonoRejection\(err\)\) \{\s*abonoBatchKeysRef\.current\.delete\(targetSaleId\);\s*\}/
    );
    assert.match(
      source,
      /throw err;\s*\}\s*abonoBatchKeysRef\.current\.delete\(targetSaleId\);/
    );
  });
});
