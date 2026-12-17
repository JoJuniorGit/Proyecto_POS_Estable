import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import DailyClosureRefundsSection, {
  normalizeRefundItem,
  resolveRefundsView,
} from './DailyClosureRefundsSection.jsx';

function stripHtmlComments(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function textOf(html) {
  return stripHtmlComments(html)
    .replace(/<[^>]*>/g, ' ')
    .replace(/\s+/g, ' ')
    .trim();
}

const summary = {
  totalRefundsBsS: 2000,
  totalRefundsUsd: 20,
  physicalRefundsBsS: 500,
  physicalRefundsUsd: 5,
  electronicRefundsBsS: 1500,
  electronicRefundsUsd: 15,
  byMethod: [
    {
      paymentMethodId: 2,
      paymentMethodName: 'Transferencia',
      currencyCode: 'VES',
      isPhysicalCash: false,
      isElectronic: true,
      count: 1,
      totalBsS: 1500,
      totalUsd: 15,
    },
    {
      paymentMethodId: 1,
      paymentMethodName: 'Efectivo Bs.S',
      currencyCode: 'VES',
      isPhysicalCash: true,
      isElectronic: false,
      count: 1,
      totalBsS: 500,
      totalUsd: 5,
    },
  ],
  items: [
    {
      returnId: 11,
      returnNumber: 'DEV-2026-000042',
      saleId: 500,
      invoiceNumber: 123,
      createdAtUtc: '2026-12-11T05:30:57Z',
      paymentMethodId: 2,
      paymentMethodName: 'Transferencia',
      currencyCode: 'VES',
      isPhysicalCash: false,
      referenceNumber: 'REF-BANK-1',
      amountBsS: 1500,
      amountUsd: 15,
      cashierName: 'María Cajero',
      authorizedByUserName: 'Admin Supervisor',
    },
    {
      returnId: 12,
      returnNumber: 'DEV-2026-000043',
      saleId: 501,
      invoiceNumber: 124,
      createdAtUtc: '2026-12-11T06:00:00Z',
      paymentMethodId: 1,
      paymentMethodName: 'Efectivo Bs.S',
      currencyCode: 'VES',
      isPhysicalCash: true,
      referenceNumber: null,
      amountBsS: 500,
      amountUsd: 5,
      cashierName: 'Pedro Cajero',
      authorizedByUserName: null,
    },
  ],
};

describe('DailyClosureRefundsSection — separated Devoluciones / Reembolsos', () => {
  it('1. renders totals, physical/electronic subtotals, grouped methods and itemized DEV rows from refundsSummary', () => {
    const html = renderToString(
      <DailyClosureRefundsSection
        refundsSummary={summary}
        refundsByMethod={summary.byMethod}
        refundItems={summary.items}
        electronicRefunds={[{
          returnNumber: 'LEGACY-SHOULD-NOT-RENDER',
          paymentMethodName: 'Transferencia',
          currencyCode: 'VES',
          amountBsS: 1500,
          amountUsd: 15,
        }]}
      />
    );
    const text = textOf(html);

    assert.match(text, /Devoluciones \/ Reembolsos/);
    assert.match(text, /Total devoluciones/);
    assert.match(text, /Bs\.S 2\.000,00/);
    assert.match(text, /USD 20,00/);

    assert.match(text, /Físico: Bs\.S 500,00 · USD 5,00/);
    assert.match(text, /Electrónico: Bs\.S 1\.500,00 · USD 15,00/);

    // Grouped by payment method + currency + physical/electronic class.
    assert.match(text, /Transferencia Bs\.S 1\.500,00 Electrónico/);
    assert.match(text, /Efectivo Bs\.S Bs\.S 500,00 Físico/);

    // Itemized DEV rows with method, both amounts, reference, class tag, cashier/authorizer.
    assert.match(text, /DEV-2026-000042/);
    assert.match(text, /N° 000123/);
    assert.match(text, /REF-BANK-1/);
    assert.match(text, /María Cajero/);
    assert.match(text, /Admin Supervisor/);
    assert.match(text, /DEV-2026-000043/);
    assert.match(text, /Pedro Cajero/);

    const rows = [...stripHtmlComments(html).matchAll(/<tr[^>]*>([\s\S]*?)<\/tr>/g)]
      .map((match) => textOf(match[1]))
      .filter((row) => row.includes('DEV-'));
    assert.equal(rows.length, 2);
    const electronicRow = rows.find((row) => row.includes('DEV-2026-000042'));
    const physicalRow = rows.find((row) => row.includes('DEV-2026-000043'));
    assert.match(electronicRow, /Transferencia/);
    assert.match(electronicRow, /Electrónico/);
    assert.match(electronicRow, /Bs\.S 1\.500,00/);
    assert.match(electronicRow, /USD 15,00/);
    assert.match(electronicRow, /REF-BANK-1/);
    assert.match(physicalRow, /Físico/);
    assert.match(physicalRow, /Bs\.S 500,00/);
    assert.match(physicalRow, /USD 5,00/);

    // A present refundsSummary wins over the legacy electronicRefunds array (no duplication).
    assert.doesNotMatch(text, /LEGACY-SHOULD-NOT-RENDER/);
  });

  it('2. falls back to legacy electronicRefunds rows and derives totals/method grouping when refundsSummary is absent', () => {
    const legacyRow = {
      returnNumber: 'DEV-2026-000099',
      invoiceNumber: 77,
      createdAtUtc: '2026-12-11T05:30:57Z',
      refundPayoutMethodName: 'Pago Móvil',
      paymentMethodName: 'Pago Móvil',
      refundCurrencyCode: 'BS.S',
      currencyCode: 'BS.S',
      refundReferenceNumber: 'REF-99',
      referenceNumber: 'REF-99',
      refundedLocal: 500,
      refundedUsd: 10,
      amountBsS: 500,
      amountUsd: 10,
      cashierName: 'Ana Cajero',
      authorizedByUserName: 'Supervisor',
    };

    const html = renderToString(<DailyClosureRefundsSection electronicRefunds={[legacyRow]} />);
    const text = textOf(html);

    assert.match(text, /Devoluciones \/ Reembolsos/);
    assert.match(text, /Bs\.S 500,00/);
    assert.match(text, /USD 10,00/);
    assert.match(text, /Pago Móvil Bs\.S 500,00 Electrónico/);
    assert.match(text, /DEV-2026-000099/);
    assert.match(text, /REF-99/);
    assert.match(text, /Ana Cajero/);
    assert.match(text, /Supervisor/);
    assert.match(text, /Físico: Bs\.S 0,00 · USD 0,00/);
    assert.match(text, /Electrónico: Bs\.S 500,00 · USD 10,00/);

    const view = resolveRefundsView({ electronicRefunds: [legacyRow] });
    assert.equal(view.isEmpty, false);
    assert.equal(view.totalRefundsBsS, 500);
    assert.equal(view.totalRefundsUsd, 10);
    assert.equal(view.physicalRefundsBsS, 0);
    assert.equal(view.electronicRefundsBsS, 500);
    assert.equal(view.methods.length, 1);
    assert.equal(view.methods[0].isPhysicalCash, false);
    assert.equal(view.methods[0].isElectronic, true);
    assert.equal(view.methods[0].count, 1);
  });

  it('3. consumes top-level refundsByMethod/refundItems aliases and hides when there is no refund data', () => {
    const html = renderToString(
      <DailyClosureRefundsSection
        refundsByMethod={summary.byMethod}
        refundItems={summary.items}
      />
    );
    const text = textOf(html);
    assert.match(text, /Devoluciones \/ Reembolsos/);
    assert.match(text, /DEV-2026-000042/);
    assert.match(text, /Transferencia Bs\.S 1\.500,00 Electrónico/);
    assert.match(text, /Bs\.S 2\.000,00/);

    const aliased = resolveRefundsView({ refundsByMethod: summary.byMethod });
    assert.equal(aliased.totalRefundsBsS, 2000);
    assert.equal(aliased.physicalRefundsBsS, 500);
    assert.equal(aliased.electronicRefundsBsS, 1500);

    const item = normalizeRefundItem({
      returnNumber: 'DEV-1',
      paymentMethodName: 'Transferencia',
      currencyCode: 'USD',
      amount: 10,
      isPhysicalCash: true,
    });
    assert.equal(item.currencyCode, 'USD');
    assert.equal(item.amountUsd, 10);
    assert.equal(item.amountBsS, 0);
    assert.equal(item.isPhysicalCash, true);

    assert.equal(renderToString(<DailyClosureRefundsSection />), '');
    assert.equal(
      renderToString(
        <DailyClosureRefundsSection
          refundsSummary={{
            totalRefundsBsS: 0,
            totalRefundsUsd: 0,
            physicalRefundsBsS: 0,
            physicalRefundsUsd: 0,
            electronicRefundsBsS: 0,
            electronicRefundsUsd: 0,
            byMethod: [],
            items: [],
          }}
          electronicRefunds={[]}
        />
      ),
      ''
    );
  });
});
