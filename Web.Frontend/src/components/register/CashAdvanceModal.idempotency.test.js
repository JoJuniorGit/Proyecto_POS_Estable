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
    assert.match(modalSource, /if \(!isOpen\) \{\s*\n\s*attemptHolderRef\.current\.reset\(\);\s*\n\s*clearFrozenCashAdvanceAttempt\(attemptHolderRef\.current\)/);
    assert.match(modalSource, /const handleClose = \(\) => \{\s*\n\s*attemptHolderRef\.current\.reset\(\);\s*\n\s*clearFrozenCashAdvanceAttempt\(attemptHolderRef\.current\)/);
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

  it('4. buildCashAdvanceSignature excludes live exchangeRate and rotates on every intent edit', () => {
    const base = {
      sessionId: 1,
      cashierId: 2,
      userName: 'Cajero',
      customerId: 5,
      recipient: 'Cliente',
      dispensedCashPaymentMethodId: 11,
      dispensedCurrencyCode: 'USD',
      paymentMethodId: 3,
      receiverCurrencyCode: 'VES',
      amount: 100,
      reference: 'REF-1',
      exchangeRate: 40,
      notes: 'Cliente VIP',
    };

    const baseSignature = buildCashAdvanceSignature(base);
    assert.strictEqual(buildCashAdvanceSignature({ ...base, exchangeRate: 77.25 }), baseSignature);

    const holder = makeSequencedHolder('cash-adv');
    const baseKey = holder.getKey(baseSignature);
    assert.strictEqual(holder.getKey(buildCashAdvanceSignature({ ...base })), baseKey);
    assert.strictEqual(holder.getKey(buildCashAdvanceSignature({ ...base, exchangeRate: 55 })), baseKey);

    const edits = [
      ['reference', { reference: 'REF-2' }],
      ['sessionId', { sessionId: 2 }],
      ['cashierId', { cashierId: 9 }],
      ['userName', { userName: 'Otro Cajero' }],
      ['customerId', { customerId: 8 }],
      ['recipient', { recipient: 'María' }],
      ['dispensedCashPaymentMethodId', { dispensedCashPaymentMethodId: 12 }],
      ['dispensedCurrencyCode', { dispensedCurrencyCode: 'VES' }],
      ['paymentMethodId', { paymentMethodId: 4 }],
      ['receiverCurrencyCode', { receiverCurrencyCode: 'USD' }],
      ['amount', { amount: 150 }],
      ['notes', { notes: 'Otra nota' }],
    ];

    let previousKey = baseKey;
    for (const [field, edit] of edits) {
      const signature = buildCashAdvanceSignature({ ...base, ...edit });
      assert.notStrictEqual(signature, baseSignature, `${field} must change the attempt signature`);
      const key = holder.getKey(signature);
      assert.notStrictEqual(key, previousKey, `${field} must rotate the Idempotency-Key`);
      previousKey = key;
    }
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

  it('6. freezes key + original payload snapshot across timeout/5xx and rate ticks; resets on 2xx, 4xx, close and edit', async () => {
    const holder = makeSequencedHolder('cash-adv');
    const signatureParams = { dispensedCurrencyCode: 'USD', receiverCurrencyCode: 'VES' };
    const basePayload = {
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
    const seen = [];
    const submit = async (payload, mode) => submitCashAdvanceAttempt({
      holder,
      payload,
      signatureParams,
      submitFn: async (submittedPayload, opts) => {
        seen.push({ key: opts.idempotencyKey, payload: submittedPayload });
        if (mode === 'timeout') {
          const err = new ApiError('Conexión interrumpida', 0, null);
          err.name = 'TimeoutError';
          err.isNetworkError = true;
          throw err;
        }
        if (mode === '503') throw new ApiError('Service Unavailable', 503, null);
        if (mode === '409') throw new ApiError('Conflicto', 409, null);
        return { invoiceNumber: seen.length };
      },
    });

    await assert.rejects(
      () => submit({ ...basePayload, exchangeRate: 40 }, 'timeout'),
      { status: 0 }
    );
    assert.strictEqual(holder.hasPendingKey(), true);

    // Un timeout/5xx conserva el intento; la tasa BCV tickea antes del reintento.
    await assert.rejects(
      () => submit({ ...basePayload, exchangeRate: 41.2 }, '503'),
      { status: 503 }
    );
    const firstSuccess = await submit({ ...basePayload, exchangeRate: 45.5 }, 'ok');
    assert.ok(firstSuccess.invoiceNumber > 0);
    assert.strictEqual(seen.length, 3);
    assert.deepStrictEqual(seen.map((entry) => entry.key), ['cash-adv-1', 'cash-adv-1', 'cash-adv-1']);
    assert.deepStrictEqual(seen.map((entry) => entry.payload.exchangeRate), [40, 40, 40]);
    assert.strictEqual(seen[1].payload, seen[0].payload);
    assert.strictEqual(seen[2].payload, seen[0].payload);
    assert.strictEqual(holder.hasPendingKey(), false);

    // 2xx confirmado: limpia el intento; el próximo envío estrena clave y snapshot con tasa viva.
    await submit({ ...basePayload, exchangeRate: 46 }, 'ok');
    assert.strictEqual(seen[3].key, 'cash-adv-2');
    assert.strictEqual(seen[3].payload.exchangeRate, 46);

    // 4xx confirmado: limpia el intento; el reintento rota clave y toma la tasa viva.
    await assert.rejects(
      () => submit({ ...basePayload, exchangeRate: 47 }, '409'),
      { status: 409 }
    );
    assert.strictEqual(seen[4].key, 'cash-adv-3');
    assert.strictEqual(seen[4].payload.exchangeRate, 47);
    assert.strictEqual(holder.hasPendingKey(), false);
    await submit({ ...basePayload, exchangeRate: 48 }, 'ok');
    assert.strictEqual(seen[5].key, 'cash-adv-4');
    assert.strictEqual(seen[5].payload.exchangeRate, 48);

    // Edición explícita del monto: rota clave y snapshot.
    await assert.rejects(
      () => submit({ ...basePayload, exchangeRate: 49 }, 'timeout'),
      { status: 0 }
    );
    assert.strictEqual(seen[6].key, 'cash-adv-5');
    assert.strictEqual(seen[6].payload.exchangeRate, 49);
    await submit({ ...basePayload, requestedAmountLocal: 150, dispensedAmount: 150, exchangeRate: 49.8 }, 'ok');
    assert.strictEqual(seen[7].key, 'cash-adv-6');
    assert.strictEqual(seen[7].payload.exchangeRate, 49.8);
    assert.strictEqual(seen[7].payload.requestedAmountLocal, 150);
    assert.strictEqual(seen[7].payload.dispensedAmount, 150);

    // Cierre del modal (reset del holder): el mismo intento vuelve a estrenar clave y snapshot.
    await assert.rejects(
      () => submit({ ...basePayload, exchangeRate: 50 }, 'timeout'),
      { status: 0 }
    );
    assert.strictEqual(seen[8].key, 'cash-adv-7');
    assert.strictEqual(seen[8].payload.exchangeRate, 50);
    holder.reset();
    await submit({ ...basePayload, exchangeRate: 51.5 }, 'ok');
    assert.strictEqual(seen[9].key, 'cash-adv-8');
    assert.strictEqual(seen[9].payload.exchangeRate, 51.5);
    assert.notStrictEqual(seen[9].payload, seen[8].payload);
  });
});
