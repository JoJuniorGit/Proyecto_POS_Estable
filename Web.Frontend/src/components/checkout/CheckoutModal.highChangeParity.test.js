// Bug 2.3 Web parity (S1/S6): high-change sales ($10 paid $20, $1 paid $10 in Efectivo USD with
// Bs.S change) send the server preview's small rounding residual and additive changeLegs, with
// no local rounding recomputation from paid-minus-total and no 1,000 Bs.S cap.
import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import {
  buildCheckoutAttemptSignature,
  buildCheckoutPreviewRequest,
  computeCheckoutGate,
  mapCheckoutPaymentToPayload,
  resolveCheckoutAttempt,
  resolveCheckoutChangeDue,
} from './CheckoutModal.jsx';
import {
  buildChangeLegsPayload,
  summarizeChangeAssignment,
  validateChangeLeg,
} from './ChangeDistributionModal.jsx';
import { buildPaymentFormEntry } from './PaymentForm.jsx';
import { completeSale } from '../../services/salesApi.js';

const RATE = 939.92;
const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
};

const USD_CASH_METHOD = { id: 3, name: 'Efectivo USD', isCash: true, currency: 'USD', isActive: true };
const BS_CASH_METHOD = { id: 1, name: 'Efectivo Bs.S', isCash: true, currency: 'VES', isActive: true };

function jsonResponse(payload, status = 200) {
  return {
    ok: status >= 200 && status < 300,
    status,
    statusText: status === 200 ? 'OK' : 'Service Unavailable',
    headers: {
      get: (header) => (header.toLowerCase() === 'content-type' ? 'application/json' : null),
    },
    text: async () => JSON.stringify(payload),
    json: async () => payload,
  };
}

function buildFlowPayload({
  saleId,
  usdCents,
  changeAmountText,
  preview,
}) {
  const previewRoundingAdjustment = preview.roundingAdjustment;
  const entry = buildPaymentFormEntry({
    selectedMethod: USD_CASH_METHOD,
    parsedCents: usdCents,
    exchangeRate: RATE,
    profile: DUAL_USD_VES,
    uid: `pay-usd-${saleId}`,
  });
  const rawPayments = [mapCheckoutPaymentToPayload(entry)];
  const previewRequest = buildCheckoutPreviewRequest({
    saleId,
    exchangeRate: RATE,
    payments: [entry],
    overrideSale: null,
  });
  const previewSignature = JSON.stringify(previewRequest);
  const gate = computeCheckoutGate({
    preview,
    previewSignature,
    currentSignature: previewSignature,
    previewFailed: false,
    hasValidPayments: true,
    isOverrideSale: false,
    isDefaultCust: false,
    isPendingPickup: false,
  });
  assert.strictEqual(gate.isPreviewFresh, true);
  assert.strictEqual(gate.canFinalize, true);
  assert.strictEqual(gate.roundingAdjustment, previewRoundingAdjustment);

  const changeDue = resolveCheckoutChangeDue({
    preview,
    hasFreshPreview: true,
    isExchangeMode: false,
    overrideSale: null,
    effectiveCreditMode: false,
  });
  const legResult = validateChangeLeg({
    method: BS_CASH_METHOD,
    amountText: changeAmountText,
    exchangeRate: RATE,
    remainingBsS: changeDue.changeDueBsS,
    localCurrencyCode: 'VES',
  });
  assert.strictEqual(legResult.valid, true, legResult.error || 'change leg must be valid');
  assert.strictEqual(legResult.leg.currencyCode, 'VES');
  const changeLegs = buildChangeLegsPayload([{ ...legResult.leg, uid: 'leg-1' }]);
  const assignment = summarizeChangeAssignment({
    changeDueBsS: changeDue.changeDueBsS,
    changeDueUsd: changeDue.changeDueUsd,
    exchangeRate: RATE,
    legs: [legResult.leg],
    localCurrencyCode: 'VES',
  });
  assert.strictEqual(assignment.canConfirm, true);

  const idempotencyKey = `high-change-key-${saleId}`;
  const attemptSignature = buildCheckoutAttemptSignature({
    kind: 'complete-sale',
    saleId,
    roundingAdjustment: gate.roundingAdjustment,
    isPendingPickup: false,
    payments: rawPayments,
    changeLegs,
  });
  const attempt = resolveCheckoutAttempt(null, {
    signature: attemptSignature,
    idempotencyKey,
    exchangeRate: RATE,
    payments: rawPayments,
    roundingAdjustment: gate.roundingAdjustment,
    isPendingPickup: false,
    changeLegs,
  });

  return { previewRequest, rawPayments, changeLegs, idempotencyKey, attempt };
}

describe('CheckoutModal high-change payload parity (S1/S6)', () => {
  let originalFetch;
  let calls;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
    calls = [];
    globalThis.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse(123);
    };
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  it('1. $10 paid $20 USD with Bs.S change sends roundingAdjustment near 0 and the additive change leg', async () => {
    const preview = {
      isFullyPaid: true,
      roundingAdjustment: 0,
      changeDueBsS: 9399.2,
      changeDueUSD: 10,
      autoBsSChangeEnabled: true,
    };
    const flow = buildFlowPayload({
      saleId: 71,
      usdCents: 2000,
      changeAmountText: '9.399,20',
      preview,
    });

    // Preview request sends only the native USD tender leg.
    assert.deepStrictEqual(flow.previewRequest.payments, [
      { paymentMethodId: 3, amount: 20, amountBsS: 0, amountLocal: 0, referenceNumber: null },
    ]);
    // No client-side 1,000 Bs.S cap on change legs.
    assert.deepStrictEqual(flow.changeLegs, [{ paymentMethodId: 1, amount: 9399.2 }]);

    await completeSale(
      71,
      RATE,
      flow.attempt.payloadSnapshot.payments,
      flow.attempt.payloadSnapshot.roundingAdjustment,
      7,
      false,
      flow.idempotencyKey,
      flow.attempt.payloadSnapshot.changeLegs
    );

    assert.strictEqual(calls.length, 1);
    assert.match(calls[0].url, /\/api\/sales\/71\/complete$/);
    assert.strictEqual(calls[0].config.headers['Idempotency-Key'], 'high-change-key-71');
    const body = JSON.parse(calls[0].config.body);
    assert.strictEqual(body.roundingAdjustment, 0);
    assert.ok(Math.abs(body.roundingAdjustment) <= 1000);
    assert.deepStrictEqual(body.payments, [
      { paymentMethodId: 3, amount: 20, amountBsS: 0, amountLocal: 0, referenceNumber: null },
    ]);
    assert.deepStrictEqual(body.changeLegs, [{ paymentMethodId: 1, amount: 9399.2 }]);
    assert.strictEqual(body.exchangeRate, RATE);
    assert.strictEqual(body.cashierId, 7);
    assert.strictEqual(body.isPendingPickup, false);
  });

  it('2. $1 paid $10 USD with Bs.S change sends roundingAdjustment near 0 and the 9 USD change leg', async () => {
    const preview = {
      isFullyPaid: true,
      roundingAdjustment: 0,
      changeDueBsS: 8459.28,
      changeDueUSD: 9,
      autoBsSChangeEnabled: true,
    };
    const flow = buildFlowPayload({
      saleId: 72,
      usdCents: 1000,
      changeAmountText: '8.459,28',
      preview,
    });

    assert.deepStrictEqual(flow.previewRequest.payments, [
      { paymentMethodId: 3, amount: 10, amountBsS: 0, amountLocal: 0, referenceNumber: null },
    ]);
    assert.deepStrictEqual(flow.changeLegs, [{ paymentMethodId: 1, amount: 8459.28 }]);

    await completeSale(
      72,
      RATE,
      flow.attempt.payloadSnapshot.payments,
      flow.attempt.payloadSnapshot.roundingAdjustment,
      7,
      false,
      flow.idempotencyKey,
      flow.attempt.payloadSnapshot.changeLegs
    );

    const body = JSON.parse(calls[0].config.body);
    assert.strictEqual(body.roundingAdjustment, 0);
    assert.ok(Math.abs(body.roundingAdjustment) <= 1000);
    assert.deepStrictEqual(body.payments, [
      { paymentMethodId: 3, amount: 10, amountBsS: 0, amountLocal: 0, referenceNumber: null },
    ]);
    assert.deepStrictEqual(body.changeLegs, [{ paymentMethodId: 1, amount: 8459.28 }]);
  });

  it('3. forwards a small non-zero server preview residual verbatim instead of recomputing it from paid-minus-total', async () => {
    const preview = {
      isFullyPaid: true,
      roundingAdjustment: 0.01,
      changeDueBsS: 9399.2,
      changeDueUSD: 10,
      autoBsSChangeEnabled: true,
    };
    const flow = buildFlowPayload({
      saleId: 73,
      usdCents: 2000,
      changeAmountText: '9.399,20',
      preview,
    });

    assert.strictEqual(flow.attempt.payloadSnapshot.roundingAdjustment, 0.01);
    await completeSale(
      73,
      RATE,
      flow.attempt.payloadSnapshot.payments,
      flow.attempt.payloadSnapshot.roundingAdjustment,
      7,
      false,
      flow.idempotencyKey,
      flow.attempt.payloadSnapshot.changeLegs
    );

    const body = JSON.parse(calls[0].config.body);
    assert.strictEqual(body.roundingAdjustment, 0.01);
    assert.notStrictEqual(body.roundingAdjustment, 9399.2);
    assert.deepStrictEqual(body.changeLegs, [{ paymentMethodId: 1, amount: 9399.2 }]);
  });
});
