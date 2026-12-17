import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { ApiError } from '../../services/api.js';
import { CUSTOMER_ADVANCE_REFUND_ACTION } from '../../services/customerCreditApi.js';
import { createIdempotentAttemptHolder, generateIdempotencyKey } from '../../utils/idempotency.js';
import { submitRegisterAdvanceAttempt } from './RegisterAdvanceModal.jsx';
import { submitAdvanceCashRefundAttempt } from './AdvanceCashRefundModal.jsx';
import { submitVoidAdvanceAttempt } from './CreditReceivablesAdvancesSection.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const read = (name) => fs.readFileSync(path.resolve(__dirname, name), 'utf-8');

const paymentSource = read('CreditPaymentModal.jsx');
const registerAdvanceSource = read('RegisterAdvanceModal.jsx');
const refundModalSource = read('AdvanceCashRefundModal.jsx');
const advancesSectionSource = read('CreditReceivablesAdvancesSection.jsx');

function assertCreditModalWiring(source, label) {
  assert.match(source, /createIdempotentAttemptHolder\(\)/, `${label}: shared holder`);
  assert.match(source, /attemptHolderRef\.current\.getKey\(JSON\.stringify\(\{/, `${label}: fingerprinted key`);
  assert.match(source, /attemptHolderRef\.current\.reset\(\);\s*\n\s*onSuccess\?\.\(result\)/, `${label}: reset after 2xx`);
  assert.match(source, /if \(!isOpen\) \{\s*attemptHolderRef\.current\.reset\(\)/, `${label}: reset on close`);
  assert.match(source, /const submitLockRef = useRef\(false\)/, `${label}: sync lock`);
  assert.match(source, /if \(submitLockRef\.current\) return;\s*submitLockRef\.current = true;/, `${label}: sync lock guard`);
}

function makeSequencedHolder(prefix) {
  let seq = 0;
  return createIdempotentAttemptHolder(() => {
    seq += 1;
    return `${prefix}-${seq}`;
  });
}

describe('CxC modals — fingerprinted attempt holders (13A / S12)', () => {
  it('1. CreditPaymentModal no longer sends null per click', () => {
    assertCreditModalWiring(paymentSource, 'CreditPaymentModal');
    assert.match(paymentSource, /registerCreditPayment\(payload, idempotencyKey, \{ claimToken \}\)/);
    assert.doesNotMatch(paymentSource, /registerCreditPayment\(payload, null,/);
  });
});

describe('Advance & Refund modals — stable idempotency keys across retries (#2)', () => {
  it('2. RegisterAdvanceModal reuses key on network/5xx, resets on 4xx, 2xx, close and signature change', async () => {
    const holder = makeSequencedHolder('adv-reg');
    const seenKeys = [];
    const basePayload = {
      customerId: 7,
      paymentMethodId: 3,
      amount: 1500,
      paymentReference: 'REF-1',
      notes: 'Anticipo',
    };

    // Network failure (status 0) -> preserves key
    await assert.rejects(
      () => submitRegisterAdvanceAttempt({
        holder,
        payload: basePayload,
        currencyCode: 'COP',
        submitFn: async (_p, opts) => {
          seenKeys.push(opts.idempotencyKey);
          throw new ApiError('Conexión interrumpida', 0, null);
        },
      }),
      { status: 0 }
    );

    // Missing status (raw network throw) -> preserves key
    await assert.rejects(
      () => submitRegisterAdvanceAttempt({
        holder,
        payload: basePayload,
        currencyCode: 'COP',
        submitFn: async (_p, opts) => {
          seenKeys.push(opts.idempotencyKey);
          throw new Error('Failed to fetch');
        },
      })
    );

    // 5xx error -> preserves key
    await assert.rejects(
      () => submitRegisterAdvanceAttempt({
        holder,
        payload: basePayload,
        currencyCode: 'COP',
        submitFn: async (_p, opts) => {
          seenKeys.push(opts.idempotencyKey);
          throw new ApiError('Service unavailable', 503, null);
        },
      }),
      { status: 503 }
    );

    // 4xx rejection -> uses same key for this request, then resets holder
    await assert.rejects(
      () => submitRegisterAdvanceAttempt({
        holder,
        payload: basePayload,
        currencyCode: 'COP',
        submitFn: async (_p, opts) => {
          seenKeys.push(opts.idempotencyKey);
          throw new ApiError('Referencia duplicada', 409, null);
        },
      }),
      { status: 409 }
    );
    assert.strictEqual(holder.hasPendingKey(), false);

    // Retry after 4xx gets a new key, and 2xx resets holder
    await submitRegisterAdvanceAttempt({
      holder,
      payload: basePayload,
      currencyCode: 'COP',
      submitFn: async (_p, opts) => {
        seenKeys.push(opts.idempotencyKey);
        return { lot: { id: 1 } };
      },
    });
    assert.strictEqual(holder.hasPendingKey(), false);

    // Fresh attempt after 2xx gets another new key; editing payload rotates; close resets
    await submitRegisterAdvanceAttempt({
      holder,
      payload: { ...basePayload, amount: 2000 },
      currencyCode: 'COP',
      submitFn: async (_p, opts) => {
        seenKeys.push(opts.idempotencyKey);
        return { lot: { id: 2 } };
      },
    });

    assert.deepStrictEqual(seenKeys, [
      'adv-reg-1',
      'adv-reg-1',
      'adv-reg-1',
      'adv-reg-1',
      'adv-reg-2',
      'adv-reg-3',
    ]);

    const held = holder.getKey('sig-a');
    assert.notStrictEqual(holder.getKey('sig-b'), held);
    holder.reset();
    assert.strictEqual(holder.hasPendingKey(), false);
  });

  it('3. AdvanceCashRefundModal preserves key across network/5xx and auth retry, resetting on 4xx/2xx', async () => {
    const holder = makeSequencedHolder('adv-ref');
    const calls = [];
    const payload = {
      currency: 'COP',
      amount: 1500,
      dispensedCashPaymentMethodId: 11,
      reason: 'Devolución en efectivo',
      paymentReference: 'REF-9',
    };

    // Network failure (status 0) and 500 preserve the key
    await assert.rejects(
      () => submitAdvanceCashRefundAttempt({
        holder,
        customerId: 44,
        payload,
        submitFn: async (_cid, _p, opts) => {
          calls.push(opts);
          throw new ApiError('Timeout', 0, null);
        },
      }),
      { status: 0 }
    );

    await assert.rejects(
      () => submitAdvanceCashRefundAttempt({
        holder,
        customerId: 44,
        payload,
        submitFn: async (_cid, _p, opts) => {
          calls.push(opts);
          throw new ApiError('Server error', 500, null);
        },
      }),
      { status: 500 }
    );

    // Retry triggers 403 CustomerAdvanceRefund -> startWait -> retry(token) preserves exact same key
    const auth403 = new ApiError('Se requiere Admin', 403, {
      authorizationAction: CUSTOMER_ADVANCE_REFUND_ACTION,
      authorizationContext: { customerId: 44, customerName: 'Ana', currency: 'COP', amount: 1500 },
    });
    auth403.authorizationAction = CUSTOMER_ADVANCE_REFUND_ACTION;

    const outcome = await submitAdvanceCashRefundAttempt({
      holder,
      customerId: 44,
      payload,
      startWait: async ({ retry }) => {
        await retry('ADMIN-JWT-OK');
        return { ok: true };
      },
      submitFn: async (_cid, _p, opts) => {
        calls.push(opts);
        if (!opts.authorizationToken) throw auth403;
        return { refundedAmount: 1500, currency: 'COP' };
      },
    });
    assert.strictEqual(outcome.ok, true);
    assert.strictEqual(holder.hasPendingKey(), false);

    // Non-auth 4xx rejection resets key; next attempt gets fresh key
    await assert.rejects(
      () => submitAdvanceCashRefundAttempt({
        holder,
        customerId: 44,
        payload,
        submitFn: async (_cid, _p, opts) => {
          calls.push(opts);
          throw new ApiError('Saldo insuficiente', 409, null);
        },
      }),
      { status: 409 }
    );
    assert.strictEqual(holder.hasPendingKey(), false);

    const nextOutcome = await submitAdvanceCashRefundAttempt({
      holder,
      customerId: 44,
      payload,
      submitFn: async (_cid, _p, opts) => {
        calls.push(opts);
        return { refundedAmount: 1500, currency: 'COP' };
      },
    });
    assert.strictEqual(nextOutcome.ok, true);

    assert.deepStrictEqual(
      calls.map((c) => c.idempotencyKey),
      ['adv-ref-1', 'adv-ref-1', 'adv-ref-1', 'adv-ref-1', 'adv-ref-2', 'adv-ref-3']
    );
    assert.strictEqual(calls[3].authorizationToken, 'ADMIN-JWT-OK');
  });

  it('4. CreditReceivablesAdvancesSection voidCustomerAdvance preserves key on network/5xx and resets on 4xx/2xx', async () => {
    const holder = makeSequencedHolder('adv-void');
    const keys = [];

    await assert.rejects(
      () => submitVoidAdvanceAttempt({
        holder,
        lotId: 91,
        reason: 'Error de digitación',
        submitFn: async (_id, _r, opts) => {
          keys.push(opts.idempotencyKey);
          throw new ApiError('Timeout', 0, null);
        },
      })
    );

    await assert.rejects(
      () => submitVoidAdvanceAttempt({
        holder,
        lotId: 91,
        reason: 'Error de digitación',
        submitFn: async (_id, _r, opts) => {
          keys.push(opts.idempotencyKey);
          throw new ApiError('Bad Gateway', 502, null);
        },
      })
    );

    await assert.rejects(
      () => submitVoidAdvanceAttempt({
        holder,
        lotId: 91,
        reason: 'Error de digitación',
        submitFn: async (_id, _r, opts) => {
          keys.push(opts.idempotencyKey);
          throw new ApiError('Ya consumido', 409, null);
        },
      })
    );
    assert.strictEqual(holder.hasPendingKey(), false);

    await submitVoidAdvanceAttempt({
      holder,
      lotId: 91,
      reason: 'Error de digitación',
      submitFn: async (_id, _r, opts) => {
        keys.push(opts.idempotencyKey);
        return { lot: { receiptNumber: 'ANT-00010' } };
      },
    });
    assert.strictEqual(holder.hasPendingKey(), false);

    assert.deepStrictEqual(keys, ['adv-void-1', 'adv-void-1', 'adv-void-1', 'adv-void-2']);
  });

  it('5. source wiring removes duplicate parsers/helpers and hardcoded VES/Bs.S literals', () => {
    for (const [label, src] of [
      ['RegisterAdvanceModal', registerAdvanceSource],
      ['AdvanceCashRefundModal', refundModalSource],
      ['CreditReceivablesAdvancesSection', advancesSectionSource],
    ]) {
      assert.match(src, /createIdempotentAttemptHolder/, `${label}: must adopt createIdempotentAttemptHolder`);
      assert.doesNotMatch(src, /['"]VES['"]/, `${label}: must not hardcode VES`);
      assert.doesNotMatch(src, /['"]Bs\.S['"]/, `${label}: must not hardcode Bs.S`);
      assert.doesNotMatch(src, /Date\.now\(\)/, `${label}: must not mint Date.now() keys`);
    }

    for (const [label, src] of [
      ['RegisterAdvanceModal', registerAdvanceSource],
      ['AdvanceCashRefundModal', refundModalSource],
    ]) {
      assert.doesNotMatch(src, /function parseAmountValue/, `${label}: delete duplicate parseAmountValue`);
      assert.doesNotMatch(src, /function resolveMethodIso/, `${label}: delete duplicate resolveMethodIso`);
      assert.match(src, /parseCreditAmount\(/, `${label}: reuse shared parseCreditAmount`);
      assert.match(src, /resolveCreditPocketProfile\(/, `${label}: reuse shared resolveCreditPocketProfile`);
    }

    assert.ok(generateIdempotencyKey('adv-reg').length <= 100);
  });
});
