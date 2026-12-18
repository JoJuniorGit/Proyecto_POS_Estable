import { useEffect, useState } from 'react';
import { AlertCircle } from 'lucide-react';
import { useAuth } from '../../context/AuthContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { normalizeRole } from '../../navigation/roleViews';
import { resolveLocalCurrencyProfile } from './registerFormLogic';
import {
  getDailyClosureCashierBreakdown,
  getDailyClosureCashierBreakdownByDate,
} from '../../services/shiftApi';

/**
 * Model A (S4): Admin-only per-user breakdown of a daily closure.
 * The server owns the attribution math and the invariant
 * sum(users) + unattributed === storeGrandTotal; this view only renders it.
 */

const INVOICE_ROUNDING_FIELDS = [
  'grossInvoiceSalesLocal', 'grossInvoiceSalesUsd',
  'roundingGainLocal', 'roundingGainUsd',
  'roundingShortfallLocal', 'roundingShortfallUsd',
  'netRoundingAdjustmentLocal', 'netRoundingAdjustmentUsd',
];

const AMOUNT_FIELDS = [
  'grossSalesLocal', 'grossSalesUsd', 'collectionsLocal', 'collectionsUsd',
  'returnsLocal', 'returnsUsd', 'pettyCashLocal', 'pettyCashUsd',
  'netExpectedLocal', 'netExpectedUsd',
  ...INVOICE_ROUNDING_FIELDS,
];

export function hasInvoiceRoundingFields(row) {
  if (!row || typeof row !== 'object') return false;
  return INVOICE_ROUNDING_FIELDS.some(
    (field) => row[field] !== undefined && row[field] !== null,
  );
}

function formatSignedAmount(value, formatter) {
  const numeric = Number(value) || 0;
  if (numeric === 0) return formatter(0);
  return `${numeric < 0 ? '-' : '+'}${formatter(Math.abs(numeric))}`;
}

export function hasNonZeroBreakdownAmounts(row) {
  if (!row || typeof row !== 'object') return false;
  if (AMOUNT_FIELDS.some((field) => (Number(row[field]) || 0) !== 0)) return true;
  if ((Number(row.salesCount) || 0) !== 0 || (Number(row.returnsCount) || 0) !== 0) return true;
  const methods = Array.isArray(row.methodBreakdown) ? row.methodBreakdown : [];
  return methods.some((method) => (Number(method?.expectedAmount) || 0) !== 0);
}

function defaultFormatAmount(value) {
  return Number(value || 0).toFixed(2);
}

function BreakdownRow({ row, formatLocal, formatUsd, showUsd = true }) {
  const name = row?.cashierName || 'Sin atribuir';
  const cedula = row?.cashierCedula;
  const methods = Array.isArray(row?.methodBreakdown) ? row.methodBreakdown : [];
  const formatMethodAmount = (method) => {
    const currency = String(method?.currencyCode || '').trim().toUpperCase();
    return currency === 'USD' ? formatUsd(method?.expectedAmount) : formatLocal(method?.expectedAmount);
  };
  const hasRoundingSummary = hasInvoiceRoundingFields(row);
  const collectedLocal = (Number(row?.grossInvoiceSalesLocal) || 0)
    + (Number(row?.netRoundingAdjustmentLocal) || 0);

  return (
    <>
      <tr>
        <td className="font-bold text-nowrap">
          <div>{name}</div>
          {cedula && <div className="text-xs text-muted font-mono">{cedula}</div>}
        </td>
        <td className="text-right font-mono text-nowrap">
          {Number(row?.salesCount) || 0} · {formatLocal(row?.grossSalesLocal)}
          {showUsd && <> · {formatUsd(row?.grossSalesUsd)}</>}
          {hasRoundingSummary && (
            <div className="text-xs text-muted" data-testid="breakdown-row-rounding-summary">
              Facturado: {formatLocal(row?.grossInvoiceSalesLocal)}
              {' · '}Ajustes: {formatSignedAmount(row?.netRoundingAdjustmentLocal, formatLocal)}
              {' · '}Facturado neto de redondeo: {formatLocal(collectedLocal)}
            </div>
          )}
        </td>
        <td className="text-right font-mono text-nowrap">
          {formatLocal(row?.collectionsLocal)}
          {showUsd && <> · {formatUsd(row?.collectionsUsd)}</>}
        </td>
        <td className="text-right font-mono text-nowrap">
          {Number(row?.returnsCount) || 0} · {formatLocal(row?.returnsLocal)}
          {showUsd && <> · {formatUsd(row?.returnsUsd)}</>}
        </td>
        <td className="text-right font-mono text-nowrap">
          {formatLocal(row?.pettyCashLocal)}
          {showUsd && <> · {formatUsd(row?.pettyCashUsd)}</>}
        </td>
        <td className="text-right font-mono font-bold text-nowrap">
          {formatLocal(row?.netExpectedLocal)}
          {showUsd && <> · {formatUsd(row?.netExpectedUsd)}</>}
        </td>
      </tr>
      {methods.length > 0 && (
        <tr>
          <td colSpan={6} className="text-xs text-muted">
            {methods.map((method, index) => (
              <span key={`${method?.paymentMethod || 'method'}-${method?.currencyCode || ''}-${index}`}>
                {index > 0 ? ' · ' : ''}
                {method?.paymentMethod} ({method?.currencyCode}): {formatMethodAmount(method)}
              </span>
            ))}
          </td>
        </tr>
      )}
    </>
  );
}

export function DailyClosureCashierBreakdownView({
  breakdown,
  formatLocal = defaultFormatAmount,
  formatUsd = defaultFormatAmount,
  showUsd = true,
}) {
  if (!breakdown || typeof breakdown !== 'object') return null;

  const users = Array.isArray(breakdown.users) ? breakdown.users : [];
  const unattributed = breakdown.unattributed;
  const showUnattributed = hasNonZeroBreakdownAmounts(unattributed);
  const grandTotal = breakdown.storeGrandTotal;
  const showRoundingSummary = hasInvoiceRoundingFields(grandTotal);
  const collectedLocal = (Number(grandTotal?.grossInvoiceSalesLocal) || 0)
    + (Number(grandTotal?.netRoundingAdjustmentLocal) || 0);
  const collectedUsd = (Number(grandTotal?.grossInvoiceSalesUsd) || 0)
    + (Number(grandTotal?.netRoundingAdjustmentUsd) || 0);

  return (
    <section aria-labelledby="daily-closure-breakdown-title" className="border rounded p-3 mb-4">
      <h3 id="daily-closure-breakdown-title" className="font-bold text-sm mb-2">
        Desglose por Usuario y Total General de Tienda
      </h3>
      {typeof breakdown.observation === 'string' && breakdown.observation.trim().length > 0 && (
        <div className="alert alert-warning text-sm p-2 mb-2" data-testid="daily-closure-breakdown-observation">
          <strong>Observación de diferencia:</strong> {breakdown.observation}
        </div>
      )}
      {showRoundingSummary && (
        <div className="border rounded p-2 mb-2 text-sm" data-testid="daily-closure-breakdown-rounding-summary">
          <span>
            <strong>Facturado:</strong> {formatLocal(grandTotal?.grossInvoiceSalesLocal)}
            {showUsd && <> · {formatUsd(grandTotal?.grossInvoiceSalesUsd)}</>}
          </span>
          {' · '}
          <span>
            <strong>Ajustes de Redondeo:</strong>{' '}
            {formatSignedAmount(grandTotal?.netRoundingAdjustmentLocal, formatLocal)}
            {showUsd && <> · {formatSignedAmount(grandTotal?.netRoundingAdjustmentUsd, formatUsd)}</>}
            <span className="text-xs text-muted">
              {' '}(Ganancia: +{formatLocal(grandTotal?.roundingGainLocal)} / Faltante: -{formatLocal(grandTotal?.roundingShortfallLocal)})
            </span>
          </span>
          {' · '}
          <span>
            <strong>Facturado neto de redondeo:</strong> {formatLocal(collectedLocal)}
            {showUsd && <> · {formatUsd(collectedUsd)}</>}
          </span>
        </div>
      )}
      <div className="overflow-x-auto border rounded custom-scrollbar">
        <table className="cart-table">
          <thead>
            <tr>
              <th className="text-nowrap">Usuario</th>
              <th className="text-right text-nowrap">Ventas</th>
              <th className="text-right text-nowrap">Cobros</th>
              <th className="text-right text-nowrap">Devoluciones</th>
              <th className="text-right text-nowrap">Caja chica</th>
              <th className="text-right text-nowrap">Neto esperado</th>
            </tr>
          </thead>
          <tbody>
            {users.map((row, index) => (
              <BreakdownRow
                key={row?.userId ?? row?.cashierCedula ?? index}
                row={row}
                formatLocal={formatLocal}
                formatUsd={formatUsd}
                showUsd={showUsd}
              />
            ))}
            {showUnattributed && (
              <BreakdownRow
                row={unattributed}
                formatLocal={formatLocal}
                formatUsd={formatUsd}
                showUsd={showUsd}
              />
            )}
          </tbody>
          {grandTotal && typeof grandTotal === 'object' && (
            <tfoot>
              <tr>
                <th scope="row" className="text-nowrap">
                  <strong>Total General de Tienda</strong>
                </th>
                <td className="text-right font-mono font-bold text-nowrap">
                  <strong>
                    {formatLocal(grandTotal.grossSalesLocal)}
                    {showUsd && <> · {formatUsd(grandTotal.grossSalesUsd)}</>}
                  </strong>
                </td>
                <td className="text-right font-mono font-bold text-nowrap">
                  <strong>
                    {formatLocal(grandTotal.collectionsLocal)}
                    {showUsd && <> · {formatUsd(grandTotal.collectionsUsd)}</>}
                  </strong>
                </td>
                <td className="text-right font-mono font-bold text-nowrap">
                  <strong>
                    {formatLocal(grandTotal.returnsLocal)}
                    {showUsd && <> · {formatUsd(grandTotal.returnsUsd)}</>}
                  </strong>
                </td>
                <td className="text-right font-mono font-bold text-nowrap">
                  <strong>
                    {formatLocal(grandTotal.pettyCashLocal)}
                    {showUsd && <> · {formatUsd(grandTotal.pettyCashUsd)}</>}
                  </strong>
                </td>
                <td className="text-right font-mono font-bold text-nowrap">
                  <strong>
                    {formatLocal(grandTotal.netExpectedLocal)}
                    {showUsd && <> · {formatUsd(grandTotal.netExpectedUsd)}</>}
                  </strong>
                </td>
              </tr>
            </tfoot>
          )}
        </table>
      </div>
    </section>
  );
}

export default function DailyClosureCashierBreakdown({ closureId = null, date = null }) {
  const { user } = useAuth();
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual } = resolveLocalCurrencyProfile(profile);
  const isAdmin = normalizeRole(user?.role) === 'Admin';
  const [breakdown, setBreakdown] = useState(null);
  const [error, setError] = useState(null);

  useEffect(() => {
    if (!isAdmin || (!closureId && !date)) {
      setBreakdown(null);
      return undefined;
    }

    let cancelled = false;
    (async () => {
      try {
        const data = closureId
          ? await getDailyClosureCashierBreakdown(closureId)
          : await getDailyClosureCashierBreakdownByDate(date);
        if (!cancelled) {
          setBreakdown(data);
          setError(null);
        }
      } catch (err) {
        if (!cancelled) {
          console.warn('[DailyClosureCashierBreakdown] No se pudo cargar el desglose por usuario:', err);
          setError('No se pudo cargar el desglose por usuario.');
        }
      }
    })();

    return () => { cancelled = true; };
  }, [isAdmin, closureId, date]);

  if (!isAdmin) return null;

  if (error) {
    return (
      <div className="alert alert-danger mb-4 flex-align-center gap-2" role="alert">
        <AlertCircle size={18} className="flex-shrink-0" />
        <span>{error}</span>
      </div>
    );
  }

  return (
    <DailyClosureCashierBreakdownView
      breakdown={breakdown}
      formatLocal={formatSecondary}
      formatUsd={formatPrimary}
      showUsd={isDual}
    />
  );
}
