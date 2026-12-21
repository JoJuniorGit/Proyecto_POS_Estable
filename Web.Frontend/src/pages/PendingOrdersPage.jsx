import { useState, useEffect, useCallback, useMemo, useRef } from 'react';
import { getPendingSalesPage, completeSale, addPaymentsBatchToHoldSale, cancelSale, claimSale, releaseSale } from '../services/salesApi';
import { resolvePaginationState } from '../services/api';
import { useExchangeRate } from '../context/ExchangeRateContext';
import { useAuth } from '../context/AuthContext';
import CheckoutModal from '../components/checkout/CheckoutModal';
import EditSaleModal from '../components/pos/EditSaleModal';
import SuccessScreen from '../components/checkout/SuccessScreen';
import Modal from '../components/ui/Modal';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import PendingOrderDesktopRow from '../components/pending/PendingOrderDesktopRow';
import PendingOrderMobileCard from '../components/pending/PendingOrderMobileCard';
import OrderDetailModal from '../components/shared/OrderDetailModal';
import { effectiveTotalUsd, formatDate, formatTime } from '../utils/formatters';
import { resolveUnitOfMeasureLabel } from '../utils/unitOfMeasure';
import { useTopbarConfig } from '../context/TopbarContext';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../components/register/registerFormLogic';
import useDebounce from '../hooks/useDebounce';
import { createCoalescedTrigger } from '../utils/signalrDebounce';
import { useMediaQuery } from '../utils/useMediaQuery';
import { getLockInfo } from '../utils/holdLock';
import { createHoldOrderLockController } from '../utils/holdOrderLockController';
import { generateIdempotencyKey } from '../utils/idempotency.js';
import { normalizeOptionalPaymentReference } from '../utils/paymentReference';
import { Search, Loader2, Clock, RefreshCw, Trash2, AlertTriangle, X, Pencil, CheckCircle2 } from 'lucide-react';
import RoleGuard from '../navigation/RoleGuard';
import './PendingOrdersPage.css';

/**
 * 8.211-T4b2b2b (S9): etiquetas del perfil monetario activo para cuentas abiertas. En `Single`
 * no hay tasa ni segunda moneda que mostrar.
 * @param {{ mode?: string, primaryCurrencyCode?: string, secondaryCurrencyCode?: string }} profile
 */
export function resolvePendingOrdersCurrencyLabels(profile) {
  const local = resolveLocalCurrencyProfile(profile);
  return {
    isDual: local.isDual,
    primaryLabel: displayCurrencyCode(profile?.primaryCurrencyCode) || 'USD',
    localLabel: local.label || 'Bs.S',
  };
}

/**
 * Total visible de pedidos: nunca 0 cuando la página trajo filas aunque el servidor/proxy
 * omita X-Total-Count.
 * @param {unknown} totalCount
 * @param {number} visibleCount
 * @returns {number}
 */
export function resolvePendingCount(totalCount, visibleCount = 0) {
  const total = Number(totalCount);
  if (Number.isFinite(total) && total > 0) return Math.floor(total);
  const visible = Number(visibleCount);
  return Number.isFinite(visible) && visible > 0 ? Math.floor(visible) : 0;
}

/** Pluralización del contador: 1 pedido / {n} pedidos. */
export function formatPendingCountLabel(count) {
  const normalized = Math.max(0, Math.floor(Number(count) || 0));
  return normalized === 1 ? '1 pedido' : `${normalized} pedidos`;
}

/**
 * Proyección pura del pedido guardado para el detalle. Mantiene el mismo contrato que
 * `OrderDetailProjection.FromPendingSale` de WPF.
 */
export function buildPendingDetailModel(sale, exchangeRate) {
  if (!sale) return null;

  return {
    title: `Pedido #${sale.id}`,
    subtitle: `Guardado: ${formatDate(sale.date)} · ${formatTime(sale.date)}`,
    statusLabel: 'En espera',
    statusTone: 'info',
    customerName: sale.customerName || sale.customer?.name || 'Consumidor Final',
    customerDocument: sale.customerCedula || sale.customer?.cedulaOrRif || null,
    customerPhone: sale.customer?.phone || sale.customerPhone || null,
    operatorLabel: 'Atendido por',
    operatorName: sale.cashierName || 'Usuario Desconocido',
    items: (sale.items || []).map((item, idx) => {
      const unitLabel = resolveUnitOfMeasureLabel(item.unitOfMeasure);
      return {
        id: item.id ?? idx,
        productName: item.productName,
        quantity: item.quantity,
        unitPriceLocal: item.unitPriceBsS,
        unitPricePrimary: item.unitPrice,
        subtotalLocal: item.subtotalBsS,
        subtotalPrimary: item.subtotal,
        unitLabel: unitLabel === 'Und' ? null : unitLabel,
      };
    }),
    payments: (sale.payments || []).map((payment, idx) => ({
      id: payment.id ?? idx,
      methodName: payment.paymentMethodName || 'Método de pago',
      reference: payment.referenceNumber || null,
      amountLocal: payment.amountBsS ?? payment.amountLocal ?? 0,
      amountPrimary: payment.amount ?? 0,
      date: payment.createdAt || payment.date || sale.date,
    })),
    rateLabel: 'Tasa vigente',
    rateValue: sale.appliedRate || exchangeRate,
    primaryTotal: effectiveTotalUsd(sale),
    localTotal: sale.totalBsS || 0,
    primaryTotalLabel: 'Total',
  };
}

export default function PendingOrdersPage() {
  return (
    <RoleGuard view="pending">
      <PendingOrdersPageContent />
    </RoleGuard>
  );
}

/**
 * 14B/S3: normalización del abono parcial en paridad con CheckoutModal. Conserva la moneda del
 * saldo a favor (`customerCreditCurrency`) y el monto primario (`amountUSD`) que aporta el modal.
 * @param {Array<object>} paymentList
 * @param {number} exchangeRate
 * @returns {Array<object>}
 */
export function buildPendingAbonoPayments(paymentList, exchangeRate) {
  return (paymentList || []).map((p) => ({
    paymentMethodId: p.paymentMethodId,
    ...(p.customerCreditCurrency ? { customerCreditCurrency: p.customerCreditCurrency } : {}),
    amountUSD: p.amountUSD ?? p.amount ?? 0,
    amountBsS: p.amountBsS || p.amountLocal,
    exchangeRate,
    referenceNumber: normalizeOptionalPaymentReference(p.referenceNumber),
  }));
}

/**
 * S3 (#3): firma del intento lógico de abono parcial (venta + métodos/montos), sin la tasa viva.
 * Un tick BCV no cambia la intención del cobro y no debe rotar la Idempotency-Key.
 * @param {number} saleId
 * @param {Array<object>} normalizedPayments
 * @returns {string}
 */
function buildPendingAbonoIntentSignature(saleId, normalizedPayments) {
  return JSON.stringify({
    saleId,
    payments: normalizedPayments.map((payment) => ({
      paymentMethodId: payment.paymentMethodId,
      ...(payment.customerCreditCurrency ? { customerCreditCurrency: payment.customerCreditCurrency } : {}),
      amountUSD: payment.amountUSD,
      amountBsS: payment.amountBsS,
      referenceNumber: payment.referenceNumber,
    })),
  });
}

/**
 * S3 (#3): resuelve el intento congelado `{ signature, key, payloadSnapshot }` de un abono
 * parcial. La misma intención reutiliza clave y snapshot (con la tasa original); una edición
 * de montos/métodos rota el intento.
 * @param {{ signature: string, key: string, payloadSnapshot?: Array<object> } | undefined} batch
 * @param {{ saleId: number, paymentList: Array<object>, exchangeRate: number }} intent
 * @returns {{ signature: string, key: string, payloadSnapshot: Array<object> }}
 */
export function resolvePendingAbonoAttempt(batch, { saleId, paymentList, exchangeRate }) {
  const normalizedPayments = buildPendingAbonoPayments(paymentList, exchangeRate);
  const abonoSignature = buildPendingAbonoIntentSignature(saleId, normalizedPayments);
  if (!batch || batch.signature !== abonoSignature || !batch.payloadSnapshot) {
    return {
      signature: abonoSignature,
      key: generateIdempotencyKey('abono-batch'),
      payloadSnapshot: normalizedPayments,
    };
  }
  return batch;
}

/**
 * S3 (#3): solo un 4xx confirmado descarta el intento congelado; red/timeout/5xx lo conservan
 * para que el reintento reuse la misma Idempotency-Key y el mismo payload.
 * @param {unknown} err
 * @returns {boolean}
 */
export function isConfirmedPendingAbonoRejection(err) {
  const status = Number(err?.status);
  return Number.isFinite(status) && status >= 400 && status < 500;
}

/**
 * S3 (#3): congela el intento de liquidación total (tasa, pagos, redondeo y custodia) por
 * venta + Idempotency-Key. Un reintento con la misma clave reenvía el snapshot original aunque
 * la tasa BCV haya cambiado; una edición explícita en CheckoutModal rota la clave.
 * @param {{ saleId: number, idempotencyKey: string, payloadSnapshot: object } | undefined} attempt
 * @param {{ saleId: number, idempotencyKey: string, paymentList: Array<object>, roundingAdjustment: number, isPendingPickup: boolean, exchangeRate: number }} intent
 * @returns {{ saleId: number, idempotencyKey: string, payloadSnapshot: object }}
 */
export function resolvePendingLiquidationAttempt(attempt, {
  saleId,
  idempotencyKey,
  paymentList,
  roundingAdjustment = 0,
  isPendingPickup = false,
  exchangeRate,
}) {
  const attemptKey = idempotencyKey || generateIdempotencyKey('sale-complete');
  if (
    attempt
    && attempt.saleId === saleId
    && attempt.idempotencyKey === attemptKey
    && attempt.payloadSnapshot
  ) {
    return attempt;
  }
  return {
    saleId,
    idempotencyKey: attemptKey,
    payloadSnapshot: {
      exchangeRate: Number(exchangeRate) || 0,
      payments: (paymentList || []).map((payment) => ({ ...payment })),
      roundingAdjustment: Number(roundingAdjustment) || 0,
      isPendingPickup: Boolean(isPendingPickup),
    },
  };
}

function PendingOrdersPageContent() {
  const [sales, setSales] = useState([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(null);
  const [detailSaleId, setDetailSaleId] = useState(null);
  const [isDeleting, setIsDeleting] = useState(false);
  const [showConfirmCancel, setShowConfirmCancel] = useState(false);
  const [searchQuery, setSearchQuery] = useState('');
  const [completedLiquidation, setCompletedLiquidation] = useState(null);

  const { exchangeRate } = useExchangeRate();
  const { profile: monetaryProfile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual, localLabel } = resolvePendingOrdersCurrencyLabels(monetaryProfile);
  const { user } = useAuth();
  const currentUserId = user?.id;

  const abonoBatchKeysRef = useRef(new Map());
  const fullLiquidationAttemptsRef = useRef(new Map());
  const detailActionLockRef = useRef(false);
  const cancelLockRef = useRef(false);

  // Modals state
  const [selectedSaleForCheckout, setSelectedSaleForCheckout] = useState(null);
  const [selectedSaleForEdit, setSelectedSaleForEdit] = useState(null);

  const pageSize = 25;
  const isMobile = useMediaQuery('(max-width: 768px)');
  const [currentPage, setCurrentPage] = useState(1);
  const [totalCount, setTotalCount] = useState(0);
  const [totalPages, setTotalPages] = useState(1);
  const [appliedSearch, setAppliedSearch] = useState('');
  const requestIdRef = useRef(0);
  const debouncedSearch = useDebounce(searchQuery, 300);

  // S1/S5: the debounced search is applied together with the page reset so the
  // filter transition issues a single request for page 1.
  useEffect(() => {
    setAppliedSearch(debouncedSearch.trim());
    setCurrentPage(1);
  }, [debouncedSearch]);

  const loadPendingData = useCallback(async () => {
    const requestId = ++requestIdRef.current;
    setLoading(true);
    setError(null);
    try {
      const { items, totalCount: total } = await getPendingSalesPage({
        limit: pageSize,
        offset: (currentPage - 1) * pageSize,
        search: appliedSearch,
      });
      if (requestId !== requestIdRef.current) return;

      const pagination = resolvePaginationState(
        resolvePendingCount(total, items?.length || 0),
        currentPage,
        pageSize,
      );
      setTotalCount(pagination.totalCount);
      setTotalPages(pagination.totalPages);

      // S5: an out-of-range page is clamped after the reload and refetched.
      if (pagination.currentPage !== currentPage) {
        setCurrentPage(pagination.currentPage);
        return;
      }

      setSales(items || []);
    } catch (err) {
      if (requestId !== requestIdRef.current) return;
      console.error(err);
      setError('No se pudieron cargar los pedidos guardados.');
    } finally {
      if (requestId === requestIdRef.current) setLoading(false);
    }
  }, [currentPage, appliedSearch]);

  const controller = useMemo(
    () => createHoldOrderLockController({ claimSale, releaseSale, reload: loadPendingData, onError: setError }),
    [loadPendingData, setError]
  );

  const handlePageChange = useCallback((page) => {
    setDetailSaleId(null);
    setCurrentPage(page);
  }, []);

  useEffect(() => {
    // Wait for the debounced search to be applied to page 1 before requesting.
    if (appliedSearch !== debouncedSearch.trim()) return;
    loadPendingData();
  }, [loadPendingData, appliedSearch, debouncedSearch]);

  useEffect(() => {
    const trigger = createCoalescedTrigger(() => loadPendingData());
    const handleRefreshSignal = () => trigger.schedule();
    window.addEventListener('onHoldSalesUpdated', handleRefreshSignal);

    return () => {
      window.removeEventListener('onHoldSalesUpdated', handleRefreshSignal);
      trigger.cancel();
    };
  }, [loadPendingData]);

  useEffect(() => {
    return () => {
      controller.releaseActive();
    };
  }, [controller]);

  const handleViewDetail = useCallback((sale) => {
    if (!sale) return;
    setDetailSaleId(sale.id);
  }, []);

  const detailSaleIndex = detailSaleId == null ? -1 : sales.findIndex((s) => s.id === detailSaleId);
  const detailSale = detailSaleIndex >= 0 ? sales[detailSaleIndex] : null;
  const detailModalModel = buildPendingDetailModel(detailSale, exchangeRate);
  const detailLockInfo = detailSale ? getLockInfo(detailSale, currentUserId) : null;
  const detailActionBusy = isDeleting
    || Boolean(selectedSaleForCheckout)
    || Boolean(selectedSaleForEdit);

  useEffect(() => {
    if (detailSaleId == null) return;
    if (!sales.some((sale) => sale.id === detailSaleId)) {
      setDetailSaleId(null);
    }
  }, [sales, detailSaleId]);

  const releaseActiveLock = useCallback(() => controller.releaseActive(), [controller]);

  const clearSearch = useCallback(() => {
    setSearchQuery('');
    setAppliedSearch('');
    setCurrentPage(1);
  }, []);

  const handleStartCheckout = async (sale) => {
    if (!sale || detailActionBusy || detailActionLockRef.current) return;
    detailActionLockRef.current = true;
    try {
      const claimed = await controller.start(sale, 'Checkout', currentUserId);
      if (claimed) setSelectedSaleForCheckout(sale);
    } finally {
      detailActionLockRef.current = false;
    }
  };

  const handleEditSale = async (sale) => {
    if (!sale || detailActionBusy || detailActionLockRef.current) return;
    detailActionLockRef.current = true;
    try {
      const claimed = await controller.start(sale, 'Editing', currentUserId);
      if (claimed) setSelectedSaleForEdit(sale);
    } finally {
      detailActionLockRef.current = false;
    }
  };

  const handleCancelRequest = useCallback((sale) => {
    if (!sale) return;
    setDetailSaleId(sale.id);
    setShowConfirmCancel(true);
  }, []);

  const handleCloseCheckout = async () => {
    if (selectedSaleForCheckout?.id != null) {
      abonoBatchKeysRef.current.delete(selectedSaleForCheckout.id);
      fullLiquidationAttemptsRef.current.delete(selectedSaleForCheckout.id);
    }
    setSelectedSaleForCheckout(null);
    await releaseActiveLock();
    await loadPendingData();
  };

  const handleCloseEdit = async () => {
    setSelectedSaleForEdit(null);
    await releaseActiveLock();
    await loadPendingData();
  };

  const handleCreditCheckoutSuccess = async () => {
    if (selectedSaleForCheckout?.id != null) {
      abonoBatchKeysRef.current.delete(selectedSaleForCheckout.id);
      fullLiquidationAttemptsRef.current.delete(selectedSaleForCheckout.id);
    }
    setSelectedSaleForCheckout(null);
    setDetailSaleId(null);
    await releaseActiveLock();
    await loadPendingData();
    window.dispatchEvent(new CustomEvent('onHoldSalesUpdated'));
  };

  const hasDetailPayments = Boolean(
    (detailSale?.totalPaidUSD || 0) > 0 || (detailSale?.payments?.length || 0) > 0
  );
  const detailLockedByOther = Boolean(detailLockInfo?.isLockedByOther);
  const canCheckoutDetail = Boolean(detailSale) && !detailLockedByOther && !detailActionBusy;
  const canEditDetail = Boolean(detailSale) && !detailLockedByOther && !detailActionBusy;
  const canCancelDetail = Boolean(detailSale)
    && !hasDetailPayments
    && !detailLockedByOther
    && !detailActionBusy;

  const detailCheckoutTitle = detailLockedByOther
    ? detailLockInfo.label
    : (detailActionBusy ? 'Procesando...' : 'Cobrar pedido');

  const detailEditTitle = detailLockedByOther
    ? detailLockInfo.label
    : (detailActionBusy ? 'Procesando...' : 'Editar pedido');

  const detailCancelTitle = detailLockedByOther
    ? detailLockInfo.label
    : (hasDetailPayments
        ? 'No se puede anular un pedido con abonos acumulados'
        : (detailActionBusy ? 'Procesando...' : 'Anular pedido'));

  const handleConfirmCancelSale = async () => {
    if (!detailSale || !canCancelDetail || cancelLockRef.current) return;
    const targetSale = detailSale;
    cancelLockRef.current = true;
    setIsDeleting(true);
    setError(null);
    try {
      const claimed = await controller.start(targetSale, 'Editing', currentUserId);
      if (!claimed) {
        setShowConfirmCancel(false);
        return;
      }

      try {
        await cancelSale(targetSale.id);
        setShowConfirmCancel(false);
        setDetailSaleId(null);
        await loadPendingData();
        window.dispatchEvent(new CustomEvent('onHoldSalesUpdated'));
      } catch (err) {
        console.error('[PendingOrdersPage] Error al anular pedido:', err);
        setError(err.message || 'Error al anular el pedido.');
        setShowConfirmCancel(false);
      } finally {
        await controller.releaseActive();
      }
    } finally {
      setIsDeleting(false);
      cancelLockRef.current = false;
    }
  };

  const pageTotalLocal = sales.reduce((acc, sale) => acc + (Number(sale.totalBsS) || 0), 0);
  const pageTotalPrimary = sales.reduce((acc, sale) => acc + effectiveTotalUsd(sale), 0);
  const displayedCount = resolvePendingCount(totalCount, sales.length);
  const hasActiveSearch = Boolean(appliedSearch || searchQuery.trim());
  const showInitialLoading = loading && sales.length === 0;
  const showEmptyState = !loading && sales.length === 0 && !error;

  const loadingBlock = (
    <div className="ent-loading" role="status">
      <Loader2 size={20} className="animate-spin" aria-hidden="true" />
      Cargando pedidos guardados...
    </div>
  );

  const emptyBlock = (
    <div className="ent-empty">
      <span className="ent-empty-icon" aria-hidden="true">
        <Clock size={26} />
      </span>
      <p className="ent-empty-title">
        {hasActiveSearch ? 'No hay pedidos que coincidan con la búsqueda.' : 'No hay pedidos en espera pendientes.'}
      </p>
      <p className="ent-empty-subtitle">
        {hasActiveSearch
          ? 'Revisa la cédula/RIF o el número de pedido, o limpia la búsqueda para ver todos los pedidos guardados.'
          : 'Los pedidos que guardes aparecerán aquí, listos para revisar, editar o cobrar en caja.'}
      </p>
      {hasActiveSearch && (
        <div className="ent-empty-actions">
          <button type="button" className="ent-btn ent-btn-secondary" onClick={clearSearch}>
            <X size={14} aria-hidden="true" /> Limpiar búsqueda
          </button>
        </div>
      )}
    </div>
  );

  const paginationFooter = (
    <EnterprisePagination
      currentPage={currentPage}
      totalPages={totalPages}
      totalCount={displayedCount}
      onPageChange={handlePageChange}
      loading={loading}
      itemLabel="pedidos"
      itemLabelSingular="pedido"
      pageSize={pageSize}
    />
  );

  let desktopBody;
  if (showInitialLoading) {
    desktopBody = loadingBlock;
  } else if (showEmptyState) {
    desktopBody = emptyBlock;
  } else {
    desktopBody = (
      <>
        <div className="ent-table-scroll">
          <table className="ent-table ent-table--caps ppo-table">
            <thead>
              <tr>
                <th>Pedido / Fecha</th>
                <th>Cliente</th>
                <th className="is-right">Total</th>
                <th className="ppo-actions-head" />
              </tr>
            </thead>
            <tbody>
              {sales.map((sale) => (
                <PendingOrderDesktopRow
                  key={sale.id}
                  sale={sale}
                  isSelected={detailSaleId === sale.id}
                  lockInfo={getLockInfo(sale, currentUserId)}
                  onViewDetail={handleViewDetail}
                />
              ))}
            </tbody>
          </table>
        </div>
        {paginationFooter}
      </>
    );
  }

  useTopbarConfig(() => ({
    icon: Clock,
    title: 'Pedidos Guardados',
    subtitle: `Pedidos en espera listos para revisar, editar o cobrar en caja. Gestiona abonos en ${localLabel} protegidos contra devaluación.`,
    actions: (
      <div className="ent-page-actions ppo-header-actions">
        <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={loadPendingData} disabled={loading}>
          <RefreshCw size={15} className={loading ? 'spin' : ''} aria-hidden="true" /> Actualizar
        </button>
      </div>
    ),
  }), [localLabel, loadPendingData, loading]);

  const toolbarContent = (
    <>
      <div className="ent-search ppo-search">
        <Search size={16} className="ent-search-icon" aria-hidden="true" />
        <input
          type="text"
          maxLength={120}
          value={searchQuery}
          onChange={(e) => setSearchQuery(e.target.value)}
          placeholder="Buscar por cliente, cédula/RIF o N° de pedido..."
          aria-label="Buscar pedidos"
        />
        {searchQuery && (
          <button
            type="button"
            className="ent-search-clear"
            onClick={clearSearch}
            title="Limpiar búsqueda"
            aria-label="Limpiar búsqueda"
          >
            <X size={15} />
          </button>
        )}
      </div>

      <span className="ent-pill is-accent ppo-count-pill">
        En espera: <strong>{formatPendingCountLabel(displayedCount)}</strong>
      </span>

      <span className="ent-pill ppo-page-total-pill">
        <span className="ppo-page-total-label">Total de esta página:</span>
        <strong className="ppo-page-total-value">{formatSecondary(pageTotalLocal)}</strong>
        {isDual && (
          <>
            <span className="ppo-page-total-sep" aria-hidden="true">·</span>
            <span className="ppo-page-total-secondary">{formatPrimary(pageTotalPrimary)}</span>
          </>
        )}
      </span>
    </>
  );

  return (
    <div className="ent-page pending-orders-container ppo-container">
      {error && (
        <div className="alert-box danger-alert" role="alert">
          {error}
        </div>
      )}

      {isMobile ? (
        <>
          <div className="ent-toolbar-card ppo-toolbar">{toolbarContent}</div>
          {showInitialLoading && <div className="ent-card">{loadingBlock}</div>}
          {showEmptyState && <div className="ent-card">{emptyBlock}</div>}
          {!showInitialLoading && !showEmptyState && (
            <>
              <div className="pending-mobile-view ppo-mobile-list">
                {sales.map((sale) => (
                  <PendingOrderMobileCard
                    key={sale.id}
                    sale={sale}
                    lockInfo={getLockInfo(sale, currentUserId)}
                    exchangeRate={exchangeRate}
                    onViewDetail={handleViewDetail}
                  />
                ))}
              </div>
              <div className="ent-table-card ppo-mobile-pagination">
                {paginationFooter}
              </div>
            </>
          )}
        </>
      ) : (
        <section className="ent-table-card ppo-table-card">
          <div className="ppo-table-toolbar">{toolbarContent}</div>
          {desktopBody}
        </section>
      )}

      {/* Detalle primero en el DOM para que los modales hijos (cobro/edición/anulación)
          se apilen visualmente encima. */}
      <OrderDetailModal
        isOpen={Boolean(detailModalModel)}
        onClose={() => setDetailSaleId(null)}
        detail={detailModalModel}
        ariaLabel={detailSale ? `Detalle del pedido #${detailSale.id}` : 'Detalle del pedido'}
        canGoPrevious={detailSaleIndex > 0}
        canGoNext={detailSaleIndex >= 0 && detailSaleIndex < sales.length - 1}
        onPrevious={() => {
          if (detailSaleIndex > 0) {
            setDetailSaleId(sales[detailSaleIndex - 1].id);
          }
        }}
        onNext={() => {
          if (detailSaleIndex >= 0 && detailSaleIndex < sales.length - 1) {
            setDetailSaleId(sales[detailSaleIndex + 1].id);
          }
        }}
        footerActions={detailSale && (
          <div className="ppo-detail-actions">
            <button
              type="button"
              className="ent-btn ent-btn-secondary ppo-detail-cancel-btn"
              onClick={() => handleCancelRequest(detailSale)}
              disabled={!canCancelDetail}
              title={detailCancelTitle}
              data-testid="pending-detail-cancel"
            >
              {isDeleting ? <Loader2 size={15} className="animate-spin" aria-hidden="true" /> : <Trash2 size={15} aria-hidden="true" />}
              Anular
            </button>
            <button
              type="button"
              className="ent-btn ent-btn-secondary"
              onClick={() => handleEditSale(detailSale)}
              disabled={!canEditDetail}
              title={detailEditTitle}
              data-testid="pending-detail-edit"
            >
              <Pencil size={15} aria-hidden="true" /> Editar
            </button>
            <button
              type="button"
              className="ent-btn ent-btn-primary"
              onClick={() => handleStartCheckout(detailSale)}
              disabled={!canCheckoutDetail}
              title={detailCheckoutTitle}
              data-testid="pending-detail-checkout"
            >
              <CheckCircle2 size={15} aria-hidden="true" /> Cobrar
            </button>
          </div>
        )}
      />

      {/* Checkout Modal for Completing OnHold Sales */}
      {selectedSaleForCheckout && (
        <CheckoutModal
          isOpen={!!selectedSaleForCheckout}
          onClose={handleCloseCheckout}
          onSuccess={handleCreditCheckoutSuccess}
          overrideSale={selectedSaleForCheckout}
          onCompleteSale={async (paymentList, roundingAdjustment, isPendingPickup, idempotencyKey, isFullLiquidation, frozenExchangeRate) => {
            try {
              const targetSaleId = selectedSaleForCheckout.id;

              // CLEAN-05-RES: la liquidación total la decide el preview del servidor
              // (`isFullyPaid`); la UI no recalcula una tolerancia local.
              if (isFullLiquidation) {
                const attempt = resolvePendingLiquidationAttempt(
                  fullLiquidationAttemptsRef.current.get(targetSaleId),
                  {
                    saleId: targetSaleId,
                    idempotencyKey,
                    paymentList,
                    roundingAdjustment,
                    isPendingPickup,
                    exchangeRate: frozenExchangeRate ?? exchangeRate,
                  }
                );
                fullLiquidationAttemptsRef.current.set(targetSaleId, attempt);
                let invoiceNumber;
                try {
                  const frozenSnapshot = attempt.payloadSnapshot;
                  invoiceNumber = await completeSale(
                    targetSaleId,
                    frozenSnapshot.exchangeRate,
                    frozenSnapshot.payments,
                    frozenSnapshot.roundingAdjustment,
                    null,
                    frozenSnapshot.isPendingPickup,
                    attempt.idempotencyKey
                  );
                } catch (err) {
                  if (isConfirmedPendingAbonoRejection(err)) {
                    fullLiquidationAttemptsRef.current.delete(targetSaleId);
                  }
                  throw err;
                }
                fullLiquidationAttemptsRef.current.delete(targetSaleId);
                setSelectedSaleForCheckout(null);
                setDetailSaleId(null);
                await releaseActiveLock();
                await loadPendingData();
                window.dispatchEvent(new CustomEvent('onHoldSalesUpdated'));
                window.dispatchEvent(new CustomEvent('pendingPickupsUpdated'));

                if (attempt.payloadSnapshot.isPendingPickup) {
                  setCompletedLiquidation({
                    invoiceNumber: invoiceNumber > 0 ? invoiceNumber : targetSaleId,
                    title: "¡Pedido Pagado y Enviado a Retiros Pendientes!",
                    badgeText: `Factura N° ${invoiceNumber > 0 ? invoiceNumber.toString().padStart(6, '0') : targetSaleId}`,
                    message: "La factura fue pagada al 100% y los productos quedaron resguardados en custodia para su retiro físico posterior.",
                    buttonText: "Aceptar"
                  });
                } else {
                  setCompletedLiquidation({
                    invoiceNumber: invoiceNumber > 0 ? invoiceNumber : targetSaleId,
                    title: "¡Pedido Liquidado con Éxito!",
                    badgeText: `Factura N° ${invoiceNumber > 0 ? invoiceNumber.toString().padStart(6, '0') : targetSaleId}`,
                    message: "La factura fue completada en su totalidad y el inventario ha sido descontado correctamente.",
                    buttonText: "Aceptar"
                  });
                }
              } else {
                let batch = abonoBatchKeysRef.current.get(targetSaleId);
                batch = resolvePendingAbonoAttempt(batch, {
                  saleId: targetSaleId,
                  paymentList,
                  exchangeRate,
                });
                abonoBatchKeysRef.current.set(targetSaleId, batch);
                try {
                  await addPaymentsBatchToHoldSale(
                    targetSaleId,
                    batch.payloadSnapshot,
                    batch.key
                  );
                } catch (err) {
                  if (isConfirmedPendingAbonoRejection(err)) {
                    abonoBatchKeysRef.current.delete(targetSaleId);
                  }
                  throw err;
                }
                abonoBatchKeysRef.current.delete(targetSaleId);
                setSelectedSaleForCheckout(null);
                await releaseActiveLock();
                await loadPendingData();
                window.dispatchEvent(new CustomEvent('onHoldSalesUpdated'));

                setCompletedLiquidation({
                  invoiceNumber: null,
                  title: "¡Abono Registrado con Éxito!",
                  badgeText: `Pedido N° #${targetSaleId}`,
                  message: "El abono fue registrado exitosamente en el historial de abonos anti-devaluación del pedido.",
                  buttonText: "Aceptar"
                });
              }
            } catch (err) {
              setError(err.message || 'Error al procesar la operación.');
              throw err;
            }
          }}
        />
      )}

      {/* Overlay de Éxito / Confirmación de Liquidación */}
      {completedLiquidation && (
        <SuccessScreen
          invoiceNumber={completedLiquidation.invoiceNumber}
          title={completedLiquidation.title}
          badgeText={completedLiquidation.badgeText}
          message={completedLiquidation.message}
          buttonText={completedLiquidation.buttonText}
          type="checkout"
          onClose={() => setCompletedLiquidation(null)}
        />
      )}

      {/* Modal Dedicado de Edición de Pedido en Espera */}
      {selectedSaleForEdit && (
        <EditSaleModal
          isOpen={!!selectedSaleForEdit}
          onClose={handleCloseEdit}
          sale={selectedSaleForEdit}
          exchangeRate={exchangeRate}
          onSuccess={() => setError(null)}
        />
      )}

      {/* Modal de Confirmación Estilizado para Anulación desde el Detalle */}
      {showConfirmCancel && detailSale && (
        <Modal isOpen={true} onClose={() => setShowConfirmCancel(false)} title="Confirmar Anulación de Pedido" maxWidth="440px">
          <div className="text-center py-2">
            <div className="ppo-cancel-icon">
              <AlertTriangle size={24} />
            </div>
            <h3 className="font-bold text-base mb-2 text-primary">¿Está seguro de que desea anular el Pedido #{detailSale.id}?</h3>
            <p className="text-xs text-muted mb-2 ppo-confirm-note">
              Cliente: <strong>{detailSale.customerName || detailSale.customer?.name || 'Consumidor Final'}</strong>
              {' · '}Monto: <strong>{formatSecondary(detailSale.totalBsS || 0)}</strong>
            </p>
            <p className="text-xs text-muted mb-4 ppo-confirm-note">
              Esta acción anulará el pedido sin descontar caja y liberará las reservas asociadas. Esta acción no se puede deshacer.
            </p>
            <div className="d-flex justify-center gap-3">
              <button type="button" className="btn btn-outline" onClick={() => setShowConfirmCancel(false)} disabled={isDeleting}>
                Cancelar
              </button>
              <button type="button" className="btn btn-danger d-inline-flex flex-align-center gap-1" onClick={handleConfirmCancelSale} disabled={isDeleting} data-testid="pending-cancel-confirm">
                {isDeleting ? <Loader2 size={16} className="animate-spin" /> : <Trash2 size={16} />}
                Sí, Anular Pedido
              </button>
            </div>
          </div>
        </Modal>
      )}

    </div>
  );
}
