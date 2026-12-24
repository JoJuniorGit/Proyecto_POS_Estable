import React, { useState, useEffect, useRef, useCallback } from 'react';
import { getSalesHistory, getSaleHistoryDetail } from '../services/historyApi';
import { getCurrentBusinessDay } from '../services/shiftApi';
import { Search, Filter, Loader2, Calendar, ChevronRight, ChevronDown, RefreshCw, CheckCircle, Clock, XCircle, ReceiptText, Eye, X } from 'lucide-react';
import { useExchangeRate } from '../context/ExchangeRateContext';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { formatNumberEs, formatDate, formatTime, formatQuantity, effectiveTotalUsd } from '../utils/formatters';
import { displayCurrencyCode } from '../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../components/register/registerFormLogic';
import { filterHistorySales, accumulateCashierNames, areSecondaryFiltersActive, applySecondaryFilterDrafts, filterCashierSuggestions } from '../utils/historyFilters';
import { useMediaQuery } from '../utils/useMediaQuery';
import { useTopbarConfig } from '../context/TopbarContext';
import { useInvoicingEnabled } from '../context/InvoicingContext';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import RoleGuard from '../navigation/RoleGuard';
import './HistoryPage.css';

const PAGE_SIZE = 25;

function toIsoLocalDate(value) {
  if (!value) return null;
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return null;
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`;
}

function todayClientIso() {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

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

export default function HistoryPage() {
  return (
    <RoleGuard view="history">
      <HistoryPageContent />
    </RoleGuard>
  );
}

function HistoryPageContent() {
  const { exchangeRate } = useExchangeRate();
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { enabled: invoicingEnabled } = useInvoicingEnabled();
  const documentLabel = invoicingEnabled ? 'Factura' : 'Comprobante';
  const { isDual, primaryCurrencyLabel, localCurrencyLabel } = resolveHistoryCurrencyLabels(profile);
  const isMobile = useMediaQuery('(max-width: 640px)');
  const [sales, setSales] = useState([]);
  const [loading, setLoading] = useState(false);
  // Filtro inicial: «Fecha de caja» del día de negocio abierto actual. Arranca con la fecha
  // local y el servidor (último cierre + 1) es la fuente de verdad al montar y al volver a
  // enfocar la pestaña; al cerrar caja el valor por defecto cambia al día siguiente.
  const [currentBusinessDay, setCurrentBusinessDay] = useState(todayClientIso);
  const [businessDay, setBusinessDay] = useState(todayClientIso);
  const [businessDayReady, setBusinessDayReady] = useState(false);
  const businessDayTouchedRef = useRef(false);
  const [searchTerm, setSearchTerm] = useState('');
  const [debouncedSearch, setDebouncedSearch] = useState('');
  const [currentPage, setCurrentPage] = useState(1);
  const [totalCount, setTotalCount] = useState(0);

  const [expandedSaleId, setExpandedSaleId] = useState(null);
  const [saleDetails, setSaleDetails] = useState({});
  const [error, setError] = useState(null);
  const [reloadToken, setReloadToken] = useState(0);
  const [cashierFilter, setCashierFilter] = useState('');
  const [hideTestSales, setHideTestSales] = useState(false);
  const [cashierOptions, setCashierOptions] = useState([]);
  const [isSecondaryFilterOpen, setIsSecondaryFilterOpen] = useState(false);
  const [draftCashierFilter, setDraftCashierFilter] = useState('');
  const [draftHideTestSales, setDraftHideTestSales] = useState(false);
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

  const refreshCurrentBusinessDay = useCallback(async () => {
    try {
      const day = await getCurrentBusinessDay();
      if (!day) return null;
      setCurrentBusinessDay(day);
      if (!businessDayTouchedRef.current) {
        setBusinessDay((prev) => (prev === day ? prev : day));
      }
      return day;
    } catch {
      return null;
    } finally {
      setBusinessDayReady(true);
    }
  }, []);

  useEffect(() => {
    refreshCurrentBusinessDay();
    const syncIfDefault = () => {
      if (!businessDayTouchedRef.current) refreshCurrentBusinessDay();
    };
    const onVisibilityChange = () => {
      if (document.visibilityState === 'visible') syncIfDefault();
    };
    window.addEventListener('focus', syncIfDefault);
    document.addEventListener('visibilitychange', onVisibilityChange);
    return () => {
      window.removeEventListener('focus', syncIfDefault);
      document.removeEventListener('visibilitychange', onVisibilityChange);
    };
  }, [refreshCurrentBusinessDay]);

  useEffect(() => {
    setCurrentPage(1);
  }, [businessDay]);

  // 8.7-M9: un SOLO efecto orquestador con AbortController para la lista de ventas.
  // Los handlers de búsqueda/paginación/fecha solo cambian estado.
  useEffect(() => {
    if (!businessDayReady) return undefined;
    const controller = new AbortController();
    setLoading(true);
    setError(null);

    getSalesHistory(currentPage, PAGE_SIZE, businessDay, businessDay, debouncedSearch, controller.signal)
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
  }, [businessDayReady, currentPage, businessDay, debouncedSearch, reloadToken]);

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

  const handleBusinessDayChange = (value) => {
    const next = value || currentBusinessDay;
    businessDayTouchedRef.current = next !== currentBusinessDay;
    setBusinessDay(next);
    setCurrentPage(1);
  };

  // Equivalente a ClearFiltersCommand de la WPF: limpia búsqueda, filtros secundarios y
  // vuelve al día de caja abierto actual antes de recargar (la recarga se fuerza con reloadToken).
  const handleClearFilters = async () => {
    setSearchTerm('');
    setDebouncedSearch('');
    businessDayTouchedRef.current = false;
    const day = await refreshCurrentBusinessDay();
    if (!day) setBusinessDay(currentBusinessDay);
    setCashierFilter('');
    setHideTestSales(false);
    setDraftCashierFilter('');
    setDraftHideTestSales(false);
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
    setDraftHideTestSales(hideTestSales);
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
      { cashierFilter, hideTestSales },
      { cashierFilter: draftCashierFilter, hideTestSales: draftHideTestSales }
    );
    setCashierFilter(next.cashierFilter);
    setHideTestSales(next.hideTestSales);
    setIsSecondaryFilterOpen(false);
  };

  const clearSecondaryFilterDrafts = () => {
    setDraftCashierFilter('');
    setDraftHideTestSales(false);
  };

const handlePageChange = (newPage) => {
    const totalPages = Math.max(1, Math.ceil(totalCount / PAGE_SIZE));
    if (newPage < 1 || newPage > totalPages || newPage === currentPage) return;
    setCurrentPage(newPage);
  };

  const toggleExpand = async (id) => {
    if (expandedSaleId === id) {
      setExpandedSaleId(null);
      return;
    }

    setExpandedSaleId(id);

    if (!saleDetails[id]) {
      setSaleDetails(prev => ({ ...prev, [id]: { loading: true, data: null, error: null } }));
      try {
        const detail = await getSaleHistoryDetail(id);
        setSaleDetails(prev => ({ ...prev, [id]: { loading: false, data: detail, error: null } }));
      } catch {
        setSaleDetails(prev => ({ ...prev, [id]: { loading: false, data: null, error: 'No se pudieron cargar los detalles.' } }));
      }
    }
  };

  const handleToggleKeyDown = (e, id) => {
    // Con el botón "Ver" dentro de la fila, Enter/Espacio sobre controles interactivos
    // debe activar solo el control y no la fila contenedora.
    if (e.target !== e.currentTarget) return;
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      toggleExpand(id);
    }
  };

  const totalPages = Math.max(1, Math.ceil(totalCount / PAGE_SIZE));
  const hasActiveSecondaryFilters = areSecondaryFiltersActive({ cashierFilter, hideTestSales });
  const { visibleSales, hiddenCount } = filterHistorySales(sales, { cashierFilter, hideTestSales });

  // WPF SalesHistoryViewModel.TotalBsSForThePeriod/TotalUsdForThePeriod: la suma cubre las
  // ventas visibles de la página, no el universo paginado completo (el contrato solo pagina).
  const visiblePeriodTotals = visibleSales.reduce(
    (accumulator, sale) => ({
      local: accumulator.local + Number(sale.finalPaidAmountBsS || 0),
      primary: accumulator.primary + Number(effectiveTotalUsd(sale) || 0),
    }),
    { local: 0, primary: 0 },
  );

  useTopbarConfig(() => ({
    icon: ReceiptText,
    title: 'Historial de Ventas',
    subtitle: 'Consulta, filtra y audita el detalle de ventas emitidas por período.',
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
            <label className="ent-field-label" htmlFor="hist-search">Buscar ({documentLabel} / Cliente / Cajero)</label>
            <div className="ent-search">
              <Search size={16} className="ent-search-icon" aria-hidden="true" />
              <input
                id="hist-search"
                type="text"
                placeholder={`N° de ${documentLabel.toLowerCase()}, cliente o cajero...`}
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
            <label className="ent-field-label" htmlFor="hist-business-day">Fecha de caja</label>
            <input
              id="hist-business-day"
              type="date"
              className="ent-input hist-date-input"
              value={businessDay}
              onChange={(e) => handleBusinessDayChange(e.target.value)}
            />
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
              aria-label="Filtros secundarios: cajero y ocultar transacciones de prueba"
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

          <div className="history-toggle-col">
            <label className="history-toggle-label">
              <input
                type="checkbox"
                checked={draftHideTestSales}
                onChange={(e) => setDraftHideTestSales(e.target.checked)}
              />
              Ocultar transacciones de prueba (BOT_STRESS_TEST)
            </label>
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
            <p className="ent-empty-subtitle">Prueba con otro rango de fechas o limpia los filtros aplicados.</p>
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
            <p className="ent-empty-subtitle">Ajusta el cajero o desactiva la ocultación de transacciones de prueba.</p>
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
                const isExpanded = expandedSaleId === sale.id;
                const dateOnlyStr = sale.date ? new Date(sale.date).toLocaleDateString('es-VE') : '-';
                const totalBsS = sale.totalBsS > 0
                  ? sale.totalBsS
                  : (sale.totalUSD || 0) * (sale.appliedRate || exchangeRate);
                const detailState = saleDetails[sale.id];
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
                      aria-expanded={isExpanded}
                      onClick={() => toggleExpand(sale.id)}
                      onKeyDown={(e) => handleToggleKeyDown(e, sale.id)}
                      className="d-flex flex-between flex-align-center pb-2 border-bottom cursor-pointer"
                    >
                      <div className="d-flex flex-align-center font-bold hist-sale-id-row">
                        {isExpanded ? <ChevronDown size={18} /> : <ChevronRight size={18} />}
                        <span className="text-primary">{documentLabel} N° {invoiceNum}</span>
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
                      </div>
                    </div>

                    {/* Fila Desplegable de Detalle en Móvil */}
                    {isExpanded && (
                      <div className="border-top-dashed pt-3 hist-fs-08">
                        {detailState?.loading ? (
                          <div className="flex-center p-3 text-muted">
                            <Loader2 className="animate-spin mr-2" size={18} /> Cargando detalles...
                          </div>
                        ) : detailState?.error ? (
                          <div className="alert alert-danger text-xs p-2">{detailState.error}</div>
                        ) : detailState?.data ? (
                          <div className="d-flex flex-column hist-gap-12">

                            <div className="hist-invoice-box">
                              <div className="font-bold text-xs mb-1">
                                {documentLabel} N° {detailState.data.invoiceNumber || sale.id}
                              </div>
                              <div className="text-label font-mono hist-fs-07">
                                Hora de Emisión: <strong className="text-primary font-semibold">{new Date(detailState.data.date || sale.date).toLocaleTimeString('es-VE', { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: true })}</strong>
                              </div>
                            </div>

                            <div>
                              <h4 className="font-bold text-xs hist-h4-sm">📦 Artículos Vendidos ({detailState.data.items?.length || 0})</h4>
                              <div className="border hist-radius-8 overflow-hidden">
                                <table className="cart-table w-full hist-fs-07 hist-cell-pad">
                                  <thead>
                                    <tr>
                                      <th className="text-secondary">Producto</th>
                                      <th className="text-right text-secondary">Cant.</th>
                                      <th className="text-right text-secondary">Subtotal {localCurrencyLabel}</th>
                                    </tr>
                                  </thead>
                                  <tbody>
                                    {(detailState.data.items || []).map((item) => (
                                      <tr key={item.id}>
                                        <td className="font-medium">{item.productName}</td>
                                        <td className="text-right font-mono">{formatQuantity(item.quantity)}</td>
                                        <td className="text-right font-mono font-bold">{formatSecondary(item.subtotalBsS)}</td>
                                      </tr>
                                    ))}
                                  </tbody>
                                </table>
                              </div>
                            </div>

                            {detailState.data.payments?.length > 0 && (
                              <div>
                                <h4 className="font-bold text-xs hist-h4-sm">💳 Métodos de Pago</h4>
                                <div className="d-flex flex-column gap-1">
                                  {detailState.data.payments.map((pay, idx) => (
                                    <div
                                      key={idx}
                                      className="d-flex flex-between flex-align-center border hist-pay-item"
                                    >
                                      <span>{pay.methodName} {pay.reference ? `(Ref: ${pay.reference})` : ''}</span>
                                      <span className="font-bold font-mono">{formatSecondary(pay.amountBsS || 0)}</span>
                                    </div>
                                  ))}
                                </div>
                              </div>
                            )}

                          </div>
                        ) : null}
                      </div>
                    )}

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
                    <th>N° {documentLabel}</th>
                    <th>Fecha / Hora</th>
                    <th>Cliente</th>
                    <th>Cajero</th>
                    <th className="is-right">{`Total ${localCurrencyLabel}`}</th>
                    <th className="is-center">Estado</th>
                    <th className="is-right">Acciones</th>
                  </tr>
                </thead>
                <tbody>
                  {visibleSales.map((sale) => {
                    const isExpanded = expandedSaleId === sale.id;
                    // `dateLocal` es la hora Venezuela que envía el DTO; `date`/`createdAt`
                    // quedan como respaldo para payloads de legado.
                    const saleDate = sale.dateLocal || sale.date || sale.createdAt;
                    const businessDay = sale.businessDay ? String(sale.businessDay).slice(0, 10) : null;
                    const showBusinessDay = businessDay && businessDay !== toIsoLocalDate(saleDate);

                    const totalBsS = sale.totalBsS > 0
                      ? sale.totalBsS
                      : (sale.totalUSD || 0) * (sale.appliedRate || exchangeRate);

                    const detailState = saleDetails[sale.id];
                    const customerName = sale.customerName || 'Consumidor Final';

                    const rawStatus = (sale.status ?? '').toString().trim().toLowerCase();
                    const isCancelled = rawStatus === 'cancelled' || rawStatus === 'anulada' || rawStatus === '2';
                    const isPending = rawStatus === 'pending' || rawStatus === '0';
                    const isOnHold = rawStatus === 'onhold' || rawStatus === '3';
                    const isCompleted = rawStatus === 'completed' || rawStatus === 'pagado' || rawStatus === '1' || (!isCancelled && !isPending && !isOnHold);

                    return (
                      <React.Fragment key={sale.id}>
                        <tr
                          className={`is-clickable${isExpanded ? ' is-selected' : ''}`}
                          tabIndex={0}
                          aria-expanded={isExpanded}
                          onClick={() => toggleExpand(sale.id)}
                          onKeyDown={(e) => handleToggleKeyDown(e, sale.id)}
                        >
                          <td>
                            <span className="hist-invoice">
                              N° {sale.invoiceNumber ? sale.invoiceNumber.toString().padStart(6, '0') : sale.id}
                            </span>
                          </td>

                          <td>
                            <span className="hist-date-main">{formatDate(saleDate)}</span>
                            <span className="hist-date-time">{formatTime(saleDate)}</span>
                            {showBusinessDay && (
                              <span className="hist-date-time" title="Día de negocio asignado por el cierre">
                                Día de negocio: {businessDay}
                              </span>
                            )}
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
                          </td>

                          <td className="is-right">
                            <button
                              type="button"
                              className="ent-btn ent-btn-secondary hist-row-action"
                              onClick={(e) => {
                                e.stopPropagation();
                                toggleExpand(sale.id);
                              }}
                              aria-expanded={isExpanded}
                              title={isExpanded ? 'Cerrar detalle de la venta' : 'Abrir detalle de la venta'}
                            >
                              <Eye size={14} aria-hidden="true" /> Ver
                            </button>
                          </td>
                        </tr>

                        {/* Fila Desplegable de Detalle Escritorio */}
                        {isExpanded && (
                          <tr className="hist-detail-row">
                            <td colSpan={7} className="hist-detail-cell">
                              {detailState?.loading ? (
                                <div className="flex-center p-3 text-muted">
                                  <Loader2 className="animate-spin mr-2" size={18} /> Cargando detalles de la venta...
                                </div>
                              ) : detailState?.error ? (
                                <div className="alert alert-danger text-sm">{detailState.error}</div>
                              ) : detailState?.data ? (
                                <>
                                  <div className="d-flex flex-align-center hist-detail-date-row">
                                    <Calendar size={16} className="flex-shrink-0" />
                                    <span className="font-semibold">
                                      {formatDate(detailState.data.date)} — {formatTime(detailState.data.date)}
                                    </span>
                                  </div>
                                  <div className="grid hist-detail-grid gap-4">

                                  <div>
                                    <h4 className="font-bold mb-2 hist-h4-lg">Artículos Vendidos ({detailState.data.items?.length || 0})</h4>
                                    <div className="border hist-scroll-x">
                                      <table className="cart-table w-full hist-fs-08">
                                        <thead>
                                          <tr>
                                            <th className="text-left text-secondary font-semibold text-nowrap">Producto</th>
                                            <th className="text-right text-secondary font-semibold text-nowrap">Cant.</th>
                                            <th className="text-right text-secondary font-semibold text-nowrap">P. Unidad</th>
                                            <th className="text-right text-secondary font-semibold text-nowrap">Subtotal {localCurrencyLabel}</th>
                                          </tr>
                                        </thead>
                                        <tbody>
                                          {(detailState.data.items || []).map((item) => (
                                            <tr key={item.id}>
                                              <td className="font-medium">{item.productName}</td>
                                               <td className="text-right font-mono">{formatQuantity(item.quantity)}</td>
                                              <td className="text-right font-mono">{formatSecondary(item.unitPriceBsS)}</td>
                                              <td className="text-right font-mono font-bold">{formatSecondary(item.subtotalBsS)}</td>
                                            </tr>
                                          ))}
                                        </tbody>
                                      </table>
                                    </div>
                                  </div>

                                  <div>
                                    <h4 className="font-bold mb-2 hist-h4-lg">Resumen Financiero</h4>
                                    <div className="border text-sm p-3 hist-summary-box">
                                      <div className="d-flex flex-between mb-1">
                                        <span className="text-muted">Cliente:</span>
                                        <span className="font-bold">{detailState.data.customerName || 'Consumidor Final'}</span>
                                      </div>
                                      <div className="d-flex flex-between mb-1">
                                        <span className="text-muted">Cédula / RIF:</span>
                                        <span className="font-bold">{detailState.data.customerCedula || 'V-00000000'}</span>
                                      </div>
                                      {isDual && (
                                        <div className="d-flex flex-between mb-1">
                                          <span className="text-muted">Tasa de Cambio:</span>
                                          <span className="font-bold">{`${localCurrencyLabel} ${formatNumberEs(detailState.data.appliedRate)} / ${primaryCurrencyLabel}`}</span>
                                        </div>
                                      )}
                                      {isDual && (
                                        <div className="d-flex flex-between mb-1">
                                          <span className="text-muted">Total {primaryCurrencyLabel}:</span>
                                          <span className="font-bold">{formatPrimary(effectiveTotalUsd(detailState.data))}</span>
                                        </div>
                                      )}
                                      <div className="d-flex flex-between">
                                        <span className="text-muted">Total {localCurrencyLabel}:</span>
                                        <span className="font-bold text-primary">{formatSecondary(detailState.data.totalBsS || 0)}</span>
                                      </div>
                                    </div>

                                    <h4 className="font-bold mb-2 hist-h4-lg">Métodos de Pago</h4>
                                    {detailState.data.payments?.length > 0 ? (
                                      <div className="d-flex flex-column gap-2">
                                        {detailState.data.payments.map((pay, idx) => (
                                          <div key={idx} className="history-payment-item">
                                            <div>
                                              <div className="font-medium">{pay.methodName}</div>
                                              {pay.reference && <div className="text-xs text-muted">Ref: {pay.reference}</div>}
                                            </div>
                                            <div className="font-bold">
                                              {formatSecondary(pay.amountBsS || 0)}
                                            </div>
                                          </div>
                                        ))}
                                      </div>
                                    ) : (
                                      <div className="text-muted text-sm">No hay registros de pago.</div>
                                    )}
                                  </div>

                                  </div>
                                </>
                              ) : null}
                            </td>
                          </tr>
                        )}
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
        {totalCount > 0 && (
          <EnterprisePagination
            currentPage={currentPage}
            totalPages={totalPages}
            totalCount={totalCount}
            pageSize={PAGE_SIZE}
            onPageChange={handlePageChange}
            loading={loading}
            itemLabel="ventas"
            leading={(
              <span
                className="hist-period-total"
                title="Suma de las ventas visibles en la página actual"
              >
                Total del período: <strong>{formatSecondary(visiblePeriodTotals.local)}</strong>
                {isDual && (
                  <>
                    {' · '}
                    <strong>{formatPrimary(visiblePeriodTotals.primary)}</strong>
                  </>
                )}
              </span>
            )}
          />
        )}
      </section>
      )}
    </div>
  );
}
