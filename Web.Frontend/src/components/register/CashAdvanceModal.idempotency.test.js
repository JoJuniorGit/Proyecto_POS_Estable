import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { ApiError } from '../../services/api.js';
import { processCashAdvance } from '../../services/cashDrawerApi.js';
import { createIdempotentAttemptHolder } from '../../utils/idempotency.js';
import {
  buildCashAdvanceSignature,
  submitCashAdvanceAttempt,
} from './CashAdvanceModal.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const modalSource = fs.readFileSync(path.resolve(__dirname, 'CashAdvanceModal.jsx'), 'utf-8');

function makeSequencedHolder(prefix = 'cash-adv') {
  let seq = 0;
  return createIdempotentAttemptHolder(() => {
    seq += 1;
    return `${prefix}-${seq}`;
  });
}

describe('CashAdvanceModal — idempotency key & submitLockRef (#2)', () => {
  let originalFetch;

  beforeEach(() => {
    originalFetch = global.fetch;
  });

  afterEach(() => {
    global.fetch = originalFetch;
  });

  it('1. wires createIdempotentAttemptHolder, submitLockRef, and reset on close', () => {
    assert.match(modalSource, /createIdempotentAttemptHolder\(/);
    assert.match(modalSource, /const submitLockRef = useRef\(false\)/);
    assert.match(modalSource, /if \(submitLockRef\.current \|\| loading \|\| successInfo\) return;\s*\n\s*submitLockRef\.current = true;/);
    assert.match(modalSource, /if \(!isOpen\) \{\s*\n\s*attemptHolderRef\.current\.reset\(\)/);
    assert.match(modalSource, /const handleClose = \(\) => \{\s*\n\s*attemptHolderRef\.current\.reset\(\)/);
    assert.match(modalSource, /submitCashAdvanceAttempt\(/);
  });

  it('2. reuses exact Idempotency-Key across timeout/network (status 0) and 5xx, resets on 4xx and 2xx', async () => {
    const holder = makeSequencedHolder('cash-adv');
    const seenKeys = [];
    const payload = {
      sessionId: 7,
      requestedAmountLocal: 100,
      paymentMethodId: 3,
      paymentMethodName: 'Pago Móvil',
      isTransfer: true,
      exchangeRate: 40,
      cashierId: 2,
      userName: 'Cajero',
      dispensedCashPaymentMethodId: 11,
      dispensedAmount: 100,
      receivedPaymentMethodId: 3,
    };
    const signatureParams = {
      dispensedCurrencyCode: 'USD',
      receiverCurrencyCode: 'VES',
    };

    // Network/timeout (status 0) -> preserves key
    await assert.rejects(
      () => submitCashAdvanceAttempt({
        holder,
        payload,
        signatureParams,
        submitFn: async (_p, opts) => {
          seenKeys.push(opts.idempotencyKey);
          const timeoutErr = new ApiError('Conexión interrumpida', 0, null);
          timeoutErr.name = 'TimeoutError';
          throw timeoutErr;
        },
      }),
      { status: 0 }
    );
    assert.strictEqual(holder.hasPendingKey(), true);

    // Raw network throw (missing status) -> preserves key
    await assert.rejects(
      () => submitCashAdvanceAttempt({
        holder,
        payload,
        signatureParams,
        submitFn: async (_p, opts) => {
          seenKeys.push(opts.idempotencyKey);
          throw new Error('Failed to fetch');
        },
      })
    );
    assert.strictEqual(holder.hasPendingKey(), true);

    // 5xx error -> preserves key
    await assert.rejects(
      () => submitCashAdvanceAttempt({
        holder,
        payload,
        signatureParams,
        submitFn: async (_p, opts) => {
          seenKeys.push(opts.idempotencyKey);
          throw new ApiError('Service Unavailable', 503, null);
        },
      }),
      { status: 503 }
    );
    assert.strictEqual(holder.hasPendingKey(), true);

    // 4xx rejection -> uses same key for this request, then resets holder
    await assert.rejects(
      () => submitCashAdvanceAttempt({
        holder,
        payload,
        signatureParams,
        submitFn: async (_p, opts) => {
          seenKeys.push(opts.idempotencyKey);
          throw new ApiError('Saldo insuficiente', 409, null);
        },
      }),
      { status: 409 }
    );
    assert.strictEqual(holder.hasPendingKey(), false);

    // Retry after 4xx gets a new key; 2xx success resets holder
    const successRes = await submitCashAdvanceAttempt({
      holder,
      payload,
      signatureParams,
      submitFn: async (_p, opts) => {
        seenKeys.push(opts.idempotencyKey);
        return { invoiceNumber: 42 };
      },
    });
    assert.deepStrictEqual(successRes, { invoiceNumber: 42 });
    assert.strictEqual(holder.hasPendingKey(), false);

    // Next fresh advance gets another new key
    await submitCashAdvanceAttempt({
      holder,
      payload,
      signatureParams,
      submitFn: async (_p, opts) => {
        seenKeys.push(opts.idempotencyKey);
        return { invoiceNumber: 43 };
      },
    });
    assert.strictEqual(holder.hasPendingKey(), false);

    assert.deepStrictEqual(seenKeys, [
      'cash-adv-1',
      'cash-adv-1',
      'cash-adv-1',
      'cash-adv-1',
      'cash-adv-2',
      'cash-adv-3',
    ]);
  });

  it('3. blocks concurrent double-click submissions via synchronous lockRef and releases afterwards', async () => {
    const holder = makeSequencedHolder('cash-adv');
    const lockRef = { current: false };
    let calls = 0;
    let resolveInflight;
    const payload = {
      sessionId: 7,
      requestedAmountLocal: 100,
      paymentMethodId: 3,
      exchangeRate: 40,
      dispensedCashPaymentMethodId: 11,
      dispensedAmount: 100,
      receivedPaymentMethodId: 3,
    };

    const submitFn = async (_p, opts) => {
      calls += 1;
      if (calls === 1) {
        return await new Promise((resolve) => {
          resolveInflight = () => resolve({ invoiceNumber: 99, key: opts.idempotencyKey });
        });
      }
      return { invoiceNumber: 100, key: opts.idempotencyKey };
    };

    const firstPromise = submitCashAdvanceAttempt({ holder, payload, lockRef, submitFn });
    const duplicateClick = submitCashAdvanceAttempt({ holder, payload, lockRef, submitFn });

    assert.strictEqual(await duplicateClick, null, 'second synchronous click must be blocked while in-flight');
    assert.strictEqual(calls, 1, 'only one network submission may run during double-click');

    resolveInflight();
    const firstResult = await firstPromise;
    assert.strictEqual(firstResult.invoiceNumber, 99);
    assert.strictEqual(lockRef.current, false, 'lockRef must release after completion');

    const secondResult = await submitCashAdvanceAttempt({ holder, payload, lockRef, submitFn });
    assert.strictEqual(secondResult.invoiceNumber, 100);
    assert.strictEqual(calls, 2);
  });

  it('4. buildCashAdvanceSignature rotates key when recipient, dispensed method/currency, receiver, amount or notes change', () => {
    const base = {
      sessionId: 1,
      cashierId: 2,
      userName: 'Cajero',
      dispensedCashPaymentMethodId: 11,
      dispensedCurrencyCode: 'USD',
      paymentMethodId: 3,
      receiverCurrencyCode: 'VES',
      amount: 100,
      exchangeRate: 40,
      notes: 'Cliente VIP',
    };

    const holder = makeSequencedHolder('cash-adv');
    const baseKey = holder.getKey(buildCashAdvanceSignature(base));
    assert.strictEqual(holder.getKey(buildCashAdvanceSignature({ ...base })), baseKey);

    assert.notStrictEqual(holder.getKey(buildCashAdvanceSignature({ ...base, amount: 150 })), baseKey);
    const afterAmount = holder.getKey(buildCashAdvanceSignature({ ...base, amount: 150 }));
    assert.notStrictEqual(
      holder.getKey(buildCashAdvanceSignature({ ...base, amount: 150, dispensedCurrencyCode: 'VES' })),
      afterAmount
    );
    const afterCurrency = holder.getKey(
      buildCashAdvanceSignature({ ...base, amount: 150, dispensedCurrencyCode: 'VES' })
    );
    assert.notStrictEqual(
      holder.getKey(buildCashAdvanceSignature({ ...base, amount: 150, dispensedCurrencyCode: 'VES', paymentMethodId: 4 })),
      afterCurrency
    );
  });

  it('5. processCashAdvance forwards the explicit Idempotency-Key header to /api/cashdrawer/cash-advance', async () => {
    const fetchCalls = [];
    global.fetch = async (url, config) => {
      fetchCalls.push({ url, config });
      return {
        ok: true,
        status: 200,
        headers: { get: () => 'application/json' },
        text: async () => JSON.stringify({ invoiceNumber: 77 }),
        json: async () => ({ invoiceNumber: 77 }),
      };
    };

    const result = await processCashAdvance(
      { sessionId: 1, requestedAmountLocal: 100, paymentMethodId: 3, exchangeRate: 40 },
      { idempotencyKey: '  explicit-adv-key-1  ' }
    );

    assert.deepStrictEqual(result, { invoiceNumber: 77 });
    assert.strictEqual(fetchCalls.length, 1);
    assert.ok(fetchCalls[0].url.endsWith('/api/cashdrawer/cash-advance'));
    assert.strictEqual(fetchCalls[0].config.headers['Idempotency-Key'], 'explicit-adv-key-1');
  });
});
