import { useCallback, useEffect, useState } from 'react';
import {
  AlertTriangle,
  CheckCircle2,
  ChevronLeft,
  ChevronRight,
  Download,
  FileText,
  Loader2,
  Search,
  Wallet,
  X,
} from 'lucide-react';
import { getActivePaymentMethods } from '../../services/paymentApi';
import {
  getPaidReceivablePayments,
  getPaidReceivables,
  getPaidReceivablesExport,
  getReceivablePaymentTimeline,
  getReceivableStatementPdf,
} from '../../services/creditApi';
import { saveReceiptBlob } from './receipts';
import { resolvePaginationState } from '../../services/api';
import Pagination from '../ui/enterprise/EnterprisePagination';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import { formatDateVe } from './creditLogic';
import { formatNumberEs } from '../../utils/formatters';
import './credit-paid.css';

const EMPTY_SUMMARY = {
  paidDebtsCount: 0,
  totalCollectedUsd: 0,
  totalCollectedLocalHistorical: 0,
  totalPaymentsCount: 0,
  averageDaysToSettle: 0,
};

const EMPTY_FILTERS = { search: '', from: '', to: '', methodId: '' };

function toIsoDate(date) {
  if (!date) return '';
  const year = date.getFullYear();
  const month = String(date.getMonth() + 1).padStart(2, '0');
  const day = String(date.getDate()).padStart(2, '0');
  return `${year}-${month}-${day}`;
}

function presetRange(preset) {
  const today = new Date();
  if (preset === 'Hoy') return { from: toIsoDate(today), to: toIsoDate(today) };
  if (preset === 'Esta semana') {
    const diff = (today.getDay() + 6) % 7;
    const monday = new Date(today);
    monday.setDate(today.getDate() - diff);
    return { from: toIsoDate(monday), to: toIsoDate(today) };
  }
  if (preset === 'Mes actual') {
    const first = new Date(today.getFullYear(), today.getMonth(), 1);
    return { from: toIsoDate(first), to: toIsoDate(today) };
  }
  return { from: '', to: '' };
}

function invoiceLabel(row) {
  return row?.invoiceNumber ? `F${String(row.invoiceNumber).padStart(5, '0')}` : `V${row?.saleId ?? '—'}`;
}

function initials(name) {
  const parts = String(name || '').trim().split(/\s+/).filter(Boolean);
  if (parts.length === 0) return '?';
  return (parts.length === 1 ? parts[0].slice(0, 2) : `${parts[0][0]}${parts[1][0]}`).toUpperCase();
}

function formatDateTime(value) {
  if (!value) return '—';
  return new Date(value).toLocaleString('es-VE', {
    day: '2-digit',
    month: '2-digit',
    year: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
  });
}

export default function CreditReceivablesPaidSection({
  refreshKey = 0,
  onCountChange,
  isActive = true,
  onViewOrderDetail,
}) {
  const { profile, primaryCurrencyCode, formatPrimary, formatSecondary } = useMonetaryProfile();
  const primaryLabel = displayCurrencyCode(primaryCurrencyCode) || 'USD';
  const { isDual } = resolveLocalCurrencyProfile(profile);

  const [items, setItems] = useState([]);
  const [summary, setSummary] = useState(EMPTY_SUMMARY);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(null);
  const [draft, setDraft] = useState(EMPTY_FILTERS);
  const [filters, setFilters] = useState(EMPTY_FILTERS);
  const [preset, setPreset] = useState('Todo');
  const [methods, setMethods] = useState([]);
  const [mode, setMode] = useState('invoice');
  const [page, setPage] = useState(1);
  const [total, setTotal] = useState(0);
  const pageSize = 25;

  const [timelineOpen, setTimelineOpen] = useState(false);
  const [timeline, setTimeline] = useState(null);
  const [timelineLoading, setTimelineLoading] = useState(false);
  const [timelineError, setTimelineError] = useState(null);
  const [timelineIds, setTimelineIds] = useState([]);
  const [timelineIndex, setTimelineIndex] = useState(-1);

  useEffect(() => {
    let cancelled = false;
    getActivePaymentMethods()
      .then((result) => { if (!cancelled) setMethods(result || []); })
      .catch(() => { if (!cancelled) setMethods([]); });
    return () => { cancelled = true; };
  }, []);

  const load = useCallback(async (signal) => {
    setLoading(true);
    setError(null);
    try {
      const filter = {
        search: filters.search,
        paidFrom: filters.from,
        paidTo: filters.to,
        paymentMethodId: filters.methodId,
        page,
        pageSize,
      };
      const result = mode === 'invoice'
        ? await getPaidReceivables(filter, signal)
        : await getPaidReceivablePayments(filter, signal);
      const nextTotal = Number(result?.totalCount || 0);
      const pagination = resolvePaginationState(nextTotal, page, pageSize);
      setSummary(result?.summary || EMPTY_SUMMARY);
      setTotal(pagination.totalCount);
      onCountChange?.(pagination.totalCount);

      // S5: clamp an out-of-range page after the reload (the new page refetches).
      if (pagination.currentPage !== page) {
        setPage(pagination.currentPage);
        return;
      }

      setItems(result?.items || []);
    } catch (err) {
      if (err?.name === 'AbortError') return;
      setError(err?.message || 'No se pudo cargar el historial de deudas pagadas.');
      setItems([]);
      setSummary(EMPTY_SUMMARY);
      setTotal(0);
    } finally {
      setLoading(false);
    }
  }, [filters, mode, page, onCountChange]);

  useEffect(() => {
    const controller = new AbortController();
    load(controller.signal);
    return () => controller.abort();
  }, [load, refreshKey]);

  useEffect(() => {
    if (!timelineOpen) return undefined;
    const onKeyDown = (event) => {
      if (event.key === 'Escape') {
        setTimelineOpen(false);
        setTimeline(null);
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [timelineOpen]);

  const applyFilters = () => {
    setPage(1);
    setFilters({ ...draft });
  };

  const clearFilters = () => {
    setDraft(EMPTY_FILTERS);
    setFilters(EMPTY_FILTERS);
    setPreset('Todo');
    setPage(1);
  };

  const applyPreset = (nextPreset) => {
    const range = presetRange(nextPreset);
    const next = { ...draft, ...range };
    setDraft(next);
    setFilters(next);
    setPreset(nextPreset);
    setPage(1);
  };

  const changeMode = (nextMode) => {
    setMode(nextMode);
    setPage(1);
  };

  const loadTimeline = async (obligationId) => {
    setTimelineLoading(true);
    setTimelineError(null);
    setTimelineOpen(true);
    try {
      setTimeline(await getReceivablePaymentTimeline(obligationId));
    } catch (err) {
      setTimelineError(err?.message || 'No se pudo cargar la cronología de abonos.');
      setTimeline(null);
    } finally {
      setTimelineLoading(false);
    }
  };

  const openTimeline = async (row) => {
    const id = row?.obligationId ?? row?.allocations?.[0]?.obligationId;
    if (!id) return;
    const ids = items
      .map((item) => item?.obligationId ?? item?.allocations?.[0]?.obligationId)
      .filter(Boolean);
    setTimelineIds(ids);
    setTimelineIndex(ids.indexOf(id));
    await loadTimeline(id);
  };

  const moveTimeline = async (delta) => {
    const next = timelineIndex + delta;
    if (next < 0 || next >= timelineIds.length) return;
    setTimelineIndex(next);
    await loadTimeline(timelineIds[next]);
  };

  const handleExport = async (format) => {
    const stamp = new Date().toISOString().slice(0, 10);
    const extension = format === 'xlsx' ? 'xlsx' : format;
    try {
      const blob = await getPaidReceivablesExport(
        {
          search: filters.search,
          paidFrom: filters.from,
          paidTo: filters.to,
          paymentMethodId: filters.methodId,
        },
        mode,
        format
      );
      saveReceiptBlob(blob, `DeudasPagadas_${stamp}.${extension}`);
    } catch (err) {
      setError(err?.message || 'No se pudo exportar el historial de deudas pagadas.');
    }
  };

  const printCancellation = async () => {
    if (!timeline) return;
    try {
      const blob = await getReceivableStatementPdf(timeline.obligationId);
      saveReceiptBlob(blob, `Constancia_Cancelacion_${invoiceLabel(timeline)}.pdf`);
    } catch (err) {
      setTimelineError(err?.message || 'No se pudo generar la constancia de cancelación.');
    }
  };

  const totalPages = Math.max(1, Math.ceil(total / pageSize));

  const emptyTitle = mode === 'invoice'
    ? 'No hay deudas pagadas para los filtros seleccionados.'
    : 'No hay abonos registrados para los filtros seleccionados.';

  let tableBody;
  if (loading) {
    tableBody = (
      <div className="ent-loading" role="status">
        <Loader2 size={20} className="animate-spin" aria-hidden="true" />
        Cargando historial de deudas pagadas...
      </div>
    );
  } else if (error) {
    tableBody = (
      <div className="ent-empty">
        <span className="ent-empty-icon" aria-hidden="true">
          <AlertTriangle size={26} />
        </span>
        <p className="ent-empty-title">No se pudo cargar el historial de deudas pagadas.</p>
        <p className="ent-empty-subtitle">{error}</p>
        <div className="ent-empty-actions">
          <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={applyFilters}>
            Reintentar
          </button>
        </div>
      </div>
    );
  } else if (items.length === 0) {
    tableBody = (
      <div className="ent-empty">
        <span className="ent-empty-icon" aria-hidden="true">
          {mode === 'invoice' ? <CheckCircle2 size={26} /> : <FileText size={26} />}
        </span>
        <p className="ent-empty-title">{emptyTitle}</p>
        <p className="ent-empty-subtitle">Ajuste los filtros o limpie la búsqueda para ampliar el historial.</p>
      </div>
    );
  } else if (mode === 'invoice') {
    tableBody = (
      <div className="ent-table-scroll cxc-paid-table-scroll">
        <table className="ent-table ent-table--caps cxc-paid-table">
          <thead>
            <tr>
              <th>Pedido / Fecha</th>
              <th>CLIENTE</th>
              <th className="is-center">ABONOS</th>
              <th className="is-right">TOTAL SALDADO</th>
              <th className="is-center">ESTADO</th>
              <th className="is-right" />
            </tr>
          </thead>
          <tbody>
            {items.map((row) => (
              <tr key={row.obligationId}>
                <td>
                  <span className="ent-cell-main">{invoiceLabel(row)}</span>
                  <span className="ent-cell-meta">Venta #{row.saleId} · Emisión: {formatDateVe(row.issuedAt)}</span>
                  <span className="ent-cell-meta credit-paid-paid-date">Pagada: {formatDateVe(row.paidAt)}</span>
                </td>
                <td>
                  <div className="credit-paid-customer">
                    <span className="credit-paid-avatar" aria-hidden="true">{initials(row.customerName)}</span>
                    <div>
                      <strong>{row.customerName}</strong>
                      <span className="credit-paid-sub">{row.customerDocument}</span>
                    </div>
                  </div>
                </td>
                <td className="is-center">
                  <span className="ent-pill is-accent cxc-paid-count-pill">
                    {row.paymentsCount} {row.paymentsCount === 1 ? 'abono' : 'abonos'}
                  </span>
                  <span className="credit-paid-sub">{row.paymentMethodsSummary}</span>
                </td>
                <td className="is-right">
                  <strong className="ent-cell-num cxc-paid-amount">{formatPrimary(row.totalPaidUsd)}</strong>
                  {isDual && <span className="ent-cell-meta">{formatSecondary(row.totalPaidLocalHistorical)}</span>}
                </td>
                <td className="is-center">
                  <span className="ent-pill is-success cxc-paid-status-pill">● Pagada</span>
                  <span className="credit-paid-sub">{row.settledOnTime ? 'A tiempo' : 'Tras mora'}</span>
                </td>
                <td className="is-right">
                  <div className="credit-paid-actions">
                    {onViewOrderDetail && (
                      <button
                        type="button"
                        className="ent-btn ent-btn-secondary ent-btn-sm"
                        onClick={() => onViewOrderDetail(row)}
                      >
                        Ver detalle
                      </button>
                    )}
                    <button type="button" className="ent-btn ent-btn-primary ent-btn-sm" onClick={() => openTimeline(row)}>
                      Ver abonos
                    </button>
                    <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={() => openTimeline(row)}>
                      PDF
                    </button>
                  </div>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    );
  } else {
    tableBody = (
      <div className="ent-table-scroll cxc-paid-table-scroll">
        <table className="ent-table ent-table--caps cxc-paid-table">
          <thead>
            <tr>
              <th>FECHA / CAJERO</th>
              <th>CLIENTE</th>
              <th>FACTURA(S)</th>
              <th>MÉTODO / REF.</th>
              <th className="is-right">MONTO COBRADO</th>
              {isDual && <th className="is-right">ACREDITADO</th>}
              <th className="is-right" />
            </tr>
          </thead>
          <tbody>
            {items.map((row) => (
              <tr key={row.paymentId}>
                <td>
                  <strong className="cxc-paid-strong">{formatDateTime(row.paidAt)}</strong>
                  <span className="credit-paid-sub">{row.cashierName}</span>
                </td>
                <td>
                  <div className="credit-paid-customer">
                    <span className="credit-paid-avatar" aria-hidden="true">{initials(row.customerName)}</span>
                    <div>
                      <strong>{row.customerName}</strong>
                      <span className="credit-paid-sub">{row.customerDocument}</span>
                    </div>
                  </div>
                </td>
                <td>
                  <strong className="ent-cell-main">{row.invoiceSummary}</strong>
                  <span className="credit-paid-tag">{row.imputationMode}</span>
                </td>
                <td>
                  <strong className="ent-cell-main">{row.paymentMethodName}</strong>
                  {row.reference && <span className="credit-paid-sub">Ref: {row.reference}</span>}
                </td>
                <td className="is-right">
                  <strong className="ent-cell-num cxc-paid-amount">
                    {row.paymentCurrency === 'USD' ? formatPrimary(row.amountPaidInCurrency) : formatSecondary(row.amountPaidInCurrency)}
                  </strong>
                  {isDual && <span className="ent-cell-meta">Tasa: {formatNumberEs(row.exchangeRateApplied)}</span>}
                </td>
                {isDual && (
                  <td className="is-right">
                    <span className="ent-cell-num credit-paid-credited">{formatPrimary(row.amountCreditedUsd)}</span>
                  </td>
                )}
                <td className="is-right">
                  <div className="credit-paid-actions">
                    <button type="button" className="ent-btn ent-btn-primary ent-btn-sm" onClick={() => openTimeline(row)}>
                      Detalle
                    </button>
                  </div>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    );
  }

  return (
    <div className="credit-paid cxc-paid">
      <div className="ent-kpi-strip cxc-kpi-strip cxc-paid-kpis">
        <div className="ent-kpi">
          <span className="ent-kpi-accent is-success" aria-hidden="true" />
          <div className="ent-kpi-body">
            <span className="ent-kpi-label">DEUDAS PAGADAS</span>
            <span className="ent-kpi-value is-sm">{formatNumberEs(summary.paidDebtsCount || 0, 0)}</span>
            <span className="ent-kpi-sub">
              {summary.paidDebtsCount === 1
                ? '1 deuda liquidada'
                : `${formatNumberEs(summary.paidDebtsCount || 0, 0)} deudas liquidadas`}
            </span>
          </div>
        </div>
        <div className="ent-kpi">
          <span className="ent-kpi-accent" aria-hidden="true" />
          <div className="ent-kpi-body">
            <span className="ent-kpi-label">COBRADO REAL ({primaryLabel})</span>
            <span className="ent-kpi-value is-sm">{formatPrimary(summary.totalCollectedUsd || 0)}</span>
            <span className="ent-kpi-sub">
              {isDual
                ? `${formatSecondary(summary.totalCollectedLocalHistorical || 0)} histórico`
                : 'Histórico de abonos cobrados'}
            </span>
          </div>
        </div>
        <div className="ent-kpi">
          <span className="ent-kpi-accent cxc-accent-info" aria-hidden="true" />
          <div className="ent-kpi-body">
            <span className="ent-kpi-label">ABONOS REGISTRADOS</span>
            <span className="ent-kpi-value is-sm">{formatNumberEs(summary.totalPaymentsCount || 0, 0)}</span>
            <span className="ent-kpi-sub">
              {summary.totalPaymentsCount === 1
                ? '1 abono aplicado'
                : `${formatNumberEs(summary.totalPaymentsCount || 0, 0)} abonos aplicados`}
            </span>
          </div>
        </div>
        <div className="ent-kpi">
          <span className="ent-kpi-accent cxc-accent-slate" aria-hidden="true" />
          <div className="ent-kpi-body">
            <span className="ent-kpi-label">TIEMPO PROM. DE PAGO</span>
            <span className="ent-kpi-value is-sm">{formatNumberEs(summary.averageDaysToSettle || 0, 1)} días</span>
            <span className="ent-kpi-sub">desde emisión hasta cancelación</span>
          </div>
        </div>
      </div>

      <section className="ent-table-card cxc-paid-card">
        <div className="cxc-paid-toolbar">
          <div className="cxc-paid-quick-row">
            <div className="cxc-paid-presets" role="group" aria-label="Rangos rápidos">
              {['Hoy', 'Esta semana', 'Mes actual', 'Todo'].map((option) => (
                <button
                  key={option}
                  type="button"
                  className={`ent-btn ent-btn-secondary ent-btn-sm cxc-paid-chip${preset === option ? ' is-active' : ''}`}
                  aria-pressed={preset === option}
                  onClick={() => applyPreset(option)}
                >
                  {option}
                </button>
              ))}
            </div>

            <div className="ent-tabs cxc-paid-mode" role="group" aria-label="Vista del historial">
              <button
                type="button"
                className={`ent-tab${mode === 'invoice' ? ' is-active' : ''}`}
                aria-pressed={mode === 'invoice'}
                onClick={() => changeMode('invoice')}
              >
                Por factura
              </button>
              <button
                type="button"
                className={`ent-tab${mode === 'payment' ? ' is-active' : ''}`}
                aria-pressed={mode === 'payment'}
                onClick={() => changeMode('payment')}
              >
                Por abono
              </button>
            </div>

            <div className="cxc-paid-exports" role="group" aria-label="Exportar historial">
              <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={() => handleExport('csv')}>
                <Download size={14} aria-hidden="true" /> CSV
              </button>
              <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={() => handleExport('xlsx')}>
                <Download size={14} aria-hidden="true" /> Excel
              </button>
              <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={() => handleExport('pdf')}>
                <FileText size={14} aria-hidden="true" /> PDF
              </button>
            </div>
          </div>

          <div className="cxc-paid-filters">
            <div className="ent-search cxc-paid-search">
              <Search size={16} className="ent-search-icon" aria-hidden="true" />
              <input
                type="text"
                placeholder="Cliente, cédula/RIF, N° factura o referencia..."
                value={draft.search}
                onChange={(event) => setDraft((current) => ({ ...current, search: event.target.value }))}
                aria-label="Buscar en deudas pagadas"
              />
              {draft.search && (
                <button
                  type="button"
                  className="ent-search-clear"
                  onClick={() => setDraft((current) => ({ ...current, search: '' }))}
                  aria-label="Limpiar búsqueda"
                >
                  <X size={14} />
                </button>
              )}
            </div>

            <label className="cxc-paid-field">
              <span>Desde</span>
              <input
                type="date"
                className="cxc-paid-date-input"
                value={draft.from}
                onChange={(event) => {
                  setDraft((current) => ({ ...current, from: event.target.value }));
                  setPreset(null);
                }}
                aria-label="Fecha desde"
              />
            </label>

            <label className="cxc-paid-field">
              <span>Hasta</span>
              <input
                type="date"
                className="cxc-paid-date-input"
                value={draft.to}
                onChange={(event) => {
                  setDraft((current) => ({ ...current, to: event.target.value }));
                  setPreset(null);
                }}
                aria-label="Fecha hasta"
              />
            </label>

            <select
              className="ent-select cxc-paid-method"
              value={draft.methodId}
              onChange={(event) => setDraft((current) => ({ ...current, methodId: event.target.value }))}
              aria-label="Método de pago"
            >
              <option value="">Todos los métodos</option>
              {methods.map((method) => (
                <option key={method.id} value={method.id}>{method.name}</option>
              ))}
            </select>

            <button
              type="button"
              className="ent-btn ent-btn-primary"
              style={{ background: '#7C3AED' }}
              onClick={applyFilters}
            >
              Aplicar
            </button>
            <button type="button" className="ent-btn ent-btn-secondary" onClick={clearFilters}>Limpiar</button>
          </div>
        </div>

        {tableBody}

        {isActive && (
          <Pagination
            currentPage={page}
            totalPages={totalPages}
            totalCount={total}
            onPageChange={setPage}
            loading={loading}
            itemLabel={mode === 'invoice' ? 'deudas' : 'abonos'}
            itemLabelSingular={mode === 'invoice' ? 'deuda' : 'abono'}
            pageSize={pageSize}
          />
        )}
      </section>

      {timelineOpen && (
        <div className="credit-paid-drawer-backdrop" role="presentation" onClick={() => { setTimelineOpen(false); setTimeline(null); }}>
          <aside className="credit-paid-drawer" role="dialog" aria-modal="true" aria-label="Historial de abonos" onClick={(event) => event.stopPropagation()}>
            <header className="credit-paid-drawer-head">
              <div className="credit-paid-drawer-title">
                <span className="credit-paid-drawer-badge"><Wallet size={18} /></span>
                <div>
                  <strong>Factura {timeline ? invoiceLabel(timeline) : '—'}</strong>
                  <span>{timeline?.customerName || '—'} · {timeline?.customerDocument || '—'}</span>
                </div>
              </div>
              <div className="credit-paid-drawer-actions">
                <span className={`credit-paid-status ${timeline?.balanceUsd <= 0.005 ? '' : 'is-partial'}`}>{timeline?.balanceUsd <= 0.005 ? '● Pagada' : `● ${timeline?.status || 'Parcial'}`}</span>
                <button type="button" className="btn btn-outline btn-sm" disabled={timelineIndex <= 0} onClick={() => moveTimeline(-1)} aria-label="Factura anterior"><ChevronLeft size={14} /></button>
                <button type="button" className="btn btn-outline btn-sm" disabled={timelineIndex < 0 || timelineIndex >= timelineIds.length - 1} onClick={() => moveTimeline(1)} aria-label="Factura siguiente"><ChevronRight size={14} /></button>
                <button type="button" className="btn btn-outline btn-sm" onClick={() => { setTimelineOpen(false); setTimeline(null); }} aria-label="Cerrar">×</button>
              </div>
            </header>

            <div className="credit-paid-drawer-body">
              {timelineLoading && <div className="credit-paid-state"><Loader2 size={24} className="animate-spin" /><p>Cargando cronología...</p></div>}
              {timelineError && <div className="credit-paid-alert credit-paid-alert--error"><AlertTriangle size={16} /> {timelineError}</div>}
              {timeline && !timelineLoading && (
                <>
                  <div className="credit-paid-summary-bar">
                    <div><span>MONTO ORIGINAL</span><strong>{formatPrimary(timeline.originalAmountUsd)}</strong></div>
                    <div><span>TOTAL ABONADO</span><strong>{formatPrimary(timeline.totalPaidUsd)}</strong></div>
                    <div><span>SALDO FINAL</span><strong className={timeline.balanceUsd <= 0.005 ? 'is-settled' : ''}>{formatPrimary(timeline.balanceUsd)}</strong></div>
                  </div>
                  <ol className="credit-paid-timeline">
                    {(timeline.payments || []).map((payment) => (
                      <li key={payment.paymentId} className={payment.runningBalanceAfterUsd <= 0.005 ? 'is-final' : ''}>
                        <span className="credit-paid-timeline-dot" />
                        <article className="credit-paid-timeline-card">
                          <header>
                            <strong>Abono #{payment.sequenceNumber}</strong>
                            <span>{formatDateTime(payment.paidAt)}</span>
                            <em>{payment.imputationMode}</em>
                            {payment.status === 'Anulado' && <em className="credit-paid-void">Anulado</em>}
                          </header>
                          <p>{payment.paymentMethodName} · {payment.cashierName}{payment.reference ? ` · Ref: ${payment.reference}` : ''}</p>
                          <div className="credit-paid-timeline-money">
                            <div><strong>{payment.paymentCurrency === 'USD' ? formatPrimary(payment.amountPaidInCurrency) : formatSecondary(payment.amountPaidInCurrency)}</strong>{isDual && <span>Tasa aplicada: {formatNumberEs(payment.exchangeRateApplied)}</span>}</div>
                            {isDual && <div className="credit-paid-credited"><strong>{formatPrimary(payment.amountCreditedUsd)}</strong><span>acreditado</span></div>}
                          </div>
                          <footer>Saldo tras este abono: <strong>{formatPrimary(payment.runningBalanceAfterUsd)}</strong></footer>
                        </article>
                      </li>
                    ))}
                  </ol>
                </>
              )}
            </div>

            <footer className="credit-paid-drawer-foot">
              <button type="button" className="btn btn-outline" onClick={() => { setTimelineOpen(false); setTimeline(null); }}>Cerrar (Esc)</button>
              <button type="button" className="btn btn-primary" onClick={printCancellation} disabled={!timeline}>Descargar Constancia PDF</button>
            </footer>
          </aside>
        </div>
      )}
    </div>
  );
}
