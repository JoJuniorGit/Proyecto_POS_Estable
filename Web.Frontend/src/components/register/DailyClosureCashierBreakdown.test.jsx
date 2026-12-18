// Model A (S2/S4): shift payload forwards nextOpeningFund (blank=>null) and the
// Admin-only per-user breakdown renders Spanish headings, the unattributed row
// only when non-zero, the method breakdown and the store grand total footer.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import { api } from '../../services/api.js';
import {
  DailyClosureCashierBreakdownView,
  hasNonZeroBreakdownAmounts,
} from './DailyClosureCashierBreakdown.jsx';
import {
  buildCloseShiftPayload,
  getDailyClosureCashierBreakdown,
  getDailyClosureCashierBreakdownByDate,
} from '../../services/shiftApi.js';

const formatLocal = (value) => `L${Number(value || 0).toFixed(2)}`;
const formatUsd = (value) => `U${Number(value || 0).toFixed(2)}`;

const userRow = {
  userId: 1, cashierName: 'Ana Cashier', cashierCedula: 'V-111',
  salesCount: 3, grossSalesLocal: 100, grossSalesUsd: 10,
  collectionsLocal: 20, collectionsUsd: 2,
  returnsCount: 1, returnsLocal: 5, returnsUsd: 0.5,
  pettyCashLocal: 7, pettyCashUsd: 0.7,
  netExpectedLocal: 108, netExpectedUsd: 12,
  methodBreakdown: [
    { paymentMethod: 'Efectivo', currencyCode: 'USD', expectedAmount: 12 },
  ],
};

function renderView(breakdown, showUsd = true) {
  return renderToString(
    <DailyClosureCashierBreakdownView
      breakdown={breakdown}
      formatLocal={formatLocal}
      formatUsd={formatUsd}
      showUsd={showUsd}
    />
  ).replace(/<!--[\s\S]*?-->/g, '');
}

describe('DailyClosureCashierBreakdownView [Model A S4]', () => {
  it('renders per-user rows, method breakdown, Sin atribuir and Total General de Tienda', () => {
    const html = renderView({
      closureId: 9,
      users: [userRow],
      unattributed: { ...userRow, userId: null, cashierName: 'Sin atribuir', netExpectedLocal: 8, netExpectedUsd: 1 },
      storeGrandTotal: { ...userRow, netExpectedLocal: 116, netExpectedUsd: 13 },
    });

    assert.match(html, /Desglose por Usuario y Total General de Tienda/);
    assert.match(html, /Ana Cashier/);
    assert.match(html, /V-111/);
    assert.match(html, /L100\.00/);
    assert.match(html, /U10\.00/);
    assert.match(html, /L108\.00/);
    assert.match(html, /Efectivo/);
    // USD method amounts use the USD formatter, not the local one.
    assert.match(html, /Efectivo \(USD\): U12\.00/);
    assert.doesNotMatch(html, /Efectivo \(USD\): L12\.00/);
    assert.match(html, /Sin atribuir/);
    assert.match(html, /Total General de Tienda/);
    assert.match(html, /L116\.00/);
    assert.match(html, /<strong[^>]*>Total General de Tienda<\/strong>|<strong>Total General de Tienda<\/strong>/);
  });

  it('Single mode hides USD columns while keeping local totals and method currency formatting', () => {
    const html = renderView({
      closureId: 9,
      users: [userRow],
      unattributed: { ...userRow, userId: null, cashierName: 'Sin atribuir', netExpectedLocal: 8, netExpectedUsd: 1 },
      storeGrandTotal: { ...userRow, netExpectedLocal: 116, netExpectedUsd: 13 },
    }, false);

    assert.match(html, /L100\.00/);
    assert.match(html, /L116\.00/);
    assert.doesNotMatch(html, /U10\.00/);
    assert.doesNotMatch(html, /U13\.00/);
  });

  it('renders Facturado, Ajustes de Redondeo and Facturado neto de redondeo from invoice/rounding fields', () => {
    const roundingRow = {
      ...userRow,
      grossInvoiceSalesLocal: 763,
      grossInvoiceSalesUsd: 15.26,
      roundingGainLocal: 0,
      roundingGainUsd: 0,
      roundingShortfallLocal: 6,
      roundingShortfallUsd: 0.12,
      netRoundingAdjustmentLocal: -6,
      netRoundingAdjustmentUsd: -0.12,
    };
    const html = renderView({
      closureId: 9,
      users: [roundingRow],
      unattributed: { ...roundingRow, userId: null, cashierName: 'Sin atribuir' },
      storeGrandTotal: { ...roundingRow, netExpectedLocal: 757, netExpectedUsd: 12 },
    });

    assert.match(html, /Facturado:/);
    assert.match(html, /Ajustes de Redondeo:/);
    assert.match(html, /Facturado neto de redondeo:/);
    assert.doesNotMatch(html, /Cobrado:/);
    assert.match(html, /L763\.00/);
    assert.match(html, /-L6\.00/);
    assert.match(html, /L757\.00/);
    assert.match(html, /U15\.26/);
    assert.match(html, /-U0\.12/);
    assert.match(html, /Ganancia: \+L0\.00/);
    assert.match(html, /Faltante: -L6\.00/);
    assert.match(html, /data-testid="breakdown-row-rounding-summary"/);
    assert.match(html, /data-testid="daily-closure-breakdown-rounding-summary"/);

    const single = renderView({
      closureId: 9,
      users: [roundingRow],
      unattributed: { ...roundingRow, userId: null, cashierName: 'Sin atribuir' },
      storeGrandTotal: { ...roundingRow, netExpectedLocal: 757, netExpectedUsd: 12 },
    }, false);
    assert.match(single, /L763\.00/);
    assert.doesNotMatch(single, /U15\.26|U0\.12/);
  });

  it('hides Sin atribuir when the unattributed row is all zero', () => {
    assert.strictEqual(hasNonZeroBreakdownAmounts({ netExpectedLocal: 0, salesCount: 0 }), false);
    assert.strictEqual(hasNonZeroBreakdownAmounts({ netExpectedLocal: 8 }), true);
    assert.strictEqual(hasNonZeroBreakdownAmounts(null), false);

    const html = renderView({
      closureId: 9,
      users: [userRow],
      unattributed: {
        userId: null, cashierName: 'Sin atribuir', salesCount: 0,
        grossSalesLocal: 0, grossSalesUsd: 0, collectionsLocal: 0, collectionsUsd: 0,
        returnsCount: 0, returnsLocal: 0, returnsUsd: 0,
        pettyCashLocal: 0, pettyCashUsd: 0, netExpectedLocal: 0, netExpectedUsd: 0,
        methodBreakdown: [],
      },
      storeGrandTotal: { ...userRow, netExpectedLocal: 108, netExpectedUsd: 12 },
    });
    assert.doesNotMatch(html, /Sin atribuir/);
    assert.match(html, /Total General de Tienda/);
  });
});

describe('shiftApi — Model A S2/S4', () => {
  it('buildCloseShiftPayload forwards nextOpeningFund blank=>null and omits them when not supplied', () => {
    assert.deepStrictEqual(
      buildCloseShiftPayload([{ paymentMethodId: 1, amount: 10 }], '', {
        nextOpeningFundLocal: '', nextOpeningFundUsd: 5,
      }),
      {
        declaredAmounts: [{ paymentMethodId: 1, amount: 10 }],
        nextOpeningFundLocal: null,
        nextOpeningFundUsd: 5,
      }
    );
    assert.deepStrictEqual(
      buildCloseShiftPayload([], 0, { nextOpeningFundLocal: 0, nextOpeningFundUsd: 0 }),
      { declaredAmounts: [], actualClosingBalanceUsd: 0, nextOpeningFundLocal: 0, nextOpeningFundUsd: 0 }
    );
    // Legacy callers without the funds argument keep the exact previous payload.
    assert.deepStrictEqual(buildCloseShiftPayload([], ''), { declaredAmounts: [] });
  });

  it('loads the breakdown by closure id and by date from the Admin-only routes', async () => {
    const originalGet = api.get;
    const calls = [];
    api.get = async (url) => { calls.push(url); return { closureId: 9 }; };
    try {
      await getDailyClosureCashierBreakdown(9);
      await getDailyClosureCashierBreakdownByDate('2026-12-15');
      assert.deepStrictEqual(calls, [
        '/api/dailyclosure/9/cashier-breakdown',
        '/api/dailyclosure/by-date/cashier-breakdown?date=2026-12-15',
      ]);
    } finally {
      api.get = originalGet;
    }
  });
});
