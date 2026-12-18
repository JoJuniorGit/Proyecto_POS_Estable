// 8.211-T4b2b2a (S9): las etiquetas del historial se resuelven desde el perfil activo. En Dual
// se muestran primaria y local; en Single sólo la primaria (sin tasa ni línea USD).
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import HistoryPage, {
  HistoryChangeBreakdown,
  buildHistoryDetailModel,
  resolveHistoryCurrencyLabels,
  resolveHistorySaleStatus,
} from './HistoryPage.jsx';
import { AuthProvider } from '../context/AuthContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'HistoryPage.jsx'), 'utf-8');

globalThis.sessionStorage = {
  getItem: () => JSON.stringify({ id: 1, name: 'Cashier Test', cedula: 'V-1', role: 'Cashier' }),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

const DUAL_USD_COP = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'COP',
  secondaryCurrencySymbol: 'COP',
  isConfigured: true,
};

const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

const SINGLE_COP = {
  mode: 'Single',
  primaryCurrencyCode: 'COP',
  primaryCurrencySymbol: 'COP',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

describe('HistoryPage — perfil monetario [8.211-T4b2b2a]', () => {
  it('1. Dual USD/COP shows USD primary and COP local with the applied rate label', () => {
    const labels = resolveHistoryCurrencyLabels(DUAL_USD_COP);

    assert.strictEqual(labels.isDual, true);
    assert.strictEqual(labels.primaryCurrencyLabel, 'USD');
    assert.strictEqual(labels.localCurrencyLabel, 'COP');
    assert.strictEqual(labels.showPrimaryAmount, true);
    assert.strictEqual(labels.showRate, true);
    assert.strictEqual(labels.rateLabel, 'COP / USD');
  });

  it('2. Single COP collapses to the primary and hides the USD line and rate', () => {
    const labels = resolveHistoryCurrencyLabels(SINGLE_COP);

    assert.strictEqual(labels.isDual, false);
    assert.strictEqual(labels.primaryCurrencyLabel, 'COP');
    assert.strictEqual(labels.localCurrencyLabel, 'COP');
    assert.strictEqual(labels.showPrimaryAmount, false);
    assert.strictEqual(labels.showRate, false);
    assert.strictEqual(labels.rateLabel, null);
  });

  it('3. Dual USD/VES keeps the Bs.S presentation label', () => {
    const labels = resolveHistoryCurrencyLabels(DUAL_USD_VES);

    assert.strictEqual(labels.localCurrencyLabel, 'Bs.S');
    assert.strictEqual(labels.primaryCurrencyLabel, 'USD');
  });

  it('4. render paths no longer hardcode Total Bs.S / Total USD labels', () => {
    assert.doesNotMatch(source, /Total Bs\.S/);
    assert.doesNotMatch(source, /Total USD/);
    assert.match(source, /localCurrencyLabel/);
    assert.match(source, /primaryCurrencyLabel/);
    assert.match(source, /formatSecondary/);
    assert.match(source, /formatPrimary/);
  });

  it('5. uses the shared order detail modal and removed the inline expansion', () => {
    assert.match(source, /import OrderDetailModal from '\.\.\/components\/shared\/OrderDetailModal'/);
    assert.match(source, /<OrderDetailModal/);
    assert.doesNotMatch(source, /hist-detail-row|hist-detail-cell|toggleExpand|expandedSaleId/);
  });

  it('6. projects the history detail to the shared order detail contract', () => {
    const sale = {
      id: 1,
      invoiceNumber: 290,
      date: '2026-11-26T09:52:00.000Z',
      totalBsS: 400,
      totalUSD: 10,
      appliedRate: 40,
      status: 'Completed',
      customerName: 'Ana Pérez',
      customerCedula: 'V-12345678',
      cashierName: 'Cajero Test',
    };
    const detail = {
      ...sale,
      items: [{ id: 7, productName: 'Harina PAN 1Kg', quantity: 2, unitPrice: 1.5, unitPriceBsS: 60, subtotalBsS: 120 }],
      payments: [{ methodName: 'Efectivo', amountBsS: 400, reference: 'REF-1' }],
    };

    const model = buildHistoryDetailModel(sale, detail, { fallbackRate: 40 });

    assert.equal(model.title, 'Factura N° 000290');
    assert.equal(model.customerName, 'Ana Pérez');
    assert.equal(model.customerDocument, 'V-12345678');
    assert.equal(model.operatorName, 'Cajero Test');
    assert.equal(model.items[0].unitPriceLocal, 60);
    assert.equal(model.items[0].unitPricePrimary, 1.5);
    assert.equal(model.items[0].subtotalPrimary, 3);
    assert.equal(model.payments[0].methodName, 'Efectivo');
    assert.equal(model.payments[0].amountPrimary, 10);
    assert.equal(model.rateValue, 40);
    assert.equal(model.primaryTotal, 10);
    assert.equal(model.localTotal, 400);
    assert.equal(model.statusLabel, 'Completada');
    assert.equal(model.statusTone, 'success');
    assert.equal(model.isLoading, false);
  });

  it('7. maps loading/error states and history statuses', () => {
    const sale = { id: 1, invoiceNumber: 290, totalBsS: 0, appliedRate: 40 };

    assert.equal(buildHistoryDetailModel(sale, null, { isLoading: true }).isLoading, true);
    assert.equal(buildHistoryDetailModel(sale, null, { errorMessage: 'No se pudo' }).errorMessage, 'No se pudo');
    assert.deepEqual(resolveHistorySaleStatus({ status: 'Cancelled' }), { code: 'cancelled', label: 'Anulada', tone: 'danger' });
    assert.deepEqual(resolveHistorySaleStatus({ status: 'OnHold' }), { code: 'onhold', label: 'En Espera', tone: 'warning' });
    assert.deepEqual(resolveHistorySaleStatus({ status: 'Pending' }), { code: 'pending', label: 'Pendiente', tone: 'warning' });
    assert.deepEqual(resolveHistorySaleStatus({ status: 'Completed' }), { code: 'completed', label: 'Completada', tone: 'success' });
  });

  it('8. mounts without throwing when the cached profile is Dual USD/COP', () => {
    const storage = new Map([['monetary_profile_client', JSON.stringify(DUAL_USD_COP)]]);
    globalThis.localStorage = {
      getItem: (key) => (storage.has(key) ? storage.get(key) : null),
      setItem: () => {},
      removeItem: () => {},
      clear: () => {},
    };
    globalThis.window = { localStorage: globalThis.localStorage };

    let html = '';
    assert.doesNotThrow(() => {
      html = renderToString(
        <AuthProvider>
          <ExchangeRateProvider>
            <HistoryPage />
          </ExchangeRateProvider>
        </AuthProvider>
      );
    });
    assert.match(html, /Buscar \(Factura \/ Cliente \/ Cajero\)/);
    assert.doesNotMatch(html, /Historial de Ventas/);
    assert.doesNotMatch(html, /Total Bs\.S/);
  });

  it('9. projects the credit condition and snapshot balance into the detail model', () => {
    const sale = {
      id: 5,
      invoiceNumber: 302,
      date: '2026-12-10T15:00:00.000Z',
      totalBsS: 500,
      totalUSD: 10,
      appliedRate: 50,
      status: 'Completed',
    };
    const detail = {
      ...sale,
      isCredit: true,
      creditStatus: 'Parcial',
      creditBalanceUSD: 3.5,
      creditBalanceBsS: 175,
    };

    const model = buildHistoryDetailModel(sale, detail);

    assert.equal(model.creditBadgeLabel, 'Crédito');
    assert.equal(model.creditStatusLabel, 'Parcial');
    assert.equal(model.creditBalanceLocal, 175);
    assert.equal(model.creditBalancePrimary, 3.5);

    const cashModel = buildHistoryDetailModel(sale, { ...sale, isCredit: false });
    assert.equal(cashModel.creditBadgeLabel, null);
    assert.equal(cashModel.creditStatusLabel, null);
  });

  it('11. projects persisted change legs and totals into the detail model and falls back when absent', () => {
    const sale = {
      id: 8,
      invoiceNumber: 310,
      date: '2026-12-10T15:00:00.000Z',
      totalBsS: 900,
      totalUSD: 9,
      appliedRate: 100,
      status: 'Completed',
    };
    const detail = {
      ...sale,
      payments: [{ methodName: 'Efectivo USD', amountBsS: 1000, reference: 'USD-1' }],
      changeLegs: [
        { methodName: 'Efectivo USD', currencyCode: 'USD', amountBsS: 50, amountUSD: 0.5, reference: 'CHG-USD', isCash: true },
        { methodName: 'Pago Móvil', currencyCode: 'VES', amountBsS: 50, amountUSD: 0.5, reference: 'PM-12345', isCash: false },
      ],
      totalChangeBsS: 100,
      totalChangeUSD: 1,
    };

    const model = buildHistoryDetailModel(sale, detail);

    assert.strictEqual(model.hasChangeBreakdown, true);
    assert.strictEqual(model.changeLegs.length, 2);
    assert.strictEqual(model.changeLegs[0].methodName, 'Efectivo USD');
    assert.strictEqual(model.changeLegs[0].isCash, true);
    assert.strictEqual(model.changeLegs[0].amountUSD, 0.5);
    assert.strictEqual(model.changeLegs[1].isCash, false);
    assert.strictEqual(model.changeLegs[1].reference, 'PM-12345');
    assert.strictEqual(model.totalChangeBsS, 100);
    assert.strictEqual(model.totalChangeUSD, 1);
    assert.strictEqual(model.receivedTotalLocal, 1000);
    assert.strictEqual(model.receivedTotalPrimary, 10);
    // Recibido conserva los pagos brutos existentes sin mezclar las piernas de vuelto.
    assert.strictEqual(model.payments.length, 1);
    assert.strictEqual(model.payments[0].amountLocal, 1000);

    const noChange = buildHistoryDetailModel(sale, {
      ...sale,
      payments: [{ methodName: 'Efectivo', amountBsS: 900 }],
    });
    assert.strictEqual(noChange.hasChangeBreakdown, false);
    assert.deepStrictEqual(noChange.changeLegs, []);
    assert.strictEqual(noChange.totalChangeBsS, 0);
    assert.strictEqual(noChange.totalChangeUSD, 0);
    assert.strictEqual(
      renderToString(<HistoryChangeBreakdown detail={noChange} />).replace(/<!-- -->/g, ''),
      ''
    );
  });

  it('12. renders Recibido, Vuelto entregado (method/reference/kind) and Total Factura in the breakdown', () => {
    const sale = {
      id: 8,
      invoiceNumber: 310,
      date: '2026-12-10T15:00:00.000Z',
      totalBsS: 900,
      totalUSD: 9,
      appliedRate: 100,
      status: 'Completed',
    };
    const detail = {
      ...sale,
      payments: [{ methodName: 'Efectivo USD', amountBsS: 1000, reference: 'USD-1' }],
      changeLegs: [
        { methodName: 'Efectivo USD', currencyCode: 'USD', amountBsS: 50, amountUSD: 0.5, reference: 'CHG-USD', isCash: true },
        { methodName: 'Pago Móvil', currencyCode: 'VES', amountBsS: 50, amountUSD: 0.5, reference: 'PM-12345', isCash: false },
      ],
      totalChangeBsS: 100,
      totalChangeUSD: 1,
    };
    const model = buildHistoryDetailModel(sale, detail);
    const html = renderToString(
      <HistoryChangeBreakdown
        detail={model}
        isDual
        formatPrimary={(value) => `USD ${Number(value).toFixed(2)}`}
        formatSecondary={(value) => `Bs.S ${Number(value).toFixed(2)}`}
      />
    ).replace(/<!-- -->/g, '');

    assert.match(html, /Recibido/);
    assert.match(html, /Vuelto entregado/);
    assert.match(html, /Total Factura/);
    assert.match(html, /Efectivo USD/);
    assert.match(html, /Pago Móvil/);
    assert.match(html, /CHG-USD/);
    assert.match(html, /PM-12345/);
    assert.match(html, /Efectivo/);
    assert.match(html, /Electrónico/);
    assert.match(html, /USD 10\.00/);
    assert.match(html, /Bs\.S 1000\.00/);
    assert.match(html, /Bs\.S 100\.00/);
    assert.match(html, /Bs\.S 900\.00/);
    assert.match(source, /lockBanner=\{detailModalModel\?\.hasChangeBreakdown \? \(/);
    assert.match(source, /<HistoryChangeBreakdown/);
  });

  it('13. projects the rounding adjustment and final paid snapshot for the detail modal', () => {
    const sale = {
      id: 15,
      invoiceNumber: 315,
      date: '2026-12-10T15:00:00.000Z',
      totalBsS: 763,
      totalUSD: 0.81,
      appliedRate: 940,
      status: 'Completed',
      finalPaidAmountBsS: 757,
      roundingAdjustment: -6,
    };
    const model = buildHistoryDetailModel(sale, sale);
    assert.strictEqual(model.hasRoundingAdjustment, true);
    assert.strictEqual(model.roundingAdjustment, -6);
    assert.strictEqual(model.roundingAdjustmentLabel, 'Ajuste de redondeo');
    assert.strictEqual(model.finalPaidAmountBsS, 757);
    assert.strictEqual(model.finalPaidAmountLabel, 'Pago final');
    assert.strictEqual(model.localTotal, 763);

    const zero = buildHistoryDetailModel({ ...sale, roundingAdjustment: 0 }, { ...sale, roundingAdjustment: 0 });
    assert.strictEqual(zero.hasRoundingAdjustment, false);

    const credit = buildHistoryDetailModel({ ...sale, isCredit: true }, { ...sale, isCredit: true });
    assert.strictEqual(credit.isCredit, true);
    assert.strictEqual(credit.hasRoundingAdjustment, false);
    assert.strictEqual(credit.roundingAdjustment, 0);
  });

  it('14. excludes credit sales from period roundingLocal and hides rounding labels on credit rows', () => {
    assert.match(source, /roundingLocal: accumulator\.roundingLocal \+ \(sale\.isCredit \? 0 : \(Number\(sale\.roundingAdjustment\) \|\| 0\)\)/);
    assert.match(source, /!sale\.isCredit && Number\(sale\.roundingAdjustment\) !== 0/);
    assert.match(source, /visibleSales\.some\(\(sale\) => !sale\.isCredit\)/);
  });

  it('10. keeps the sale condition filter wired to the server and the compact credit pill', () => {
    assert.match(source, /id="hist-sale-condition"/);
    assert.match(source, /<option value="all">Todas<\/option>/);
    assert.match(source, /<option value="cash">Contado<\/option>/);
    assert.match(source, /<option value="credit">Crédito<\/option>/);
    assert.match(source, /hist-credit-pill/);
    assert.match(source, /setSaleCondition\('all'\)/);
    assert.match(
      source,
      /getSalesHistory\(currentPage, PAGE_SIZE, startDate, endDate, debouncedSearch, controller\.signal, saleCondition\)/,
    );
  });
});
