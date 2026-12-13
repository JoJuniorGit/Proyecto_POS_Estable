import { formatDate, formatNumberEs, formatTime } from '../../utils/formatters';
import './ElectronicRefundsAudit.css';

/**
 * Wave 2 Money Refund (S2/S3): normalizes the landed electronic-refund rows.
 * The closure DTO (ElectronicRefundClosureDto) exposes primary fields plus aliases
 * (paymentMethodName, currencyCode, referenceNumber, amountBsS/amountUsd/amount,
 * createdAtUtc); sale-return summaries carry the refund* spellings. Both resolve here.
 */
export function toElectronicRefundRows(refunds) {
  if (!Array.isArray(refunds)) return [];
  return refunds
    .filter((row) => row && typeof row === 'object')
    .map((row) => {
      const currencyCode = row.refundCurrencyCode ?? row.currencyCode ?? null;
      const amountUsd = row.refundedUsd ?? row.amountUsd ?? null;
      const amountBsS = row.refundedLocal ?? row.amountBsS ?? null;
      const amount = row.amount
        ?? (String(currencyCode ?? '').toUpperCase() === 'USD' ? amountUsd : amountBsS);
      return {
        returnNumber: row.returnNumber ?? row.returnId ?? null,
        invoiceNumber: row.invoiceNumber ?? row.originalInvoiceNumber ?? null,
        createdAtUtc: row.createdAtUtc ?? row.createdAt ?? null,
        paymentMethodName: row.refundPayoutMethodName ?? row.paymentMethodName ?? null,
        currencyCode,
        referenceNumber: row.refundReferenceNumber ?? row.referenceNumber ?? null,
        amount,
        amountBsS,
        amountUsd,
        cashierName: row.cashierName ?? row.createdByUserName ?? null,
        authorizedByUserName: row.authorizedByUserName ?? null,
      };
    });
}

/**
 * Derives electronic (non-physical-cash) refund rows from a sale's return summaries.
 * Physical cash refunds and legacy rows without a payout snapshot are excluded.
 */
export function electronicRefundsFromReturns(returns) {
  if (!Array.isArray(returns)) return [];
  return toElectronicRefundRows(
    returns.filter((row) => row?.refundIsPhysicalCash === false && row?.refundPayoutMethodName != null)
  );
}

function formatRefundAmount(row) {
  const isUsd = String(row.currencyCode ?? '').toUpperCase() === 'USD';
  const symbol = isUsd ? '$' : 'Bs.S';
  const primary = `${symbol} ${formatNumberEs(row.amount ?? 0)}`;
  const secondaryValue = isUsd ? row.amountBsS : row.amountUsd;
  if (secondaryValue == null || Number(secondaryValue) === 0) return primary;
  const secondarySymbol = isUsd ? 'Bs.S' : '$';
  return `${primary} (${secondarySymbol} ${formatNumberEs(secondaryValue)})`;
}

/**
 * "Devoluciones electrónicas" audit sub-section (S2): a standalone surface fed only by
 * electronic refund rows. It never feeds physical drawer balances. Hidden when empty.
 */
export default function ElectronicRefundsAudit({ refunds }) {
  const rows = toElectronicRefundRows(refunds);
  if (rows.length === 0) return null;

  return (
    <section className="era-card" aria-label="Devoluciones electrónicas" data-testid="electronic-refunds-audit">
      <div className="era-head">
        <h3 className="era-title">Devoluciones electrónicas</h3>
        <span className="era-count" aria-live="polite">
          {rows.length} {rows.length === 1 ? 'registro' : 'registros'}
        </span>
      </div>
      <p className="era-note">Registro electrónico en turno · no afecta efectivo en caja</p>
      <div className="era-scroll">
        <table className="era-table">
          <thead>
            <tr>
              <th scope="col">DEVOLUCIÓN</th>
              <th scope="col">FACTURA</th>
              <th scope="col">FECHA / HORA</th>
              <th scope="col">MÉTODO</th>
              <th scope="col">REFERENCIA</th>
              <th scope="col" className="era-col-num">MONTO</th>
              <th scope="col">CAJERO</th>
              <th scope="col">SUPERVISOR</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((row, index) => (
              <tr key={row.returnNumber ?? `electronic-refund-${index}`}>
                <td className="era-num">{row.returnNumber ?? '—'}</td>
                <td className="era-num">
                  {row.invoiceNumber != null ? `N° ${String(row.invoiceNumber).padStart(6, '0')}` : '—'}
                </td>
                <td className="era-num">
                  {row.createdAtUtc ? `${formatDate(row.createdAtUtc)} · ${formatTime(row.createdAtUtc)}` : '—'}
                </td>
                <td>{row.paymentMethodName ?? '—'}</td>
                <td className="era-num">{row.referenceNumber ?? '—'}</td>
                <td className="era-col-num era-num era-amount">{formatRefundAmount(row)}</td>
                <td>{row.cashierName ?? '—'}</td>
                <td>{row.authorizedByUserName ?? '—'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}
