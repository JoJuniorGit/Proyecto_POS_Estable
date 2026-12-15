import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { closeShift } from '../services/shiftApi.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));

describe('shiftApi.closeShift — Idempotency-Key (13A / S13)', () => {
  let originalFetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  it('1. sends the Idempotency-Key header and returns the cached Z report', async () => {
    let captured = null;
    globalThis.fetch = async (url, config) => {
      captured = { url, config };
      return {
        ok: true,
        status: 200,
        statusText: 'OK',
        headers: { get: (name) => (name.toLowerCase() === 'content-type' ? 'application/json' : null) },
        text: async () => JSON.stringify({ shiftId: 44, details: [] }),
        json: async () => ({ shiftId: 44, details: [] }),
      };
    };

    const report = await closeShift([{ paymentMethodId: 1, amount: 10 }], 0, 'shift-close-attempt-1');

    assert.strictEqual(report.shiftId, 44);
    assert.match(captured.url, /\/api\/shifts\/close$/);
    assert.strictEqual(captured.config.method, 'POST');
    assert.strictEqual(captured.config.headers['Idempotency-Key'], 'shift-close-attempt-1');
    assert.deepStrictEqual(JSON.parse(captured.config.body), {
      declaredAmounts: [{ paymentMethodId: 1, amount: 10 }],
      actualClosingBalanceUsd: 0,
    });
  });

  it('2. omits the header when no key is supplied (legacy callers keep working)', async () => {
    let captured = null;
    globalThis.fetch = async (url, config) => {
      captured = { url, config };
      return {
        ok: true,
        status: 200,
        statusText: 'OK',
        headers: { get: () => 'application/json' },
        text: async () => '{}',
        json: async () => ({}),
      };
    };

    await closeShift([], '');
    assert.strictEqual(captured.config.headers['Idempotency-Key'], undefined);
  });
});

describe('RegisterClosePage / CashDrawerCloseModal wiring (13A / S13)', () => {
  const pageSource = fs.readFileSync(path.resolve(__dirname, 'RegisterClosePage.jsx'), 'utf-8');
  const drawerSource = fs.readFileSync(
    path.resolve(__dirname, '../components/register/CashDrawerCloseModal.jsx'),
    'utf-8'
  );

  it('3. RegisterClosePage freezes and reuses a fingerprinted key, resetting on edit or 2xx', () => {
    assert.match(pageSource, /createIdempotentAttemptHolder\(\)/);
    assert.match(pageSource, /keyHolderRef\.current\.getKey\(attemptSignature\)/);
    assert.match(pageSource, /closeShift\(payloadAmounts, actualClosingBalanceUsd, idempotencyKey, nextOpeningFunds\)/);
    assert.match(pageSource, /nextOpeningFundLocal: nextOpeningFunds\.nextOpeningFundLocal/);
    assert.match(pageSource, /nextOpeningFundUsd: nextOpeningFunds\.nextOpeningFundUsd/);
    assert.match(pageSource, /handleAmountChange[\s\S]{0,160}keyHolderRef\.current\.reset\(\)/);
    assert.match(pageSource, /setZReport\(report\)[\s\S]{0,40}/);
    assert.match(pageSource, /keyHolderRef\.current\.reset\(\);\s*\n\s*setZReport\(report\)/);
  });

  it('4. RegisterClosePage only recovers on duplicate-close and validates the recovered Z', () => {
    assert.match(pageSource, /shouldRecoverClosedShift\(msg, err\.status, err\.code\)/);
    assert.match(pageSource, /isRecoveredShiftReport\(recovered, \{/);
    assert.match(pageSource, /baselineShiftId: baselineShiftIdRef\.current/);
  });

  it('5. CashDrawerCloseModal resets only on the isOpen transition, never on expectedCashBsS updates', () => {
    assert.match(drawerSource, /createIdempotentAttemptHolder\(\)/);
    assert.match(drawerSource, /isOpen && !wasOpenRef\.current/);
    assert.match(drawerSource, /\}, \[isOpen\]\);/);
    assert.match(drawerSource, /idempotencyHolderRef\.current\.getKey\(JSON\.stringify\(payload\)\)/);
    assert.doesNotMatch(drawerSource, /\}, \[isOpen, expectedCashBsS\]\);/);
    assert.match(drawerSource, /submitLockRef\.current/);
  });
});
