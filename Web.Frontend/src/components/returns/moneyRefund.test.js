// Wave 2 Money Refund (T2 Web, S1/S3/S5/S6/S7/S8): pure gates for the payout flow and the
// "Devoluciones electrónicas" audit audit sub-section. Backend contract verified against the
// landed Wave 1 DTOs (Core/DTOs/SalesReturnDtos.cs, Sales.Module/DTOs/DailyClosureResponseDto.cs):
// resolution 3 = CxCDebtReductionWithCashRefund, canRefundMoney, refundPayoutMethodId /
// refundReferenceNumber on preview+execute, refundCurrencyCode only via the 403 hash context.
import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import React from 'react';
import { renderToString } from 'react-dom/server';
import {
  RETURN_RESOLUTION_TYPES,
  SALES_RETURN_ACTION,
  previewSalesReturn,
} from '../../services/salesReturnApi.js';
import { executeSalesReturnWithAuthorization } from '../../services/salesReturnAuthorization.js';
import {
  canRefundMoneyForSale,
  filterRefundPayoutMethods,
  validateRefundPayout,
} from './RegisterReturnModal.jsx';
import ElectronicRefundsAudit, {
  electronicRefundsFromReturns,
  toElectronicRefundRows,
} from './ElectronicRefundsAudit.jsx';

function withMockedFetch(handler, fn) {
  const originalFetch = globalThis.fetch;
  const originalWindow = globalThis.window;
  const originalStorage = globalThis.localStorage;

  const memStore = new Map([['pos_token', 'test-jwt']]);
  globalThis.localStorage = {
    getItem: (k) => (memStore.has(k) ? memStore.get(k) : null),
    setItem: (k, v) => memStore.set(k, String(v)),
    removeItem: (k) => memStore.delete(k),
  };
  globalThis.window = {
    ...(originalWindow || {}),
    localStorage: globalThis.localStorage,
    location: { protocol: 'http:', hostname: 'localhost', port: '5173', origin: 'http://localhost:5173' },
  };
  globalThis.fetch = async (url, init) => handler(String(url), init || {});

  return Promise.resolve()
    .then(fn)
    .finally(() => {
      globalThis.fetch = originalFetch;
      globalThis.window = originalWindow;
      globalThis.localStorage = originalStorage;
    });
}

function jsonResponse(status, body) {
  return {
    ok: status >= 200 && status < 300,
    status,
    headers: { get: () => 'application/json' },
    json: async () => body,
    text: async () => JSON.stringify(body),
  };
}

describe('Money Refund — resolution enum (S1)', () => {
  it('exposes resolution 3 as MoneyRefund', () => {
    assert.equal(RETURN_RESOLUTION_TYPES.MoneyRefund, 3);
  });
});

describe('Money Refund — canRefundMoney gate (S1/S8)', () => {
  it('is visible only when the sale is 100% paid (openDebtUsd <= 0)', () => {
    assert.equal(canRefundMoneyForSale({ openDebtUsd: 0, canRefundMoney: true }), true);
    assert.equal(canRefundMoneyForSale({ openDebtUsd: 0 }), true);
  });

  it('is hidden when openDebtUsd > 0, even if the server flag says true', () => {
    assert.equal(canRefundMoneyForSale({ openDebtUsd: 12.5, canRefundMoney: true }), false);
    assert.equal(canRefundMoneyForSale({ openDebtUsd: 0.01 }), false);
  });

  it('respects an explicit canRefundMoney=false and null sales', () => {
    assert.equal(canRefundMoneyForSale({ openDebtUsd: 0, canRefundMoney: false }), false);
    assert.equal(canRefundMoneyForSale(null), false);
    assert.equal(canRefundMoneyForSale(undefined), false);
  });
});

describe('Money Refund — payout method filtering (S5)', () => {
  it('keeps only methods with allowsRefundPayout === true', () => {
    const methods = [
      { id: 1, name: 'Efectivo Bs.S', allowsRefundPayout: true },
      { id: 2, name: 'Tarjeta', allowsRefundPayout: false },
      { id: 3, name: 'Pago Móvil', allowsRefundPayout: true },
      { id: 4, name: 'Sin flag' },
    ];
    assert.deepEqual(filterRefundPayoutMethods(methods).map((m) => m.id), [1, 3]);
    assert.deepEqual(filterRefundPayoutMethods(null), []);
  });
});

describe('Money Refund — AllowForRefund composition (S13/S17)', () => {
  const methods = [
    { id: 1, name: 'Efectivo', allowsRefundPayout: true, allowForRefund: true, isCash: true },
    { id: 2, name: 'Tarjeta', allowsRefundPayout: true, allowForRefund: false },
    { id: 3, name: 'Legacy sin campos', allowsRefundPayout: true },
    { id: 4, name: 'Sin payout', allowsRefundPayout: false, allowForRefund: true },
    { id: 5, name: 'Inactivo', allowsRefundPayout: true, allowForRefund: true, isActive: false },
    { id: 6, name: 'Pago Móvil', allowsRefundPayout: true, allowForRefund: true, isCash: false },
  ];

  it('keeps the allowsRefundPayout guard and adds allowForRefund (missing = true)', () => {
    assert.deepEqual(filterRefundPayoutMethods(methods).map((m) => m.id), [1, 3, 6]);
  });

  it('an explicit allowForRefund:false always excludes', () => {
    assert.deepEqual(
      filterRefundPayoutMethods([{ id: 2, allowsRefundPayout: true, allowForRefund: false }]),
      []
    );
  });

  it('drops physical cash methods when cash operations are locked', () => {
    assert.deepEqual(
      filterRefundPayoutMethods(methods, { cashOperationsLocked: true }).map((m) => m.id),
      [3, 6]
    );
  });
});

describe('Money Refund — reference validation (S5/S7)', () => {
  const money = RETURN_RESOLUTION_TYPES.MoneyRefund;

  it('blocks when the selected method requires a reference and it is empty', () => {
    const method = { id: 9, name: 'Pago Móvil', requiresReference: true };
    assert.match(
      validateRefundPayout({ resolutionType: money, selectedMethod: method, referenceNumber: '  ' }),
      /Pago Móvil/
    );
    assert.match(
      validateRefundPayout({ resolutionType: money, selectedMethod: method, referenceNumber: '1234' }),
      /5 dígitos/
    );
    assert.equal(
      validateRefundPayout({ resolutionType: money, selectedMethod: method, referenceNumber: '12345' }),
      null
    );
    assert.equal(
      validateRefundPayout({ resolutionType: money, selectedMethod: method, referenceNumber: '  REF-123  ' }),
      null
    );
  });

  it('does not block non-money resolutions or methods without reference requirement', () => {
    assert.equal(
      validateRefundPayout({ resolutionType: 0, selectedMethod: { requiresReference: true }, referenceNumber: '' }),
      null
    );
    assert.equal(
      validateRefundPayout({ resolutionType: money, selectedMethod: { name: 'Pago Móvil', requiresReference: false }, referenceNumber: '' }),
      null
    );
    assert.equal(
      validateRefundPayout({ resolutionType: money, selectedMethod: { name: 'Transferencia' }, referenceNumber: '   ' }),
      null
    );
    assert.match(
      validateRefundPayout({
        resolutionType: money,
        selectedMethod: { name: 'Efectivo', isCash: true, requiresReference: true },
        referenceNumber: '',
      }),
      /Efectivo/
    );
  });

  it('blocks a money refund without a selected payout method', () => {
    assert.match(
      validateRefundPayout({ resolutionType: money, selectedMethod: null, referenceNumber: '' }),
      /método/i
    );
  });
});

describe('Money Refund — preview payload (S5)', () => {
  it('passes refundPayoutMethodId and refundReferenceNumber when present, omits them otherwise', async () => {
    const bodies = [];
    await withMockedFetch(
      (url, init) => {
        bodies.push(JSON.parse(init.body));
        return jsonResponse(200, { totalReturnedBsS: 100 });
      },
      async () => {
        await previewSalesReturn(9, {
          resolutionType: RETURN_RESOLUTION_TYPES.MoneyRefund,
          items: [],
          refundPayoutMethodId: 9,
          refundReferenceNumber: 'REF-77',
        });
        await previewSalesReturn(9, { resolutionType: 0, items: [] });
        await previewSalesReturn(9, {
          resolutionType: RETURN_RESOLUTION_TYPES.MoneyRefund,
          items: [],
          refundPayoutMethodId: 9,
          refundReferenceNumber: '  REF-77  ',
        });
      }
    );

    assert.equal(bodies[0].refundPayoutMethodId, 9);
    assert.equal(bodies[0].refundReferenceNumber, 'REF-77');
    assert.ok(!('refundPayoutMethodId' in bodies[1]));
    assert.ok(!('refundReferenceNumber' in bodies[1]));
    assert.equal(bodies[2].refundReferenceNumber, 'REF-77');
  });
});

describe('Money Refund — 403 authorization retry (S6)', () => {
  it('carries payout fields in the auth context and keeps the same idempotency key', async () => {
    const requests = [];
    await withMockedFetch(
      (url, init) => {
        requests.push({ headers: init.headers, body: JSON.parse(init.body) });
        if (!init.headers['X-Authorization-Token']) {
          return jsonResponse(403, {
            authorizationRequired: true,
            authorizationAction: SALES_RETURN_ACTION,
            authorizationContext: {
              saleId: 33,
              returnResolutionType: 3,
              returnTotalBsS: 500,
              refundPayoutMethodId: 9,
              refundCurrencyCode: 'BS.S',
              refundReferenceNumber: 'REF-77',
            },
          });
        }
        return jsonResponse(200, { id: 1, returnNumber: 'DEV-1' });
      },
      async () => {
        let captured = null;
        const outcome = await executeSalesReturnWithAuthorization({
          saleId: 33,
          payload: {
            resolutionType: 3,
            items: [],
            refundPayoutMethodId: 9,
            refundReferenceNumber: 'REF-77',
          },
          requestOptions: { idempotencyKey: 'ret-money-key' },
          startWait: async ({ context, retry }) => {
            captured = context;
            await retry('SUPERVISOR-TOKEN');
            return { ok: true };
          },
        });

        assert.equal(outcome.ok, true);
        assert.equal(captured.refundPayoutMethodId, 9);
        assert.equal(captured.refundCurrencyCode, 'BS.S');
        assert.equal(captured.refundReferenceNumber, 'REF-77');
        assert.equal(requests[0].headers['Idempotency-Key'], 'ret-money-key');
        assert.equal(requests[1].headers['Idempotency-Key'], 'ret-money-key');
        assert.equal(requests[1].body.refundPayoutMethodId, 9);
        assert.equal(requests[1].body.refundReferenceNumber, 'REF-77');
      }
    );
  });

  it('leaves non-refund auth contexts byte-identical (no refund keys)', async () => {
    await withMockedFetch(
      (url, init) => (init.headers['X-Authorization-Token']
        ? jsonResponse(200, { id: 2, returnNumber: 'DEV-2' })
        : jsonResponse(403, {
            authorizationRequired: true,
            authorizationAction: SALES_RETURN_ACTION,
            authorizationContext: { saleId: 33, returnResolutionType: 0, returnTotalBsS: 100 },
          })),
      async () => {
        let captured = null;
        await executeSalesReturnWithAuthorization({
          saleId: 33,
          payload: { resolutionType: 0, items: [] },
          requestOptions: { idempotencyKey: 'ret-plain-key' },
          startWait: async ({ context, retry }) => {
            captured = context;
            await retry('SUPERVISOR-TOKEN');
            return { ok: true };
          },
        });

        assert.ok(!('refundPayoutMethodId' in captured));
        assert.ok(!('refundCurrencyCode' in captured));
        assert.ok(!('refundReferenceNumber' in captured));
      }
    );
  });
});

describe('Money Refund — Devoluciones electrónicas audit (S2/S3)', () => {
  const closureRow = {
    returnNumber: 'DEV-2026-000042',
    saleId: 500,
    invoiceNumber: 123,
    createdAtUtc: '2026-12-11T05:30:57Z',
    createdAt: '2026-12-11T05:30:57Z',
    refundPayoutMethodName: 'Pago Móvil',
    paymentMethodName: 'Pago Móvil',
    refundCurrencyCode: 'BS.S',
    currencyCode: 'BS.S',
    refundReferenceNumber: 'REF-BANK-1',
    referenceNumber: 'REF-BANK-1',
    refundedUsd: 10,
    refundedLocal: 500,
    amountBsS: 500,
    amountUsd: 10,
    amount: 500,
    cashierName: 'María Cajero',
    authorizedByUserName: 'Admin Supervisor',
  };

  it('normalizes landed closure aliases defensively', () => {
    const [row] = toElectronicRefundRows([closureRow]);
    assert.equal(row.returnNumber, 'DEV-2026-000042');
    assert.equal(row.invoiceNumber, 123);
    assert.equal(row.paymentMethodName, 'Pago Móvil');
    assert.equal(row.referenceNumber, 'REF-BANK-1');
    assert.equal(row.amount, 500);
    assert.equal(row.cashierName, 'María Cajero');
    assert.equal(row.authorizedByUserName, 'Admin Supervisor');
    assert.deepEqual(toElectronicRefundRows(undefined), []);
    assert.deepEqual(toElectronicRefundRows(null), []);
  });

  it('derives electronic rows from sale returns only when the payout is non-physical', () => {
    const rows = electronicRefundsFromReturns([
      { returnNumber: 'DEV-1', refundIsPhysicalCash: false, refundPayoutMethodName: 'Transferencia', refundedLocal: 200 },
      { returnNumber: 'DEV-2', refundIsPhysicalCash: true, refundPayoutMethodName: 'Efectivo', refundedLocal: 100 },
      { returnNumber: 'DEV-3', refundedLocal: 50 },
    ]);
    assert.deepEqual(rows.map((r) => r.returnNumber), ['DEV-1']);
  });

  it('renders the audit sub-section with records and hides it when empty', () => {
    const html = renderToString(React.createElement(ElectronicRefundsAudit, { refunds: [closureRow] }));
    assert.match(html, /Devoluciones electrónicas/);
    assert.match(html, /DEV-2026-000042/);
    assert.match(html, /000123/);
    assert.match(html, /Pago Móvil/);
    assert.match(html, /REF-BANK-1/);
    assert.match(html, /María Cajero/);
    assert.match(html, /Admin Supervisor/);

    assert.equal(renderToString(React.createElement(ElectronicRefundsAudit, { refunds: [] })), '');
    assert.equal(renderToString(React.createElement(ElectronicRefundsAudit, { refunds: undefined })), '');
  });
});
