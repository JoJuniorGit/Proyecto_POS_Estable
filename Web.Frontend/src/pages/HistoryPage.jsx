import React, { useState, useEffect, useRef } from 'react';
import { getSalesHistory, getSaleHistoryDetail } from '../services/historyApi';
import { Search, Filter, Loader2, RefreshCw, CheckCircle, Clock, RotateCcw, XCircle, ReceiptText, Eye, X } from 'lucide-react';
import { useExchangeRate } from '../context/ExchangeRateContext';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { formatNumberEs, formatDate, formatTime, effectiveTotalUsd } from '../utils/formatters';
import { bsToUsd, roundUsd, usdToBs } from '../utils/money';
import { displayCurrencyCode } from '../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../components/register/registerFormLogic';
import { filterHistorySales, accumulateCashierNames, areSecondaryFiltersActive, applySecondaryFilterDrafts, filterCashierSuggestions } from '../utils/historyFilters';
import { useMediaQuery } from '../utils/useMediaQuery';
import { useTopbarConfig } from '../context/TopbarContext';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import OrderDetailModal from '../components/shared/OrderDetailModal';
import RoleGuard from '../navigation/RoleGuard';
import { useAuth } from '../context/AuthContext';
import { normalizeRole } from '../navigation/roleViews';
import { useExchangeReturn } from '../context/ExchangeReturnContext';
import { getReturnTicket, resolveReturnTicket } from '../services/salesReturnApi';
import RegisterReturnModal from '../components/returns/RegisterReturnModal';
import ReturnTicketModal from '../components/returns/ReturnTicketModal';
import './HistoryPage.css';

const PAGE_SIZE = 25;

/**
 * 8.211-T4b2b2a (S9): etiquetas de presentación del historial según el perfil activo. En `Single`
 * sólo existe la primaria (sin línea USD ni tasa); en `Dual` se muestran primaria y local.
 * @param {object} profile
 */
export function resolveHistoryCurrencyLabels(profile = {}) {
  const local = resolveLocalCurrencyProfile(profile);
  const primaryCurrencyLabel = displayCurrencyCode(profile?.primaryCurrencyCode);

  return {
    isDual: local.isDual,
    primaryCurrencyLabel,
    localCurrencyLabel: local.label,
    showPrimaryAmount: local.isDual,
    showRate: local.isDual,
    rateLabel: local.isDual ? `${local.label} / ${primaryCurrencyLabel}` : null,
  };
}

/**
 * Resuelve el estado de una venta del historial a la etiqueta y tono del detalle compartido.
 * @param {object} sale
 */
export function resolveHistorySaleStatus(sale) {
  const raw = (sale?.status ?? '').toString().trim().toLowerCase();
  if (raw === 'cancelled' || raw === 'anulada' || raw === '2') {
    return { code: 'cancelled', label: 'Anulada', tone: 'danger' };
  }
  if (raw === 'onhold' || raw === '3') {
    return { code: 'onhold', label: 'En Espera', tone: 'warning' };
  }
  if (raw === 'pending' || raw === '0') {
    return { code: 'pending', label: 'Pendiente', tone: 'warning' };
  }
  return { code: 'completed', label: 'Completada', tone: 'success' };
}

function historyInvoiceNumber(value, fallback) {
  const numeric = Number(value);
  if (Number.isFinite(numeric) && numeric > 0) {
    return String(Math.trunc(numeric)).padStart(6, '0');
  }
  return String(fallback ?? '');
}

/**
 * Proyecta `SaleHistoryDto`/`SaleHistoryDetailDto` al contrato de `OrderDetailModal`.
 * @param {object|null} sale
 * @param {object|null} detail
 * @param {{ isLoading?: boolean, errorMessage?: string|null, fallbackRate?: number }} [options]
 */
export function buildHistoryDetailModel(sale, detail, { isLoading = false, errorMessage = null, fallbackRate = 0 } = {}) {
  const source = detail || sale || {};
  const status = resolveHistorySaleStatus(source);
  const rate = Number(source.appliedRate ?? sale?.appliedRate ?? fallbackRate) || 0;
  const invoice = historyInvoiceNumber(
    source.invoiceNumber ?? sale?.invoiceNumber,
    source.id ?? sale?.id,
  );
  const date = source.date || source.dateLocal || source.createdAt
    || sale?.date || sale?.dateLocal || sale?.createdAt;

  const items = (detail?.items || []).map((item, index) => {
    const quantity = Number(item.quantity) || 0;
    const unitPricePrimary = Number(item.unitPrice) || 0;

    return {
      id: item.id ?? index,
      productName: item.productName,
      quantity: item.quantity,
      unitPriceLocal: item.unitPriceBsS,
      unitPricePrimary,
      subtotalLocal: item.subtotalBsS,
      subtotalPrimary: unitPricePrimary * quantity,
    };
  });

  const payments = (detail?.payments || []).map((payment, index) => {
    const amountLocal = Number(payment.amountBsS) || 0;

    return {
      id: index,
      methodName: payment.methodName || 'Método de pago',
      reference: payment.reference || null,
      amountLocal,
      amountPrimary: bsToUsd(amountLocal, rate),
      date: detail?.date || sale?.date,
    };
  });

  // S6: desglose persistido del vuelto. Los pagos de `detail.payments` siguen siendo el bruto
  // recibido; el vuelto entregado se lista aparte con método, referencia e indicador físico/electrónico.
  const changeLegsSource = Array.isArray(detail?.changeLegs)
    ? detail.changeLegs
    : (Array.isArray(sale?.changeLegs) ? sale.changeLegs : []);
  const changeLegs = changeLegsSource.map((leg, index) => ({
    id: index,
    methodName: leg?.methodName || 'Método de pago',
    currencyCode: leg?.currencyCode || 'VES',
    amountBsS: Number(leg?.amountBsS) || 0,
    amountUSD: Number(leg?.amountUSD ?? leg?.amountUsd) || 0,
    reference: leg?.reference || leg?.referenceNumber || null,
    isCash: Boolean(leg?.isCash),
  }));
  const legsTotalBsS = changeLegs.reduce((acc, leg) => acc + leg.amountBsS, 0);
  const legsTotalUsd = changeLegs.reduce((acc, leg) => acc + leg.amountUSD, 0);
  const totalChangeBsS = Number(detail?.totalChangeBsS ?? sale?.totalChangeBsS ?? legsTotalBsS) || 0;
  const totalChangeUSD = Number(
    detail?.totalChangeUSD ?? detail?.totalChangeUsd ?? sale?.totalChangeUSD ?? sale?.totalChangeUsd ?? legsTotalUsd
  ) || 0;
  const hasChangeBreakdown = changeLegs.length > 0 || totalChangeBsS > 0.009 || totalChangeUSD > 0.005;
  const receivedTotalLocal = payments.reduce((acc, payment) => acc + payment.amountLocal, 0);
  const receivedTotalPrimary = roundUsd(
    payments.reduce((acc, payment) => acc + payment.amountPrimary, 0)
  );

  const returns = Array.isArray(detail?.salesReturns) ? detail.salesReturns : [];
  const salesReturnsCount = Number(source.salesReturnsCount ?? sale?.salesReturnsCount ?? returns.length) || 0;
  const isFullyReturned = Boolean(source.isFullyReturned ?? sale?.isFullyReturned);
  const returnBadgeLabel = salesReturnsCount > 0
    ? (isFullyReturned ? 'Devuelta 100%' : `Dev. parcial (${salesReturnsCount})`)
    : null;

  // Condición de crédito aditiva: la marca sobrevive al pago de la deuda y el saldo se
  // presenta congelado a la tasa histórica de la obligación.
  const isCredit = Boolean(source.isCredit);
  const creditStatusLabel = isCredit ? (source.creditStatus || 'Pendiente') : null;
  const creditBalanceLocal = Number(source.creditBalanceBsS) || 0;
  const creditBalancePrimary = Number(source.creditBalanceUSD) || 0;

  // Block B: signed cash rounding residual and final paid snapshot (display-only
  // reconciliation between the nominal invoice total and the amount actually settled).
  // Credit sales do not carry cash rounding adjustments.
  const roundingAdjustment = isCredit ? 0 : (Number(source.roundingAdjustment ?? sale?.roundingAdjustment) || 0);
  const finalPaidAmountBsS = Number(source.finalPaidAmountBsS ?? sale?.finalPaidAmountBsS) || 0;
  const hasRoundingAdjustment = !isCredit && roundingAdjustment !== 0;

  return {
    title: `Factura N° ${invoice}`,
    subtitle: date ? `Emitida: ${formatDate(date)} · ${formatTime(date)}` : null,
    statusLabel: status.label,
    statusTone: status.tone,
    returnBadgeLabel,
    creditBadgeLabel: isCredit ? 'Crédito' : null,
    isCredit,
    creditStatusLabel,
    creditBalanceLocal,
    creditBalancePrimary,
    customerName: detail?.customerName || sale?.customerName || 'Consumidor Final',
    customerDocument: detail?.customerCedula || sale?.customerCedula || null,
    operatorLabel: 'Cajero',
    operatorName: detail?.cashierName || sale?.cashierName || 'Usuario Desconocido',
    items,
    payments,
    changeLegs,
    totalChangeBsS,
    totalChangeUSD,
    hasChangeBreakdown,
    receivedTotalLocal,
    receivedTotalPrimary,
    returns,
    rateLabel: 'Tasa aplicada',
    rateValue: rate,
    primaryTotal: effectiveTotalUsd(source),
    localTotal: Number(source.totalBsS) || Number(source.finalPaidAmountBsS) || 0,
    roundingAdjustment,
    hasRoundingAdjustment,
    roundingAdjustmentLabel: 'Ajuste de redondeo',
    finalPaidAmountBsS,
    finalPaidAmountLabel: 'Pago final',
    primaryTotalLabel: 'Total Factura',
    secondaryTotalLabel: 'Total equivalente',
    finalPaidTotalLabel: 'Pago final',
    isLoading: Boolean(isLoading),
    loadingMessage: 'Cargando detalles de la factura...',
    errorMessage: errorMessage || null,
  };
}

function formatSignedAmount(value, formatter) {
  const numeric = Number(value) || 0;
  if (numeric === 0) return formatter(0);
  return `${numeric < 0 ? '-' : '+'}${formatter(Math.abs(numeric))}`;
}

/**
 * S6: desglose persistido del vuelto en el detalle de una venta del historial. Solo se renderiza
 * cuando la venta tiene piernas o totales de vuelto; las ventas sin vuelto conservan el detalle actual.
 */
export function HistoryChangeBreakdown({
  detail,
  isDual = false,
  formatPrimary = (value) => String(value ?? 0),
  formatSecondary = (value) => String(value ?? 0),
}) {
  if (!detail?.hasChangeBreakdown) return null;

  const legs = Array.isArray(detail.changeLegs) ? detail.changeLegs : [];
  return (
    <section className="hist-change-breakdown" data-testid="history-change-breakdown" aria-label="Desglose de vuelto">
      <div className="hist-change-row">
        <span className="hist-change-label">Recibido</span>
        <span className="hist-change-values">
          <strong className="hist-change-value">{formatSecondary(detail.receivedTotalLocal || 0)}</strong>
          {isDual && (
            <span className="hist-change-sub">{formatPrimary(detail.receivedTotalPrimary || 0)}</span>
          )}
        </span>
      </div>

      <div className="hist-change-row hist-change-row--delivery">
        <span className="hist-change-label">Vuelto entregado</span>
        <div className="hist-change-legs">
          {legs.map((leg) => (
            <div key={leg.id} className="hist-change-leg">
              <div className="hist-change-leg-main">
                <span className="hist-change-leg-method">{leg.methodName}</span>
                <span className="hist-change-leg-meta">
                  <span className={`hist-change-leg-kind${leg.isCash ? ' is-cash' : ' is-electronic'}`}>
                    {leg.isCash ? 'Efectivo' : 'Electrónico'}
                  </span>
                  {leg.reference && (
                    <span className="hist-change-leg-ref">Ref: {leg.reference}</span>
                  )}
                </span>
              </div>
              <span className="hist-change-leg-amounts">
                <strong>{formatSecondary(leg.amountBsS || 0)}</strong>
                {isDual && (
                  <span className="hist-change-sub">{formatPrimary(leg.amountUSD || 0)}</span>
                )}
              </span>
            </div>
          ))}
          <div className="hist-change-leg hist-change-leg--total">
            <span className="hist-change-leg-method">Total vuelto</span>
            <span className="hist-change-leg-amounts">
              <strong>{formatSecondary(detail.totalChangeBsS || 0)}</strong>
              {isDual && (
                <span className="hist-change-sub">{formatPrimary(detail.totalChangeUSD || 0)}</span>
              )}
            </span>
          </div>
        </div>
      </div>

      <div className="hist-change-row">
        <span className="hist-change-label">Total Factura</span>
        <span className="hist-change-values">
          <strong className="hist-change-value">{formatSecondary(detail.localTotal || 0)}</strong>
          {isDual && (
            <span className="hist-change-sub">{formatPrimary(detail.primaryTotal || 0)}</span>
          )}
        </span>
      </div>
    </section>
  );
}

export default function HistoryPage() {
  return (
    <RoleGuard view="history">
      <HistoryPageContent />
    </RoleGuard>
  );
}

function HistoryPageContent() {
  const { user } = useAuth();
  const isDriver = normalizeRole(user?.role) === 'Driver';
  const exchangeCtx = useExchangeReturn();
  const { exchangeRate } = useExchangeRate();
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual, primaryCurrencyLabel, localCurrencyLabel } = resolveHistoryCurrencyLabels(profile);
  const isMobile = useMediaQuery('(max-width: 640px)');
  const [sales, setSales] = useState([]);
  const [loading, setLoading] = useState(false);
  // Filtro inicial: solo el día en curso (la tabla oculta los días anteriores
  // hasta que el usuario cambie manualmente el rango). Fecha local en formato YYYY-MM-DD.
  const todayIso = () => {
    const d = new Date();
    return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
  };
  const [startDate, setStartDate] = useState(todayIso);
  const [endDate, setEndDate] = useState(todayIso);
  const [searchTerm, setSearchTerm] = useState('');
  const [debouncedSearch, setDebouncedSearch] = useState('');
  const [saleCondition, setSaleCondition] = useState('all');
  const [currentPage, setCurrentPage] = useState(1);
  const [totalCount, setTotalCount] = useState(0);

  const [detailSaleId, setDetailSaleId] = useState(null);
  const [saleDetails, setSaleDetails] = useState({});
  const [returnSaleId, setReturnSaleId] = useState(null);
  const [returnTicket, setReturnTicket] = useState(null);
  const [error, setError] = useState(null);
  const [reloadToken, setReloadToken] = useState(0);
  const [cashierFilter, setCashierFilter] = useState('');
  const [cashierOptions, setCashierOptions] = useState([]);
  const [isSecondaryFilterOpen, setIsSecondaryFilterOpen] = useState(false);
  const [draftCashierFilter, setDraftCashierFilter] = useState('');
  const [cashierDropdownOpen, setCashierDropdownOpen] = useState(false);
  const [cashierActiveIndex, setCashierActiveIndex] = useState(-1);
  const flyoutRef = useRef(null);
  const funnelButtonRef = useRef(null);

  // Búsqueda multicampo con debounce: al escribir, la vista se actualiza sola
  // (300 ms) y vuelve a la primera página.
  useEffect(() => {
    const timer = setTimeout(() => {
      setDebouncedSearch(searchTerm);
      setCurrentPage(1);
    }, 300);
    return () => clearTimeout(timer);
  }, [searchTerm]);

  // 8.7-M9: un SOLO efecto orquestador con AbortController para la lista de ventas.
  // Los handlers de búsqueda/paginación/fechas solo cambian estado.
  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    setError(null);

    getSalesHistory(currentPage, PAGE_SIZE, startDate, endDate, debouncedSearch, controller.signal, saleCondition)
      .then((data) => {
        const items = data?.items || data?.Items || (Array.isArray(data) ? data : []);
        const total = data?.totalCount ?? data?.TotalCount ?? items.length;
        setSales(items);
        setTotalCount(total);
        setCashierOptions((prev) => accumulateCashierNames(prev, items));
      })
      .catch((err) => {
        if (err?.name !== 'AbortError') {
          console.error('[HistoryPage] Error al cargar historial:', err);
          setError('No se pudo cargar el historial de ventas.');
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });

    return () => controller.abort();
  }, [currentPage, startDate, endDate, debouncedSearch, saleCondition, reloadToken]);

  useEffect(() => {
    if (!isSecondaryFilterOpen) return;
    const handleKeyDown = (e) => {
      if (e.key === 'Escape') setIsSecondaryFilterOpen(false);
    };
    const handlePointerDown = (e) => {
      const panel = flyoutRef.current;
      const funnel = funnelButtonRef.current;
      if (panel && funnel && !panel.contains(e.target) && !funnel.contains(e.target)) {
        setIsSecondaryFilterOpen(false);
      }
    };
    document.addEventListener('keydown', handleKeyDown);
    document.addEventListener('pointerdown', handlePointerDown);
    return () => {
      document.removeEventListener('keydown', handleKeyDown);
      document.removeEventListener('pointerdown', handlePointerDown);
    };
  }, [isSecondaryFilterOpen]);

  const handleSearchClick = () => {
    setCurrentPage(1);
  };

  const handleSaleConditionChange = (event) => {
    setSaleCondition(event.target.value);
    setCurrentPage(1);
  };

  // Equivalente a ClearFiltersCommand de la WPF: limpia búsqueda, filtros secundarios y
  // vuelve al día en curso antes de recargar (la recarga se fuerza con reloadToken).
  const handleClearFilters = () => {
    setSearchTerm('');
    setDebouncedSearch('');
    setStartDate(todayIso());
    setEndDate(todayIso());
    setSaleCondition('all');
    setCashierFilter('');
    setDraftCashierFilter('');
    setIsSecondaryFilterOpen(false);
    setCashierDropdownOpen(false);
    setCashierActiveIndex(-1);
    setCurrentPage(1);
    setReloadToken((t) => t + 1);
  };

  const toggleSecondaryFilters = () => {
    if (isSecondaryFilterOpen) {
      setIsSecondaryFilterOpen(false);
      return;
    }
    setDraftCashierFilter(cashierFilter);
    setIsSecondaryFilterOpen(true);
  };

  const filteredCashierSuggestions = filterCashierSuggestions(cashierOptions, draftCashierFilter);

  const selectCashier = (name) => {
    setDraftCashierFilter(name);
    setCashierDropdownOpen(false);
    setCashierActiveIndex(-1);
  };

  const handleCashierKeyDown = (e) => {
    if (!cashierDropdownOpen) {
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        e.preventDefault();
        setCashierDropdownOpen(true);
      }
      return;
    }
    if (e.key === 'ArrowDown') {
      e.preventDefault();
      setCashierActiveIndex((prev) =>
        filteredCashierSuggestions.length === 0 ? -1 : (prev + 1) % filteredCashierSuggestions.length
      );
    } else if (e.key === 'ArrowUp') {
      e.preventDefault();
      setCashierActiveIndex((prev) =>
        filteredCashierSuggestions.length === 0
          ? -1
          : (prev - 1 + filteredCashierSuggestions.length) % filteredCashierSuggestions.length
      );
    } else if (e.key === 'Enter' && cashierActiveIndex >= 0) {
      e.preventDefault();
      selectCashier(filteredCashierSuggestions[cashierActiveIndex]);
    } else if (e.key === 'Escape') {
      setCashierDropdownOpen(false);
      setCashierActiveIndex(-1);
      e.stopPropagation();
    }
  };

  const applySecondaryFilters = () => {
    const next = applySecondaryFilterDrafts(
      { cashierFilter },
      { cashierFilter: draftCashierFilter }
    );
    setCashierFilter(next.cashierFilter);
    setIsSecondaryFilterOpen(false);
  };

  const clearSecondaryFilterDrafts = () => {
    setDraftCashierFilter('');
  };

const handlePageChange = (newPage) => {
    const totalPages = Math.max(1, Math.ceil(totalCount / PAGE_SIZE));
    if (newPage < 1 || newPage > totalPages || newPage === currentPage) return;
    setCurrentPage(newPage);
  };

  const openDetail = async (id) => {
    if (id == null) return;
    setDetailSaleId(id);

    const cached = saleDetails[id];
    if (cached?.data || cached?.loading) return;

    setSaleDetails(prev => ({ ...prev, [id]: { loading: true, data: null, error: null } }));
    try {
      const detail = await getSaleHistoryDetail(id);
      setSaleDetails(prev => ({ ...prev, [id]: { loading: false, data: detail, error: null } }));
    } catch {
      setSaleDetails(prev => ({ ...prev, [id]: { loading: false, data: null, error: 'No se pudieron cargar los detalles.' } }));
    }
  };

  const handleDetailKeyDown = (e, id) => {
    // Con el botón "Ver" dentro de la fila, Enter/Espacio sobre controles interactivos
    // debe activar solo el control y no la fila contenedora.
    if (e.target !== e.currentTarget) return;
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      openDetail(id);
    }
  };

  const totalPages = Math.max(1, Math.ceil(totalCount / PAGE_SIZE));
  const hasActiveSecondaryFilters = areSecondaryFiltersActive({ cashierFilter });
  const { visibleSales, hiddenCount } = filterHistorySales(sales, { cashierFilter });

  // WPF SalesHistoryViewModel.TotalBsSForThePeriod/TotalUsdForThePeriod: la suma cubre las
  // ventas visibles de la página, no el universo paginado completo (el contrato solo pagina).
  // Block B: expose nominal Facturado (TotalBsS), signed rounding and real Cobrado (FinalPaid).
  const visiblePeriodTotals = visibleSales.reduce(
    (accumulator, sale) => ({
      local: accumulator.local + Number(sale.finalPaidAmountBsS || 0),
      primary: accumulator.primary + Number(effectiveTotalUsd(sale) || 0),
      invoicedLocal: accumulator.invoicedLocal + (Number(sale.totalBsS) || Number(usdToBs(sale.totalUSD, sale.appliedRate || exchangeRate)) || 0),
      invoicedPrimary: accumulator.invoicedPrimary + Number(effectiveTotalUsd(sale) || 0),
      roundingLocal: accumulator.roundingLocal + (sale.isCredit ? 0 : (Number(sale.roundingAdjustment) || 0)),
    }),
    { local: 0, primary: 0, invoicedLocal: 0, invoicedPrimary: 0, roundingLocal: 0 },
  );

  const detailSaleIndex = detailSaleId == null
    ? -1
    : visibleSales.findIndex((sale) => sale.id === detailSaleId);
  const detailSale = detailSaleIndex >= 0
    ? visibleSales[detailSaleIndex]
    : sales.find((sale) => sale.id === detailSaleId) || null;
  const detailState = detailSaleId != null ? saleDetails[detailSaleId] : null;
  const detailModalModel = detailSale
    ? buildHistoryDetailModel(detailSale, detailState?.data, {
        isLoading: detailState?.loading,
        errorMessage: detailState?.error,
        fallbackRate: exchangeRate,
      })
    : null;

  const handleOpenReturnTicket = async (returnId) => {
    try {
      const ticket = await getReturnTicket(returnId);
      if (ticket) setReturnTicket(ticket);
    } catch (err) {
      setError(err?.message || 'No se pudo cargar el comprobante de devolución.');
    }
  };

  const handleReturnCompleted = async (result) => {
    const targetId = returnSaleId;
    setReturnSaleId(null);
    if (targetId) {
      setSaleDetails((prev) => {
        const next = { ...prev };
        delete next[targetId];
        return next;
      });
    }
    setReloadToken((t) => t + 1);
    const ticket = await resolveReturnTicket(result);
    if (ticket) setReturnTicket(ticket);
  };

  useTopbarConfig(() => ({
    icon: ReceiptText,
    title: 'Historial de Ventas',
    subtitle: 'Consulta, filtra y audita el detalle de facturas emitidas por período.',
    actions: (
      <button
        type="button"
        className="ent-btn ent-btn-secondary ent-btn-sm"
        onClick={() => setReloadToken((t) => t + 1)}
        disabled={loading}
      >
        <RefreshCw size={15} className={loading ? 'animate-spin' : ''} aria-hidden="true" />
        Actualizar
      </button>
    ),
  }), [loading]);

  return (
    <div className="ent-page history-page">

      {/* ── Filtros de Fecha y Búsqueda ── */}
      <section className="ent-toolbar-card hist-toolbar" aria-label="Filtros del historial">
        <div className="hist-toolbar-main">
          <div className="hist-field hist-field-search">
            <label className="ent-field-label" htmlFor="hist-search">Buscar (Factura / Cliente / Cajero)</label>
            <div className="ent-search">
              <Search size={16} className="ent-search-icon" aria-hidden="true" />
              <input
                id="hist-search"
                type="text"
                placeholder="N° de factura, cliente o cajero..."
                value={searchTerm}
                onChange={(e) => setSearchTerm(e.target.value)}
              />
              {searchTerm ? (
                <button
                  type="button"
                  className="ent-search-clear"
                  onClick={() => setSearchTerm('')}
                  title="Limpiar búsqueda"
                  aria-label="Limpiar búsqueda"
                >
                  <X size={14} aria-hidden="true" />
                </button>
              ) : null}
            </div>
          </div>

          <div className="hist-field hist-field-date">
            <label className="ent-field-label" htmlFor="hist-start-date">Fecha inicio</label>
            <input
              id="hist-start-date"
              type="date"
              className="ent-input hist-date-input"
              value={startDate}
              onChange={(e) => setStartDate(e.target.value)}
            />
          </div>

          <div className="hist-field hist-field-date">
            <label className="ent-field-label" htmlFor="hist-end-date">Fecha fin</label>
            <input
              id="hist-end-date"
              type="date"
              className="ent-input hist-date-input"
              value={endDate}
              onChange={(e) => setEndDate(e.target.value)}
            />
          </div>

          <div className="hist-field hist-field-condition">
            <label className="ent-field-label" htmlFor="hist-sale-condition">Condición</label>
            <select
              id="hist-sale-condition"
              className="ent-select hist-condition-select"
              value={saleCondition}
              onChange={handleSaleConditionChange}
            >
              <option value="all">Todas</option>
              <option value="cash">Contado</option>
              <option value="credit">Crédito</option>
            </select>
          </div>

          <div className="hist-toolbar-actions">
            <button type="button" className="ent-btn ent-btn-primary" onClick={handleSearchClick}>
              <Search size={16} aria-hidden="true" />
              Buscar
            </button>
            <button
              type="button"
              ref={funnelButtonRef}
              className={`ent-btn ent-btn-secondary history-funnel-btn${hasActiveSecondaryFilters ? ' is-active' : ''}`}
              aria-expanded={isSecondaryFilterOpen}
              aria-controls="history-secondary-filters"
              aria-label="Filtros secundarios: cajero"
              onClick={toggleSecondaryFilters}
            >
              <Filter size={16} aria-hidden="true" />
              Filtros
              {hasActiveSecondaryFilters && <span className="history-funnel-badge" aria-hidden="true" />}
            </button>
          </div>
        </div>

        <div
          id="history-secondary-filters"
          ref={flyoutRef}
          className={`history-filter-row-secondary${isSecondaryFilterOpen ? ' open' : ''}`}
        >
          <div className="history-cashier-field">
            <label className="ent-field-label" htmlFor="hist-cashier">Cajero (buscador por usuario)</label>
            <div className="history-cashier-combo">
              <input
                id="hist-cashier"
                type="text"
                maxLength={120}
                className="ent-input history-cashier-input"
                placeholder="Buscar por nombre de usuario..."
                value={draftCashierFilter}
                onChange={(e) => setDraftCashierFilter(e.target.value)}
                onFocus={() => setCashierDropdownOpen(true)}
                onBlur={() => {
                  setCashierDropdownOpen(false);
                  setCashierActiveIndex(-1);
                }}
                onKeyDown={handleCashierKeyDown}
                role="combobox"
                aria-expanded={cashierDropdownOpen}
                aria-autocomplete="list"
                aria-controls="history-cashier-list"
                autoComplete="off"
              />
              {cashierDropdownOpen && (
                <ul id="history-cashier-list" className="history-cashier-list" role="listbox">
                  {filteredCashierSuggestions.length === 0 ? (
                    <li className="history-cashier-empty" role="option" aria-disabled="true">
                      Sin coincidencias
                    </li>
                  ) : (
                    filteredCashierSuggestions.map((name, index) => (
                      <li
                        key={name}
                        className={`history-cashier-option${index === cashierActiveIndex ? ' selected' : ''}`}
                        role="option"
                        aria-selected={index === cashierActiveIndex}
                        onMouseDown={(e) => {
                          e.preventDefault();
                          selectCashier(name);
                        }}
                        onMouseEnter={() => setCashierActiveIndex(index)}
                      >
                        {name}
                      </li>
                    ))
                  )}
                </ul>
              )}
            </div>
          </div>

          <div className="history-flyout-actions">
            <span className="history-hidden-count">
              {hiddenCount > 0
                ? `Ocultas por el filtro: ${hiddenCount}`
                : 'Todas las ventas de la página se muestran'}
            </span>
            <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={clearSecondaryFilterDrafts}>
              Limpiar
            </button>
            <button type="button" className="ent-btn ent-btn-primary ent-btn-sm" onClick={applySecondaryFilters}>
              Aplicar
            </button>
          </div>
        </div>
      </section>

      {error && <div className="alert alert-danger" role="alert">{error}</div>}

      {/* ── Contenido del Historial (Escritorio vs Móvil) ── */}
      {!(error && sales.length === 0) && (
      <section className="ent-table-card hist-table-card">
        {loading ? (
          <div className="ent-loading" role="status">
            <Loader2 className="animate-spin" size={18} aria-hidden="true" />
            Cargando historial de ventas...
          </div>
        ) : sales.length === 0 ? (
          <div className="ent-empty">
            <span className="ent-empty-icon" aria-hidden="true">
              <ReceiptText size={24} />
            </span>
            <p className="ent-empty-title">Sin ventas registradas en este período</p>
            <p className="ent-empty-subtitle">Pruebe con otro rango de fechas o limpie los filtros aplicados.</p>
            <div className="ent-empty-actions">
              <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={handleClearFilters}>
                Limpiar filtros
              </button>
            </div>
          </div>
        ) : visibleSales.length === 0 ? (
          <div className="ent-empty">
            <span className="ent-empty-icon" aria-hidden="true">
              <Filter size={24} />
            </span>
            <p className="ent-empty-title">Ninguna venta coincide con el filtro aplicado</p>
            <p className="ent-empty-subtitle">Ajuste el cajero o limpie los filtros aplicados.</p>
            <div className="ent-empty-actions">
              <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={handleClearFilters}>
                Limpiar filtros
              </button>
            </div>
          </div>
        ) : (
          <>
            {/* ── 3A. VISTA MÓVIL (TARJETAS FLUIDAS) ── */}
            {isMobile && (
            <div className="history-mobile-cards-view p-3">
              {visibleSales.map((sale) => {
                const dateOnlyStr = sale.date ? new Date(sale.date).toLocaleDateString('es-VE') : '-';
                const totalBsS = sale.totalBsS > 0
                  ? sale.totalBsS
                  : usdToBs(sale.totalUSD, sale.appliedRate || exchangeRate);
                const customerName = sale.customerName || 'Consumidor Final';
                const cashierName = sale.cashierName || 'Usuario Desconocido';
                const invoiceNum = sale.invoiceNumber ? sale.invoiceNumber.toString().padStart(6, '0') : sale.id;

                const rawStatus = (sale.status ?? '').toString().trim().toLowerCase();
                const isCancelled = rawStatus === 'cancelled' || rawStatus === 'anulada' || rawStatus === '2';
                const isPending = rawStatus === 'pending' || rawStatus === '0';
                const isOnHold = rawStatus === 'onhold' || rawStatus === '3';
                const isCompleted = rawStatus === 'completed' || rawStatus === 'pagado' || rawStatus === '1' || (!isCancelled && !isPending && !isOnHold);

                return (
                  <div
                    key={sale.id}
                    className="history-mobile-card d-flex flex-column mb-3 hist-m-card"
                  >

                    {/* Piso Superior: Identificación y Estado */}
                    <div
                      role="button"
                      tabIndex={0}
                      aria-haspopup="dialog"
                      onClick={() => openDetail(sale.id)}
                      onKeyDown={(e) => handleDetailKeyDown(e, sale.id)}
                      className="d-flex flex-between flex-align-center pb-2 border-bottom cursor-pointer"
                    >
                      <div className="d-flex flex-align-center font-bold hist-sale-id-row">
                        <Eye size={16} aria-hidden="true" />
                        <span className="text-primary">N° {invoiceNum}</span>
                      </div>

                      <div>
                        {isCompleted ? (
                          <span className="history-status-badge badge-success-subtle">
                            <CheckCircle size={13} /> Completada
                          </span>
                        ) : isCancelled ? (
                          <span className="history-status-badge badge-danger-subtle">
                            <XCircle size={13} /> Anulada
                          </span>
                        ) : (
                          <span className="history-status-badge badge-warning-subtle">
                            <Clock size={13} /> {isOnHold ? 'En Espera' : 'Pendiente'}
                          </span>
                        )}
                        {Number(sale.salesReturnsCount) > 0 && (
                          <span className="ent-pill is-info hist-status-pill" style={{ marginLeft: '6px' }}>
                            {sale.isFullyReturned ? 'Devuelta' : `Dev. (${sale.salesReturnsCount})`}
                          </span>
                        )}
                        {Boolean(sale.isCredit) && (
                          <span className="ent-pill hist-credit-pill hist-status-pill" style={{ marginLeft: '6px' }}>
                            Crédito
                          </span>
                        )}
                      </div>
                    </div>

                    {/* Piso Medio: Datos Operativos con Etiquetas Contextuales */}
                    <div className="d-flex flex-column pb-2 border-bottom hist-mid-row">
                      {/* Cliente + Cédula en su propia línea */}
                      <div>
                        <div className="d-flex flex-align-center hist-gap-6">
                          <span className="text-label">Cliente:</span>
                          <span
                            className="text-primary font-semibold text-truncate hist-truncate-200"
                            title={customerName}
                          >
                            {customerName}
                          </span>
                        </div>
                        <div className="text-label font-mono ml-4">
                          {sale.customerCedula || 'V-00000000'}
                        </div>
                      </div>

                      {/* Cajero */}
                      <div className="d-flex flex-align-center hist-gap-6">
                        <span className="text-label">Cajero:</span>
                        <span className="text-primary font-semibold">{cashierName}</span>
                      </div>

                      {/* Fecha (Sólo fecha plana sin hora) */}
                      <div className="d-flex flex-align-center hist-gap-6">
                        <span className="text-label">Fecha:</span>
                        <span className="text-primary font-semibold font-mono">{dateOnlyStr}</span>
                      </div>
                    </div>

                    {/* Piso Inferior: Finanzas Resaltadas */}
                    <div className="d-flex flex-between flex-align-center w-full hist-fin-row">
                      {isDual && (
                        <div>
                          <span className="text-label hist-total-label">Total {primaryCurrencyLabel}:</span>
                          <span className="text-primary font-semibold font-mono text-sm">{formatPrimary(effectiveTotalUsd(sale))}</span>
                        </div>
                      )}

                      <div className={isDual ? 'text-right' : ''}>
                        <span className="text-label hist-total-label">Total {localCurrencyLabel}:</span>
                        <span className="text-primary font-semibold font-mono hist-total-amnt">{formatNumberEs(totalBsS)}</span>
                        {!sale.isCredit && Number(sale.roundingAdjustment) !== 0 && (
                          <div className="text-xs text-muted">
                            Ajuste redondeo: {formatSignedAmount(sale.roundingAdjustment, formatSecondary)}
                          </div>
                        )}
                      </div>
                    </div>

                  </div>
                );
              })}
            </div>
            )}

            {/* ── 3B. VISTA ESCRITORIO (TABLA ENTERPRISE) ── */}
            {!isMobile && (
            <div className="ent-table-scroll hist-table-scroll">
              <table className="ent-table ent-table--caps hist-main-table">
                <thead>
                  <tr>
                    <th>N° Factura</th>
                    <th>Fecha / Hora</th>
                    <th>Cliente</th>
                    <th>Cajero</th>
                    <th className="is-right">{`Total ${localCurrencyLabel}`}</th>
                    <th className="is-center">Estado</th>
                    <th className="is-right" />
                  </tr>
                </thead>
                <tbody>
                  {visibleSales.map((sale) => {
                    // `dateLocal` es la hora Venezuela que envía el DTO; `date`/`createdAt`
                    // quedan como respaldo para payloads de legado.
                    const saleDate = sale.dateLocal || sale.date || sale.createdAt;

                    const totalBsS = sale.totalBsS > 0
                      ? sale.totalBsS
                      : usdToBs(sale.totalUSD, sale.appliedRate || exchangeRate);

                    const customerName = sale.customerName || 'Consumidor Final';

                    const rawStatus = (sale.status ?? '').toString().trim().toLowerCase();
                    const isCancelled = rawStatus === 'cancelled' || rawStatus === 'anulada' || rawStatus === '2';
                    const isPending = rawStatus === 'pending' || rawStatus === '0';
                    const isOnHold = rawStatus === 'onhold' || rawStatus === '3';
                    const isCompleted = rawStatus === 'completed' || rawStatus === 'pagado' || rawStatus === '1' || (!isCancelled && !isPending && !isOnHold);

                    return (
                      <React.Fragment key={sale.id}>
                        <tr
                          className="is-clickable"
                          tabIndex={0}
                          aria-haspopup="dialog"
                          onClick={() => openDetail(sale.id)}
                          onKeyDown={(e) => handleDetailKeyDown(e, sale.id)}
                        >
                          <td>
                            <span className="hist-invoice">
                              N° {sale.invoiceNumber ? sale.invoiceNumber.toString().padStart(6, '0') : sale.id}
                            </span>
                          </td>

                          <td>
                            <span className="hist-date-main">{formatDate(saleDate)}</span>
                            <span className="hist-date-time">{formatTime(saleDate)}</span>
                          </td>

                          <td className="hist-customer">
                            <span className="hist-customer-name" title={customerName}>
                              {customerName}
                            </span>
                            <span className="ent-cell-meta">{sale.customerCedula || 'V-00000000'}</span>
                          </td>

                          <td>
                            <span className="hist-cashier">{sale.cashierName || 'Usuario Desconocido'}</span>
                          </td>

                          <td className="is-right">
                            <span className="hist-total-main">{formatSecondary(totalBsS)}</span>
                            {isDual && (
                              <span className="hist-total-secondary">{formatPrimary(effectiveTotalUsd(sale))}</span>
                            )}
                            {!sale.isCredit && Number(sale.roundingAdjustment) !== 0 && (
                              <span className="hist-total-secondary" data-testid={`history-rounding-${sale.id}`}>
                                Ajuste redondeo: {formatSignedAmount(sale.roundingAdjustment, formatSecondary)}
                              </span>
                            )}
                          </td>

                          <td className="is-center">
                            {isCompleted ? (
                              <span className="ent-pill is-success hist-status-pill">
                                <CheckCircle size={12} aria-hidden="true" /> Completada
                              </span>
                            ) : isCancelled ? (
                              <span className="ent-pill is-danger hist-status-pill">
                                <XCircle size={12} aria-hidden="true" /> Anulada
                              </span>
                            ) : (
                              <span className="ent-pill is-warning hist-status-pill">
                                <Clock size={12} aria-hidden="true" /> {isOnHold ? 'En Espera' : 'Pendiente'}
                              </span>
                            )}
                            {Number(sale.salesReturnsCount) > 0 && (
                              <div style={{ marginTop: '4px' }}>
                                <span className="ent-pill is-info hist-status-pill">
                                  {sale.isFullyReturned ? 'Devuelta' : `Dev. (${sale.salesReturnsCount})`}
                                </span>
                              </div>
                            )}
                            {Boolean(sale.isCredit) && (
                              <div style={{ marginTop: '4px' }}>
                                <span className="ent-pill hist-credit-pill hist-status-pill">
                                  Crédito
                                </span>
                              </div>
                            )}
                          </td>

                          <td className="is-right">
                            <button
                              type="button"
                              className="ent-btn ent-btn-secondary hist-row-action"
                              onClick={(e) => {
                                e.stopPropagation();
                                openDetail(sale.id);
                              }}
                              title="Abrir detalle de factura"
                            >
                              <Eye size={14} aria-hidden="true" /> Ver
                            </button>
                          </td>
                        </tr>

                      </React.Fragment>
                    );
                  })}
                </tbody>
              </table>
            </div>
            )}
          </>
        )}

        {/*
          El endpoint /api/sales/history solo devuelve items/totalCount/hasMore: no existe un
          total monetario del período. Se muestra el conteo del servidor como "Total del
          período" y NO se suma la página visible, que produciría un total engañoso.
        */}
        <EnterprisePagination
          currentPage={currentPage}
          totalPages={totalPages}
          totalCount={totalCount}
          pageSize={PAGE_SIZE}
          onPageChange={handlePageChange}
          loading={loading}
          itemLabel="ventas"
          itemLabelSingular="venta"
          leading={totalCount > 0 ? (
            <span
              className="hist-period-total"
              title="Suma de las ventas visibles en la página actual"
            >
              Total del período: Facturado <strong>{formatSecondary(visiblePeriodTotals.invoicedLocal)}</strong>
              {isDual && (
                <>
                  {' · '}
                  <strong>{formatPrimary(visiblePeriodTotals.invoicedPrimary)}</strong>
                </>
              )}
              {visibleSales.some((sale) => !sale.isCredit) && (
                <>
                  {' · '}Ajuste redondeo <strong>{formatSignedAmount(visiblePeriodTotals.roundingLocal, formatSecondary)}</strong>
                </>
              )}
              {' · '}Cobrado (Pago final) <strong>{formatSecondary(visiblePeriodTotals.local)}</strong>
              {isDual && (
                <>
                  {' · '}
                  <strong>{formatPrimary(visiblePeriodTotals.primary)}</strong>
                </>
              )}
            </span>
          ) : null}
        />
      </section>
      )}

      <OrderDetailModal
        isOpen={Boolean(detailModalModel)}
        onClose={() => setDetailSaleId(null)}
        detail={detailModalModel}
        ariaLabel="Detalle de la venta"
        canGoPrevious={detailSaleIndex > 0}
        canGoNext={detailSaleIndex >= 0 && detailSaleIndex < visibleSales.length - 1}
        onPrevious={() => {
          if (detailSaleIndex > 0) {
            openDetail(visibleSales[detailSaleIndex - 1].id);
          }
        }}
        onNext={() => {
          if (detailSaleIndex >= 0 && detailSaleIndex < visibleSales.length - 1) {
            openDetail(visibleSales[detailSaleIndex + 1].id);
          }
        }}
        onOpenReturnTicket={handleOpenReturnTicket}
        lockBanner={detailModalModel?.hasChangeBreakdown ? (
          <HistoryChangeBreakdown
            detail={detailModalModel}
            isDual={isDual}
            formatPrimary={formatPrimary}
            formatSecondary={formatSecondary}
          />
        ) : null}
        footerActions={detailSale && !isDriver && detailSale.status === 'Completed' && !detailSale.isFullyReturned ? (
          <button
            type="button"
            className="ent-btn ent-btn-secondary"
            onClick={() => {
              const id = detailSale.id;
              setDetailSaleId(null);
              setReturnSaleId(id);
            }}
          >
            <RotateCcw size={15} aria-hidden="true" /> Devolver
          </button>
        ) : null}
      />

      <RegisterReturnModal
        isOpen={Boolean(returnSaleId)}
        onClose={() => setReturnSaleId(null)}
        saleId={returnSaleId}
        onCompleted={handleReturnCompleted}
        onStartExchange={(ctx) => {
          setReturnSaleId(null);
          exchangeCtx?.startExchange?.(ctx);
        }}
      />

      <ReturnTicketModal
        isOpen={Boolean(returnTicket)}
        onClose={() => setReturnTicket(null)}
        ticket={returnTicket}
      />
    </div>
  );
}
