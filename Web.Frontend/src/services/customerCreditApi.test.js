import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import { ApiError } from './api.js';
import {
  CUSTOMER_ADVANCE_REFUND_ACTION,
  buildCustomerCreditQuery,
  extractCustomerAdvanceRefundAuthContext,
  isConfirmedClientRejection,
  isCustomerAdvanceRefundAuthError,
  refundCustomerAdvanceCash,
  registerCustomerAdvance,
  voidCustomerAdvance,
} from './customerCreditApi.js';
import {
  AUTHORIZATION_ACTION_TYPES,
  buildAuthorizationRequestPayload,
} from './authorizationHub.js';
import {
  buildCustomerAdvanceRefundAuthorizationContext,
  submitCustomerAdvanceRefundWithAuthorization,
} from './customerAdvanceAuthorization.js';
import { buildCheckoutPreviewRequest } from '../components/checkout/CheckoutModal.jsx';
import { buildAuthorizationNotificationMessage } from '../components/authorization/AuthorizationNotifications.jsx';

describe('Fase 1 — Customer Credit & Advances Web POS', () => {
  it('1. buildCustomerCreditQuery builds filtered query skipping ALL currency', () => {
    const query = buildCustomerCreditQuery({
      search: 'Maria ',
      status: 'WithActiveBalance',
      currency: 'USD',
      page: 2,
      pageSize: 25,
    });
    assert.strictEqual(query, '/api/customer-credit?search=Maria&status=WithActiveBalance&currency=USD&page=2&pageSize=25');

    const allCurrencyQuery = buildCustomerCreditQuery({ status: 'ExpiringSoon', currency: 'ALL' });
    assert.strictEqual(allCurrencyQuery, '/api/customer-credit?status=ExpiringSoon');
  });

  it('2. buildAuthorizationRequestPayload serializes CustomerAdvanceRefund (5) without saleId', () => {
    assert.strictEqual(AUTHORIZATION_ACTION_TYPES.CustomerAdvanceRefund, 5);
    const payload = buildAuthorizationRequestPayload({
      actionType: AUTHORIZATION_ACTION_TYPES.CustomerAdvanceRefund,
      customerId: 12,
      customerName: 'Ana Gomez',
      customerCreditCurrency: 'USD',
      customerCreditAmount: 15.5,
      terminal: 'Caja-Web',
    });

    assert.deepStrictEqual(payload, {
      actionType: 5,
      customerId: 12,
      customerName: 'Ana Gomez',
      customerCreditCurrency: 'USD',
      customerCreditAmount: 15.5,
      terminal: 'Caja-Web',
    });
    assert.strictEqual('saleId' in payload, false);
  });

  it('3. extractCustomerAdvanceRefundAuthContext handles 403 ProblemDetails', () => {
    const err = new ApiError('Se requiere Admin', 403, {
      authorizationAction: CUSTOMER_ADVANCE_REFUND_ACTION,
      authorizationContext: {
        customerId: 44,
        customerName: 'Carlos Ruiz',
        currency: 'VES',
        amount: 250,
      },
    });
    err.authorizationAction = CUSTOMER_ADVANCE_REFUND_ACTION;

    assert.strictEqual(isCustomerAdvanceRefundAuthError(err), true);
    const extracted = extractCustomerAdvanceRefundAuthContext(err);
    assert.deepStrictEqual(extracted, {
      customerId: 44,
      customerName: 'Carlos Ruiz',
      currency: 'VES',
      amount: 250,
    });

    const ctx = buildCustomerAdvanceRefundAuthorizationContext(extracted, { terminal: 'POS-WEB-01' });
    assert.strictEqual(ctx.actionType, 5);
    assert.strictEqual(ctx.customerCreditCurrency, 'VES');
    assert.strictEqual(ctx.customerCreditAmount, 250);
  });

  it('4. submitCustomerAdvanceRefundWithAuthorization retries once with same Idempotency-Key & token', async () => {
    const calls = [];
    const err403 = new ApiError('Auth required', 403, {
      authorizationAction: CUSTOMER_ADVANCE_REFUND_ACTION,
      authorizationContext: { customerId: 8, customerName: 'Ana', currency: 'USD', amount: 10 },
    });
    err403.authorizationAction = CUSTOMER_ADVANCE_REFUND_ACTION;

    const outcome = await submitCustomerAdvanceRefundWithAuthorization({
      getIdempotencyKey: () => 'adv-ref-same-key',
      terminal: 'Web-Caja',
      submit: async (opts) => {
        calls.push(opts);
        if (!opts.authorizationToken) throw err403;
        return { refundedAmount: 10, authorizedByAdminName: 'Admin 1' };
      },
      startWait: async ({ context, retry }) => {
        assert.strictEqual(context.actionType, 5);
        await retry('JWT-ADMIN-OK');
        return { ok: true };
      },
    });

    assert.strictEqual(outcome.ok, true);
    assert.strictEqual(outcome.result.refundedAmount, 10);
    assert.strictEqual(calls.length, 2);
    assert.strictEqual(calls[0].idempotencyKey, 'adv-ref-same-key');
    assert.strictEqual(calls[1].idempotencyKey, 'adv-ref-same-key');
    assert.strictEqual(calls[1].authorizationToken, 'JWT-ADMIN-OK');
  });

  it('5. buildCheckoutPreviewRequest preserves virtual customer credit payments (methodId 0 + currency)', () => {
    const req = buildCheckoutPreviewRequest({
      saleId: 77,
      exchangeRate: 50,
      overrideSale: {
        payments: [
          { paymentMethodId: 0, customerCreditCurrency: 'VES', amount: 2, amountBsS: 100 },
        ],
      },
      payments: [
        { isCustomerCredit: true, customerCreditCurrency: 'USD', methodId: 0, amountUsd: 5, amountBsS: 250, reference: null },
        { isCustomerCredit: false, methodId: 3, amountUsd: 3, amountBsS: 150, reference: 'REF-1' },
      ],
    });

    assert.strictEqual(req.payments.length, 3);
    assert.strictEqual(req.payments[0].paymentMethodId, 0);
    assert.strictEqual(req.payments[0].customerCreditCurrency, 'VES');
    assert.strictEqual(req.payments[1].paymentMethodId, 0);
    assert.strictEqual(req.payments[1].customerCreditCurrency, 'USD');
    assert.strictEqual(req.payments[2].paymentMethodId, 3);
    assert.strictEqual(req.payments[2].customerCreditCurrency, undefined);
  });

  it('6. buildAuthorizationNotificationMessage formats CustomerAdvanceRefund details in Spanish', () => {
    const msg = buildAuthorizationNotificationMessage({
      actionType: 'CustomerAdvanceRefund',
      requestedByName: 'Cajero 02',
      context: {
        customerName: 'Maria Perez',
        customerCreditCurrency: 'USD',
        customerCreditAmount: 20,
      },
    });

    assert.match(msg, /Cajero 02/);
    assert.match(msg, /devolución en efectivo de anticipo/);
    assert.match(msg, /Maria Perez/);
    assert.match(msg, /\$ 20\.00/);
  });
});

describe('customerCreditApi — idempotency forwarding and fallback', () => {
  let originalFetch;

  beforeEach(() => {
    originalFetch = globalThis.fetch;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
  });

  function mockOkJson(responseBody = {}) {
    const calls = [];
    globalThis.fetch = async (url, config) => {
      calls.push({
        url,
        headers: config.headers,
        body: config.body ? JSON.parse(config.body) : null,
      });
      return {
        ok: true,
        status: 200,
        statusText: 'OK',
        headers: { get: (name) => (name.toLowerCase() === 'content-type' ? 'application/json' : null) },
        json: async () => responseBody,
        text: async () => JSON.stringify(responseBody),
      };
    };
    return calls;
  }

  it('7. forwards explicit idempotencyKey and falls back to unique keys when omitted', async () => {
    const calls = mockOkJson({ ok: true });

    await registerCustomerAdvance({ customerId: 5, paymentMethodId: 2, amount: 1500 }, { idempotencyKey: 'adv-reg-fixed' });
    await registerCustomerAdvance({ customerId: 5, paymentMethodId: 2, amount: 1500 });

    await refundCustomerAdvanceCash(5, { currency: 'COP', amount: 500, dispensedCashPaymentMethodId: 1, reason: 'Devolución' }, { idempotencyKey: 'adv-ref-fixed', authorizationToken: 'JWT-1' });
    await refundCustomerAdvanceCash(5, { currency: 'COP', amount: 500, dispensedCashPaymentMethodId: 1, reason: 'Devolución' });

    await voidCustomerAdvance(9, 'Error digitación', { idempotencyKey: 'adv-void-fixed' });
    await voidCustomerAdvance(9, 'Error digitación');

    assert.strictEqual(calls[0].headers['Idempotency-Key'], 'adv-reg-fixed');
    assert.strictEqual(calls[0].body.idempotencyKey, 'adv-reg-fixed');
    assert.match(calls[1].headers['Idempotency-Key'], /^adv-reg-/);
    assert.strictEqual(calls[1].body.idempotencyKey, calls[1].headers['Idempotency-Key']);

    assert.strictEqual(calls[2].headers['Idempotency-Key'], 'adv-ref-fixed');
    assert.strictEqual(calls[2].headers['X-Authorization-Token'], 'JWT-1');
    assert.strictEqual(calls[2].body.idempotencyKey, 'adv-ref-fixed');
    assert.match(calls[3].headers['Idempotency-Key'], /^adv-ref-/);
    assert.strictEqual(calls[3].body.idempotencyKey, calls[3].headers['Idempotency-Key']);

    assert.strictEqual(calls[4].headers['Idempotency-Key'], 'adv-void-fixed');
    assert.strictEqual(calls[4].body.idempotencyKey, 'adv-void-fixed');
    assert.match(calls[5].headers['Idempotency-Key'], /^adv-void-/);
    assert.strictEqual(calls[5].body.idempotencyKey, calls[5].headers['Idempotency-Key']);
  });

  it('7b. refundCustomerAdvanceCash posts the trimmed referenceNumber and omits blank references', async () => {
    const calls = mockOkJson({ ok: true });

    await refundCustomerAdvanceCash(5, {
      currency: 'COP',
      amount: 500,
      dispensedCashPaymentMethodId: 11,
      reason: 'Devolución en efectivo',
      referenceNumber: '  REF-77  ',
    }, { idempotencyKey: 'adv-ref-ref-1' });
    await refundCustomerAdvanceCash(5, {
      currency: 'COP',
      amount: 500,
      dispensedCashPaymentMethodId: 11,
      reason: 'Devolución en efectivo',
      referenceNumber: '   ',
    }, { idempotencyKey: 'adv-ref-ref-2' });

    assert.strictEqual(calls[0].url, 'http://localhost:5000/api/customer-credit/customers/5/refund');
    assert.strictEqual(calls[0].body.referenceNumber, 'REF-77');
    assert.strictEqual(calls[0].headers['Idempotency-Key'], 'adv-ref-ref-1');
    assert.ok(!('referenceNumber' in calls[1].body));
  });

  it('8. isConfirmedClientRejection treats only 4xx as confirmed rejections', () => {
    assert.strictEqual(isConfirmedClientRejection(new ApiError('Bad', 400, null)), true);
    assert.strictEqual(isConfirmedClientRejection(new ApiError('Conflict', 409, null)), true);
    assert.strictEqual(isConfirmedClientRejection(new ApiError('Timeout', 0, null)), false);
    assert.strictEqual(isConfirmedClientRejection(new Error('Network down')), false);
    assert.strictEqual(isConfirmedClientRejection(new ApiError('Server', 500, null)), false);
    assert.strictEqual(isConfirmedClientRejection(new ApiError('Gateway', 503, null)), false);
  });
});
