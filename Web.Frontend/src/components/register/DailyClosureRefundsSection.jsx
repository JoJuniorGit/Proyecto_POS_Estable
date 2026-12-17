import { formatDate, formatNumberEs, formatTime } from '../../utils/formatters';
import { displayCurrencyCode, normalizeCurrencyCode } from '../../utils/monetaryProfile';
import './DailyClosureRefundsSection.css';

function toAmount(value) {
  const num = Number(value);
  return Number.isFinite(num) ? num : 0;
}

function round2(value) {
  return Math.round((toAmount(value) + Number.EPSILON) * 100) / 100;
}

function isUsdCurrency(value) {
  return normalizeCurrencyCode(value) === 'USD';
}

function classifyRefund(row) {
  const isPhysicalCash = row?.isPhysicalCash === true;
  return {
    isPhysicalCash,
    isElectronic: row?.isElectronic != null ? row.isElectronic === true : !isPhysicalCash,
  };
}

/**
 * Normalizes one refund item coming from refundsSummary.items / refundItems or from the legacy
 * electronicRefunds rows (which share the closure contract with refund* aliases).
 */
export function normalizeRefundItem(row) {
  if (!row || typeof row !== 'object') return null;

  const rawCurrency = row.currencyCode ?? row.refundCurrencyCode ?? '';
  const currencyCode = normalizeCurrencyCode(rawCurrency) ?? '';
  const { isPhysicalCash, isElectronic } = classifyRefund(row);
  const rawAmount = toAmount(row.amount);
  let amountBsS = toAmount(row.amountBsS ?? row.refundedLocal ?? row.amountLocal);
  let amountUsd = toAmount(row.amountUsd ?? row.refundedUsd);

  if (amountBsS === 0 && amountUsd === 0 && rawAmount !== 0) {
    if (isUsdCurrency(currencyCode)) amountUsd = rawAmount;
    else amountBsS = rawAmount;
  }

  return {
    returnId: row.returnId ?? null,
    returnNumber: row.returnNumber ?? null,
    saleId: row.saleId ?? null,
    invoiceNumber: row.invoiceNumber ?? row.originalInvoiceNumber ?? null,
    createdAtUtc: row.createdAtUtc ?? row.createdAt ?? null,
    paymentMethodId: row.paymentMethodId ?? null,
    paymentMethodName: row.paymentMethodName ?? row.refundPayoutMethodName ?? null,
    currencyCode,
    isPhysicalCash,
    isElectronic,
    referenceNumber: row.referenceNumber ?? row.refundReferenceNumber ?? null,
    amountBsS,
    amountUsd,
    cashierName: row.cashierName ?? row.createdByUserName ?? null,
    authorizedByUserName: row.authorizedByUserName ?? null,
  };
}

export function normalizeRefundMethodRow(row) {
  if (!row || typeof row !== 'object') return null;

  const { isPhysicalCash, isElectronic } = classifyRefund(row);
  const currencyCode = normalizeCurrencyCode(row.currencyCode ?? row.refundCurrencyCode) ?? '';

  return {
    paymentMethodId: row.paymentMethodId ?? null,
    paymentMethodName: row.paymentMethodName ?? row.paymentMethod ?? null,
    currencyCode,
    isPhysicalCash,
    isElectronic,
    count: toAmount(row.count),
    totalBsS: toAmount(row.totalBsS ?? row.refundedLocal ?? row.amountBsS ?? row.totalLocal),
    totalUsd: toAmount(row.totalUsd ?? row.refundedUsd ?? row.amountUsd),
  };
}

function groupItemsByMethod(items) {
  const groups = new Map();
  for (const item of items) {
    const key = [
      item.paymentMethodId ?? '',
      item.paymentMethodName ?? '',
      item.currencyCode ?? '',
      item.isPhysicalCash ? 'physical' : 'electronic',
    ].join('|');
    if (!groups.has(key)) {
      groups.set(key, {
        paymentMethodId: item.paymentMethodId,
        paymentMethodName: item.paymentMethodName,
        currencyCode: item.currencyCode,
        isPhysicalCash: item.isPhysicalCash,
        isElectronic: !item.isPhysicalCash,
        count: 0,
        totalBsS: 0,
        totalUsd: 0,
      });
    }
    const group = groups.get(key);
    group.count += 1;
    group.totalBsS += item.amountBsS;
    group.totalUsd += item.amountUsd;
  }

  return [...groups.values()].map((group) => ({
    ...group,
    totalBsS: round2(group.totalBsS),
    totalUsd: round2(group.totalUsd),
  }));
}

function sumRows(rows, getter) {
  return round2(rows.reduce((sum, row) => sum + toAmount(getter(row)), 0));
}

function totalsFromRows(rows, bsSGetter, usdGetter) {
  const totalBsS = sumRows(rows, bsSGetter);
  const totalUsd = sumRows(rows, usdGetter);
  const physicalRows = rows.filter((row) => row.isPhysicalCash === true);
  const physicalBsS = sumRows(physicalRows, bsSGetter);
  const physicalUsd = sumRows(physicalRows, usdGetter);
  return {
    totalBsS,
    totalUsd,
    physicalBsS,
    physicalUsd,
    electronicBsS: round2(totalBsS - physicalBsS),
    electronicUsd: round2(totalUsd - physicalUsd),
  };
}

/**
 * Resolves the dedicated Devoluciones / Reembolsos view. It prefers the separated refundsSummary
 * contract (with top-level refundsByMethod/refundItems aliases) and falls back to legacy
 * electronicRefunds rows when the summary is absent or empty.
 */
export function resolveRefundsView({
  refundsSummary = null,
  refundsByMethod = null,
  refundItems = null,
  electronicRefunds = null,
} = {}) {
  const summary = refundsSummary && typeof refundsSummary === 'object' ? refundsSummary : null;
  const summaryByMethod = Array.isArray(summary?.byMethod) ? summary.byMethod : [];
  const summaryItemRows = Array.isArray(summary?.items) ? summary.items : [];
  const aliasByMethod = Array.isArray(refundsByMethod) ? refundsByMethod : [];
  const aliasItemRows = Array.isArray(refundItems) ? refundItems : [];

  const rawMethods = summaryByMethod.length > 0 ? summaryByMethod : aliasByMethod;
  const rawItems = summaryItemRows.length > 0 ? summaryItemRows : aliasItemRows;
  const summaryMethods = rawMethods.map(normalizeRefundMethodRow).filter(Boolean);
  const summaryItems = rawItems.map(normalizeRefundItem).filter(Boolean);
  const legacyItems = (Array.isArray(electronicRefunds) ? electronicRefunds : [])
    .map(normalizeRefundItem)
    .filter(Boolean)
    .map((item) => ({ ...item, isPhysicalCash: false, isElectronic: true }));

  const summaryTotals = [
    summary?.totalRefundsBsS,
    summary?.totalRefundsUsd,
    summary?.physicalRefundsBsS,
    summary?.physicalRefundsUsd,
    summary?.electronicRefundsBsS,
    summary?.electronicRefundsUsd,
  ].map(toAmount);
  const summaryHasData = summaryMethods.length > 0
    || summaryItems.length > 0
    || summaryTotals.some((value) => Math.abs(value) > 0.0001);

  if (!summaryHasData && legacyItems.length === 0) {
    return {
      isEmpty: true,
      totalRefundsBsS: 0,
      totalRefundsUsd: 0,
      physicalRefundsBsS: 0,
      physicalRefundsUsd: 0,
      electronicRefundsBsS: 0,
      electronicRefundsUsd: 0,
      methods: [],
      items: [],
    };
  }

  if (!summaryHasData) {
    const totals = totalsFromRows(legacyItems, (item) => item.amountBsS, (item) => item.amountUsd);
    return {
      isEmpty: false,
      totalRefundsBsS: totals.totalBsS,
      totalRefundsUsd: totals.totalUsd,
      physicalRefundsBsS: 0,
      physicalRefundsUsd: 0,
      electronicRefundsBsS: totals.totalBsS,
      electronicRefundsUsd: totals.totalUsd,
      methods: groupItemsByMethod(legacyItems),
      items: legacyItems,
    };
  }

  const items = summaryItems.length > 0 ? summaryItems : legacyItems;
  const methods = summaryMethods.length > 0 ? summaryMethods : groupItemsByMethod(items);
  const itemTotals = totalsFromRows(items, (item) => item.amountBsS, (item) => item.amountUsd);
  const methodTotals = totalsFromRows(methods, (row) => row.totalBsS, (row) => row.totalUsd);
  const baseTotals = items.length > 0 ? itemTotals : methodTotals;
  const pick = (value, fallback) => {
    if (value === null || value === undefined) return fallback;
    const num = Number(value);
    return Number.isFinite(num) ? num : fallback;
  };

  return {
    isEmpty: false,
    totalRefundsBsS: pick(summary?.totalRefundsBsS, baseTotals.totalBsS),
    totalRefundsUsd: pick(summary?.totalRefundsUsd, baseTotals.totalUsd),
    physicalRefundsBsS: pick(summary?.physicalRefundsBsS, baseTotals.physicalBsS),
    physicalRefundsUsd: pick(summary?.physicalRefundsUsd, baseTotals.physicalUsd),
    electronicRefundsBsS: pick(summary?.electronicRefundsBsS, baseTotals.electronicBsS),
    electronicRefundsUsd: pick(summary?.electronicRefundsUsd, baseTotals.electronicUsd),
    methods,
    items,
  };
}

function formatBsSAmount(value) {
  return `Bs.S ${formatNumberEs(value, 2)}`;
}

function formatUsdAmount(value) {
  return `USD ${formatNumberEs(value, 2)}`;
}

function refundClassLabel(row) {
  return row?.isPhysicalCash === true ? 'Físico' : 'Electrónico';
}

function refundClassClassName(row) {
  return row?.isPhysicalCash === true
    ? 'dcr-tag dcr-tag--physical'
    : 'dcr-tag dcr-tag--electronic';
}

function methodCurrencyLabel(method) {
  return displayCurrencyCode(method.currencyCode) || method.currencyCode || '';
}

function methodNativeAmount(method) {
  return isUsdCurrency(method.currencyCode)
    ? formatNumberEs(method.totalUsd, 2)
    : formatNumberEs(method.totalBsS, 2);
}

function methodSecondaryAmount(method) {
  if (isUsdCurrency(method.currencyCode)) {
    return Math.abs(toAmount(method.totalBsS)) > 0.0001 ? formatBsSAmount(method.totalBsS) : '';
  }
  return Math.abs(toAmount(method.totalUsd)) > 0.0001 ? formatUsdAmount(method.totalUsd) : '';
}

function formattedDate(value) {
  if (!value) return '—';
  const datePart = formatDate(value);
  const timePart = formatTime(value);
  if (datePart === '-') return '—';
  return timePart ? `${datePart} · ${timePart}` : datePart;
}

/**
 * Dedicated Devoluciones / Reembolsos section for Daily Closure (preview, close response and
 * historical/current Z reports). It only renders refund audit data and never feeds incoming
 * payment/drawer rows.
 */
export default function DailyClosureRefundsSection({
  refundsSummary = null,
  refundsByMethod = null,
  refundItems = null,
  electronicRefunds = null,
}) {
  const view = resolveRefundsView({
    refundsSummary,
    refundsByMethod,
    refundItems,
    electronicRefunds,
  });
  if (view.isEmpty) return null;

  const methodCount = view.methods.reduce((sum, method) => sum + (toAmount(method.count) || 0), 0);
  const recordCount = view.items.length || methodCount;

  return (
    <section className="dcr-card" aria-label="Devoluciones / Reembolsos" data-testid="daily-closure-refunds">
      <div className="dcr-head">
        <h3 className="dcr-title">Devoluciones / Reembolsos</h3>
        <span className="dcr-count" aria-live="polite">
          {recordCount} {recordCount === 1 ? 'registro' : 'registros'}
        </span>
      </div>
      <p className="dcr-note">Registro de devoluciones del turno separado de los pagos recibidos.</p>

      <div className="dcr-totals" data-testid="refund-totals">
        <div className="dcr-total-primary">
          <span className="dcr-total-label">Total devoluciones</span>
          <span className="dcr-total-amount" data-testid="refund-total-bss">{formatBsSAmount(view.totalRefundsBsS)}</span>
          <span className="dcr-total-amount" data-testid="refund-total-usd">{formatUsdAmount(view.totalRefundsUsd)}</span>
        </div>
        <div className="dcr-subtotals">
          <span data-testid="refund-physical-total">
            Físico: {formatBsSAmount(view.physicalRefundsBsS)} · {formatUsdAmount(view.physicalRefundsUsd)}
          </span>
          <span data-testid="refund-electronic-total">
            Electrónico: {formatBsSAmount(view.electronicRefundsBsS)} · {formatUsdAmount(view.electronicRefundsUsd)}
          </span>
        </div>
      </div>

      {view.methods.length > 0 && (
        <div className="dcr-methods" data-testid="refund-methods">
          <h4 className="dcr-subtitle">Por método de pago</h4>
          <ul className="dcr-method-list">
            {view.methods.map((method, index) => {
              const currencyLabel = methodCurrencyLabel(method);
              const secondaryAmount = methodSecondaryAmount(method);
              return (
                <li
                  key={`${method.paymentMethodId ?? 'method'}-${method.currencyCode || 'currency'}-${method.isPhysicalCash ? 'p' : 'e'}-${index}`}
                  className="dcr-method-row"
                  data-testid="refund-method-row"
                >
                  <span className="dcr-method-name">{method.paymentMethodName ?? 'Método no especificado'}</span>
                  {currencyLabel && <span className="dcr-method-currency">{currencyLabel}</span>}
                  <span className="dcr-method-amount dcr-num">{methodNativeAmount(method)}</span>
                  <span className={refundClassClassName(method)}>{refundClassLabel(method)}</span>
                  {secondaryAmount && <span className="dcr-method-secondary">({secondaryAmount})</span>}
                  {method.count > 0 && (
                    <span className="dcr-method-count">
                      · {method.count} {method.count === 1 ? 'registro' : 'registros'}
                    </span>
                  )}
                </li>
              );
            })}
          </ul>
        </div>
      )}

      {view.items.length > 0 && (
        <div className="dcr-items" data-testid="refund-items">
          <h4 className="dcr-subtitle">Detalle de devoluciones</h4>
          <div className="dcr-scroll">
            <table className="dcr-table">
              <thead>
                <tr>
                  <th scope="col">DEVOLUCIÓN</th>
                  <th scope="col">FACTURA</th>
                  <th scope="col">FECHA / HORA</th>
                  <th scope="col">MÉTODO</th>
                  <th scope="col">CLASE</th>
                  <th scope="col" className="dcr-col-num">MONTO</th>
                  <th scope="col">REFERENCIA</th>
                  <th scope="col">CAJERO</th>
                  <th scope="col">AUTORIZADOR</th>
                </tr>
              </thead>
              <tbody>
                {view.items.map((item, index) => (
                  <tr key={item.returnId ?? item.returnNumber ?? `refund-item-${index}`} data-testid="refund-item-row">
                    <td className="dcr-num">{item.returnNumber ?? '—'}</td>
                    <td className="dcr-num">
                      {item.invoiceNumber != null ? `N° ${String(item.invoiceNumber).padStart(6, '0')}` : '—'}
                    </td>
                    <td className="dcr-num">{formattedDate(item.createdAtUtc)}</td>
                    <td>{item.paymentMethodName ?? '—'}</td>
                    <td>
                      <span className={refundClassClassName(item)}>{refundClassLabel(item)}</span>
                    </td>
                    <td className="dcr-col-num dcr-num">
                      <div className="dcr-item-amount">{formatBsSAmount(item.amountBsS)}</div>
                      <div className="dcr-item-amount dcr-item-amount--secondary">{formatUsdAmount(item.amountUsd)}</div>
                    </td>
                    <td className="dcr-num">{item.referenceNumber ?? '—'}</td>
                    <td>{item.cashierName ?? '—'}</td>
                    <td>{item.authorizedByUserName ?? '—'}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}
    </section>
  );
}
