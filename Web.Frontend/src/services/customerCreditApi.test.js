import { describe, it } from 'node:test';
import assert from 'node:assert';
import { ApiError } from './api.js';
import {
  CUSTOMER_ADVANCE_REFUND_ACTION,
  buildCustomerCreditQuery,
  extractCustomerAdvanceRefundAuthContext,
  isCustomerAdvanceRefundAuthError,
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
