import { useCallback, useEffect, useRef, useState } from 'react';
import RoleGuard from '../navigation/RoleGuard';
import { useAuth } from '../context/AuthContext';
import { normalizeRole } from '../navigation/roleViews';
import useDebounce from '../hooks/useDebounce';
import { createCoalescedTrigger } from '../utils/signalrDebounce';
import {
  cancelCreditSale,
  claimCustomerCredit,
  getCreditPaymentReceipt,
  getCreditReceivables,
  getCreditSaleReceipt,
  heartbeatCustomerCredit,
  releaseCustomerCredit,
} from '../services/creditApi';
import { getSaleHistoryDetail } from '../services/historyApi';
import { resolvePaginationState } from '../services/api';
import Modal from '../components/ui/Modal';
import ConfirmModal from '../components/ui/ConfirmModal';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import RowActionsMenu from '../components/shared/RowActionsMenu';
import OrderDetailModal from '../components/shared/OrderDetailModal';
import ResourceLockBadge from '../components/shared/ResourceLockBadge';
import ResourceLockBanner from '../components/shared/ResourceLockBanner';
import { useClaimLease } from '../hooks/useClaimLease';
import { formatLockTooltip, isClaimConflictError, isLockedByOther } from '../utils/resourceLock';
import { useTopbarConfig } from '../context/TopbarContext';
import CreditPaymentModal from '../components/credit/CreditPaymentModal';
import CreditStatementModal from '../components/credit/CreditStatementModal';
import { useExchangeReturn } from '../context/ExchangeReturnContext';
import { getReturnTicket, resolveReturnTicket } from '../services/salesReturnApi';
import { getClaimSessionId } from '../utils/claimSession';
import RegisterReturnModal from '../components/returns/RegisterReturnModal';
import ReturnTicketModal from '../components/returns/ReturnTicketModal';
import CreditReceivablesPaidSection from '../components/credit/CreditReceivablesPaidSection';
import CreditReceivablesAdvancesSection from '../components/credit/CreditReceivablesAdvancesSection';
import {
  canReturnReceivable,
  formatDateVe,
  hasOverdueAlert,
  isReceivableCancelable,
  isReceivableOpen,
  RECEIVABLE_STATUS_OPTIONS,
} from '../components/credit/creditLogic';
import {
  creditPaymentReceiptFileName,
  creditSaleReceiptFileName,
  saveReceiptBlob,
} from '../components/credit/receipts';
import { formatNumberEs } from '../utils/formatters';
import { roundBs } from '../utils/money';
import { resolveUserFacingError } from '../utils/userFacingError';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../components/register/registerFormLogic';
import {
  AlertTriangle,
  CheckCircle2,
  Download,
  Eye,
  FileText,
  HandCoins,
  Loader2,
  RefreshCw,
  Search,
  Trash2,
  Undo2,
  Unlock,
  Wallet,
  X,
} from 'lucide-react';
import '../components/credit/credit.css';

/**
 * 8.211-T4b2b2b (S9): etiquetas del perfil monetario activo para cartera CxC. La deuda se
 * denomina en la primaria; las columnas locales y la tasa sólo se muestran en `Dual`.
 * @param {{ mode?: string, primaryCurrencyCode?: string, secondaryCurrencyCode?: string }} profile
 */
export function resolveCreditReceivablesCurrencyLabels(profile) {
  const local = resolveLocalCurrencyProfile(profile);
  return {
    isDual: local.isDual,
    primaryLabel: displayCurrencyCode(profile?.primaryCurrencyCode) || 'USD',
    localLabel: local.label || 'Bs.S',
  };
}

function customerInitials(name) {
  const parts = String(name || '').trim().split(/\s+/).filter(Boolean);
  if (parts.length === 0) return '?';
  return (parts.length === 1 ? parts[0].slice(0, 2) : `${parts[0][0]}${parts[1][0]}`).toUpperCase();
}

/** WPF `StatusDisplay`: una obligación vencida se presenta como "En mora", no como "Vencida". */
function receivableStatusDisplay(row) {
  const status = String(row?.status || '');
  if (row?.isOverdue || status.toLowerCase() === 'vencida') return 'En mora';
  return status;
}

function receivableStatusTone(row) {
  switch (receivableStatusDisplay(row).toLowerCase()) {
    case 'parcial':
      return 'parcial';
    case 'en mora':
      return 'mora';
    case 'pagada':
      return 'pagada';
    case 'anulada':
      return 'anulada';
    default:
      return 'vigente';
  }
}

/** WPF `PaidAmountUSD`/`CollectionProgressPercent`: abonado = original − saldo. */
function collectionProgress(row) {
  const originalUSD = Number(row?.originalUSD ?? row?.balanceUSD ?? 0);
  const balanceUSD = Number(row?.balanceUSD ?? 0);
  const paidUSD = Math.max(0, originalUSD - balanceUSD);
  const percent = originalUSD > 0
    ? Math.min(100, Math.max(0, (paidUSD / originalUSD) * 100))
    : 0;
  return { originalUSD, paidUSD, percent };
}

/**
 * 8.187-T5 (Paso 11/12, F4, S3/S5/S7): página de Cuentas por Cobrar del POS web (molde
 * PendingOrders). La cartera y los totales los calcula el servidor; la UI filtra, presenta las
 * alertas de mora y orquesta abonos, anulación, devolución y comprobantes. El abono ingresa a
 * la sesión de caja activa del lado del servidor (aquí solo se dispara el cobro).
 */
export default function CreditReceivablesPage() {
  return (
    <RoleGuard view="credit">
      <CreditReceivablesPageContent />
    </RoleGuard>
  );
}

function CreditReceivablesPageContent() {
  const { user } = useAuth();
  const { profile: monetaryProfile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual, primaryLabel } = resolveCreditReceivablesCurrencyLabels(monetaryProfile);
  const normalizedRole = normalizeRole(user?.role);
  const isElevated = normalizedRole === 'Admin' || normalizedRole === 'Manager';
  const isDriver = normalizedRole === 'Driver';
  const exchangeCtx = useExchangeReturn();
  const [returnTicket, setReturnTicket] = useState(null);

  const [items, setItems] = useState([]);
  const [totals, setTotals] = useState({ totalOpenUSD: 0, totalOverdueUSD: 0, openCount: 0, todayRate: 0 });
  const [isLoading, setIsLoading] = useState(true);
  const [loadError, setLoadError] = useState(null);

  const [searchQuery, setSearchQuery] = useState('');
  const [status, setStatus] = useState('Todas las pendientes');
  const [overdueOnly, setOverdueOnly] = useState(false);
  const debouncedSearch = useDebounce(searchQuery, 300);

  // La tira KPI muestra el total abierto de TODO el conjunto filtrado (no solo la página).
  // `todayRate` viene del servidor y es la misma tasa con la que cada fila proyecta
  // `balanceTodayBsS`; no se inventa una tasa distinta.
  const totalOpenLocal = Number(totals.totalOpenUSD || 0) * Number(totals.todayRate || 0);

  // S3/S5: server-side page of 25 with filter changes resetting to page 1.
  const pageSize = 25;
  const [currentPage, setCurrentPage] = useState(1);
  const [totalCount, setTotalCount] = useState(0);
  const [totalPages, setTotalPages] = useState(1);
  const [appliedSearch, setAppliedSearch] = useState('');
  const requestIdRef = useRef(0);

  useEffect(() => {
    setAppliedSearch(debouncedSearch.trim());
    setCurrentPage(1);
  }, [debouncedSearch]);

  const [successMessage, setSuccessMessage] = useState(null);
  const [actionError, setActionError] = useState(null);
  const [activeSection, setActiveSection] = useState('pending');
  const [paidCount, setPaidCount] = useState(0);
  const [advancesKpis, setAdvancesKpis] = useState(null);
  const [paidRefreshKey, setPaidRefreshKey] = useState(0);
  const [settledNotice, setSettledNotice] = useState(null);

  const [paymentRow, setPaymentRow] = useState(null);
  const [statementRow, setStatementRow] = useState(null);
  const [returnRow, setReturnRow] = useState(null);
  const [cancelRow, setCancelRow] = useState(null);
  const [cancelReason, setCancelReason] = useState('');
  const [isCancelling, setIsCancelling] = useState(false);
  const [isDownloading, setIsDownloading] = useState(false);
  const [orderDetail, setOrderDetail] = useState(null);
  const [forceReleaseTarget, setForceReleaseTarget] = useState(null);
  const [isForcingRelease, setIsForcingRelease] = useState(false);
  const orderDetailRequestRef = useRef(0);

  const openOrderDetail = useCallback(async (row, sourceType = 'pending') => {
    if (!row?.saleId) return;
    const reqId = ++orderDetailRequestRef.current;
    const isPaid = sourceType === 'paid';
    const docLabel = row.invoiceNumber ? `Factura N° ${String(row.invoiceNumber).padStart(6, '0')}` : `Venta #${row.saleId}`;
    const issuedDate = isPaid ? row.issuedAt : row.issuedAtUtc;
    const placeholderPrimary = isPaid ? (row.originalAmountUsd ?? 0) : (row.originalUSD ?? 0);
    const placeholderLocal = isPaid ? (row.totalPaidLocalHistorical ?? 0) : (row.originalBsS ?? 0);
    const placeholderRate = isPaid ? 0 : (row.historicalRate ?? 0);

    setOrderDetail({
      saleId: row.saleId,
      receivableId: isPaid ? null : row.receivableId,
      title: docLabel,
      subtitle: issuedDate ? `Emitida: ${formatDateVe(issuedDate)}` : undefined,
      statusLabel: isPaid ? 'Pagada' : receivableStatusDisplay(row),
      statusTone: isPaid ? 'success' : receivableStatusTone(row),
      customerName: row.customerName || 'Consumidor Final',
      customerDocument: (isPaid ? row.customerDocument : row.customerCedulaOrRif) || null,
      operatorLabel: 'Cajero',
      operatorName: 'Cargando...',
      items: [],
      isLoading: true,
      loadingMessage: 'Obteniendo datos...',
      errorMessage: null,
      rateLabel: 'Tasa aplicada',
      rateValue: placeholderRate,
      primaryTotal: placeholderPrimary,
      localTotal: placeholderLocal,
      primaryTotalLabel: 'Total Factura',
    });

    try {
      const detail = await getSaleHistoryDetail(row.saleId);
      if (reqId !== orderDetailRequestRef.current) return;
      setOrderDetail((prev) => {
        if (!prev || prev.saleId !== row.saleId) return prev;
        const returns = Array.isArray(detail?.salesReturns) ? detail.salesReturns : [];
        const retCount = Number(detail?.salesReturnsCount ?? returns.length) || 0;
        const returnBadgeLabel = retCount > 0
          ? (detail?.isFullyReturned ? 'Devuelta 100%' : `Dev. parcial (${retCount})`)
          : null;
        return {
          ...prev,
          returnBadgeLabel,
          returns,
          subtitle: detail?.date ? `Emitida: ${formatDateVe(detail.date)}` : prev.subtitle,
          operatorName: detail?.cashierName || 'Usuario Desconocido',
          items: (detail?.items || []).map((item, idx) => ({
            id: item.id ?? idx,
            productName: item.productName,
            quantity: item.quantity,
            unitPriceLocal: item.unitPriceBsS,
            unitPricePrimary: item.unitPriceUSD,
            subtotalLocal: item.subtotalBsS,
            subtotalPrimary: item.subtotalUSD,
          })),
          rateValue: detail?.appliedRate ?? prev.rateValue,
          primaryTotal: detail?.effectiveTotalUSD ?? prev.primaryTotal,
          localTotal: detail?.totalBsS ?? prev.localTotal,
          isLoading: false,
          errorMessage: null,
        };
      });
    } catch {
      if (reqId !== orderDetailRequestRef.current) return;
      setOrderDetail((prev) => (prev ? { ...prev, isLoading: false, errorMessage: 'No se pudo cargar el detalle del pedido.' } : prev));
    }
  }, []);

  const loadList = useCallback(async () => {
    const requestId = ++requestIdRef.current;
    setIsLoading(true);
    setLoadError(null);
    try {
      const result = await getCreditReceivables({
        status: status === 'Todas las pendientes' ? null : (status === 'En mora' ? 'Vencida' : status),
        overdueOnly,
        search: appliedSearch,
        page: currentPage,
        pageSize,
      });
      if (requestId !== requestIdRef.current) return [];

      const loadedItems = result?.items || [];
      const pagination = resolvePaginationState(
        result?.totalCount ?? loadedItems.length,
        currentPage,
        pageSize
      );
      setTotalCount(pagination.totalCount);
      setTotalPages(pagination.totalPages);
      setTotals({
        totalOpenUSD: Number(result?.totalOpenUSD || 0),
        totalOverdueUSD: Number(result?.totalOverdueUSD || 0),
        openCount: Number(result?.openCount || 0),
        todayRate: Number(result?.todayRate || 0),
      });

      // S5: clamp an out-of-range page after the reload (the new page refetches).
      if (pagination.currentPage !== currentPage) {
        setCurrentPage(pagination.currentPage);
        return null;
      }

      setItems(loadedItems);
      return loadedItems;
    } catch (err) {
      if (requestId !== requestIdRef.current) return [];
      console.error('[CreditReceivablesPage] Error al cargar la cartera CxC:', err);
      setLoadError(resolveUserFacingError(err, 'No se pudo cargar la cartera de cuentas por cobrar.'));
      setItems([]);
      return [];
    } finally {
      if (requestId === requestIdRef.current) setIsLoading(false);
    }
  }, [status, overdueOnly, appliedSearch, currentPage]);

  useEffect(() => {
    // Wait for the debounced search to be applied to page 1 before requesting.
    if (appliedSearch !== debouncedSearch.trim()) return;
    loadList();
  }, [loadList, appliedSearch, debouncedSearch]);

  useEffect(() => {
    const trigger = createCoalescedTrigger(() => loadList());
    const handleCreditUpdate = () => trigger.schedule();
    window.addEventListener('onCreditReceivablesUpdated', handleCreditUpdate);
    return () => {
      window.removeEventListener('onCreditReceivablesUpdated', handleCreditUpdate);
      trigger.cancel();
    };
  }, [loadList]);

  const creditLease = useClaimLease({
    claimFn: claimCustomerCredit,
    heartbeatFn: heartbeatCustomerCredit,
    releaseFn: releaseCustomerCredit,
    onConflict: (_customerId, err) => {
      setActionError(err?.message || 'La cartera del cliente está siendo gestionada por otra caja.');
      loadList();
    },
    onLeaseLost: (_customerId, err) => {
      setPaymentRow(null);
      setReturnRow(null);
      setCancelRow(null);
      setActionError(err?.message || 'Perdiste el control de gestión sobre la cartera del cliente.');
      loadList();
    },
  });

  const openPaymentWithClaim = async (row) => {
    if (!row || !isReceivableOpen(row)) return;
    if (isLockedByOther(row)) {
      setActionError(formatLockTooltip(row.activeClaim));
      return;
    }

    setActionError(null);
    try {
      await creditLease.acquire(row.customerId);
      setPaymentRow(row);
    } catch (err) {
      if (!isClaimConflictError(err)) {
        setActionError(err?.message || 'No se pudo reclamar la cartera del cliente.');
      }
    }
  };

  const closePaymentModal = async () => {
    setPaymentRow(null);
    await creditLease.releaseActive();
  };

  const openReturnWithClaim = async (row) => {
    if (!row || !canReturnReceivable(row)) return;
    if (isLockedByOther(row)) {
      setActionError(formatLockTooltip(row.activeClaim));
      return;
    }

    setActionError(null);
    try {
      await creditLease.acquire(row.customerId);
      setReturnRow({ ...row, requiresClaim: true });
    } catch (err) {
      if (!isClaimConflictError(err)) {
        setActionError(err?.message || 'No se pudo reclamar la cartera del cliente.');
      }
    }
  };

  const closeReturnModal = async () => {
    const shouldRelease = Boolean(returnRow?.requiresClaim);
    setReturnRow(null);
    if (shouldRelease) {
      await creditLease.releaseActive();
    }
  };

  const handleOpenReturnTicket = async (returnId) => {
    try {
      const ticket = await getReturnTicket(returnId);
      if (ticket) setReturnTicket(ticket);
    } catch (err) {
      setActionError(err?.message || 'No se pudo cargar el comprobante de devolución.');
    }
  };

  const openCancelWithClaim = async (row) => {
    if (!row || !isReceivableCancelable(row)) return;
    if (isLockedByOther(row)) {
      setActionError(formatLockTooltip(row.activeClaim));
      return;
    }

    setActionError(null);
    try {
      await creditLease.acquire(row.customerId);
      setCancelReason('');
      setCancelRow(row);
    } catch (err) {
      if (!isClaimConflictError(err)) {
        setActionError(err?.message || 'No se pudo reclamar la cartera del cliente.');
      }
    }
  };

  const closeCancelModal = async () => {
    setCancelRow(null);
    setCancelReason('');
    await creditLease.releaseActive();
  };

  const handleModalClaimConflict = async (err) => {
    creditLease.clearAfterCompletion();
    setPaymentRow(null);
    setReturnRow(null);
    setCancelRow(null);
    setActionError(err?.message || 'Perdiste el control de gestión sobre este registro porque fue liberado o tomado por otra caja.');
    await loadList();
  };

  const handleConfirmForceRelease = async () => {
    if (!forceReleaseTarget || isForcingRelease) return;
    const target = forceReleaseTarget;
    setIsForcingRelease(true);
    setActionError(null);
    try {
      await creditLease.forceRelease(target.customerId);
      setForceReleaseTarget(null);
      await loadList();
      setSuccessMessage({
        text: `Bloqueo sobre la cartera CxC de ${target.customerName} liberado correctamente.`,
        paymentId: null,
      });
    } catch (err) {
      setActionError(err?.message || 'No se pudo liberar el bloqueo.');
    } finally {
      setIsForcingRelease(false);
    }
  };

  const overdueAlert = hasOverdueAlert(totals.totalOverdueUSD);

  // S3: en Single la tira muestra un solo bolsillo (el de la moneda única), no un USD en cero.
  const advancesIsSingle = Boolean(advancesKpis) && advancesKpis.isDual === false;
  const advancesSingleCurrencyLabel = advancesIsSingle
    ? (displayCurrencyCode(advancesKpis.primaryCurrencyCode) || advancesKpis.primaryCurrencySymbol || 'USD')
    : null;
  const advancesSingleIsUsd = advancesIsSingle && advancesSingleCurrencyLabel === 'USD';

  const handleCancelFilters = () => {
    setSearchQuery('');
    setStatus('Todas las pendientes');
    setOverdueOnly(false);
    setCurrentPage(1);
  };

  const handleStatusChange = (value) => {
    setStatus(value);
    setCurrentPage(1);
  };

  const handleOverdueChange = (checked) => {
    setOverdueOnly(checked);
    setCurrentPage(1);
  };

  // La web auto-aplica búsqueda/estado/mora; "Aplicar" adelanta la búsqueda pendiente del
  // debounce o refresca la página actual, manteniendo ese comportamiento.
  const handleApplyFilters = () => {
    const nextSearch = searchQuery.trim();
    if (nextSearch !== appliedSearch) {
      setAppliedSearch(nextSearch);
      setCurrentPage(1);
      return;
    }
    if (currentPage !== 1) {
      setCurrentPage(1);
      return;
    }
    loadList();
  };

  const handleClearSearch = () => {
    setSearchQuery('');
    setAppliedSearch('');
    setCurrentPage(1);
  };

  const handlePageChange = (page) => {
    setCurrentPage(page);
  };

  const handlePaymentSuccess = async (result) => {
    const rowBeingPaid = paymentRow;
    creditLease.clearAfterCompletion(rowBeingPaid?.customerId);
    setPaymentRow(null);
    const loadedItems = await loadList();
    setPaidRefreshKey((current) => current + 1);
    const settled = Boolean(rowBeingPaid)
      && Array.isArray(loadedItems)
      && !loadedItems.some((item) => item.receivableId === rowBeingPaid.receivableId);
    setSettledNotice(settled
      ? `Factura ${invoiceLabel(rowBeingPaid)} saldada al 100%. Disponible en Deudas Pagadas.`
      : null);
    setActionError(null);
    setSuccessMessage({
      text: `Abono registrado (comprobante N° ${result?.paymentId ?? '—'}): ${formatPrimary(result?.amountUSD || 0)} `
        + (isDual
          ? `(${formatSecondary(result?.amountBsS || 0)} a la tasa ${formatNumberEs(result?.paymentRate || 0)}) `
          : '')
        + (result?.isReplay ? ' — replay idempotente sin nuevos movimientos.' : '.'),
      paymentId: result?.paymentId ?? null,
    });
  };

  const handleReturnSuccess = async (result) => {
    if (returnRow?.requiresClaim) {
      creditLease.clearAfterCompletion(returnRow?.customerId);
    }
    setReturnRow(null);
    await loadList();
    setPaidRefreshKey((current) => current + 1);
    setActionError(null);

    // Deuda CxC descontada: Bs.S principal con equivalencia USD a la tasa congelada del cierre.
    const cxcUsd = Number(result?.cxcDebtReducedUsd || 0);
    const cxcRate = Number(result?.originalExchangeRate || 0);
    const cxcLocal = cxcRate > 0 ? roundBs(cxcUsd * cxcRate) : 0;
    const cxcDisplay = cxcLocal > 0
      ? `Bs.S ${formatNumberEs(cxcLocal, 2)} (USD ${formatNumberEs(cxcUsd, 2)})`
      : formatPrimary(cxcUsd);

    setSuccessMessage({
      text: Number(result?.creditNoteGeneratedBsS) > 0
        ? `Devolución ${result.returnNumber} registrada. Deuda CxC descontada: ${cxcDisplay} · Nota de Crédito Bs.S ${formatNumberEs(result.creditNoteGeneratedBsS, 2)}.`
        : `Devolución ${result.returnNumber} registrada. Deuda CxC descontada: ${cxcDisplay}. Saldo restante: ${formatPrimary(result?.openDebtAfterUsd || 0)}.`,
      paymentId: null,
    });
    const ticket = await resolveReturnTicket(result);
    if (ticket) setReturnTicket(ticket);
  };

  const handleConfirmCancel = async () => {
    if (!cancelRow || isCancelling) return;

    const targetRow = cancelRow;
    setIsCancelling(true);
    setActionError(null);
    try {
      await cancelCreditSale(targetRow.saleId, cancelReason, {
        claimToken: creditLease.getTokenFor(targetRow.customerId),
      });
      creditLease.clearAfterCompletion(targetRow.customerId);
      setCancelRow(null);
      setCancelReason('');
      await loadList();
      setSuccessMessage({
        text: `Venta a crédito ${targetRow.invoiceDisplay || `V${targetRow.saleId}`} anulada correctamente. El stock y el cupo fueron restituidos sin movimientos de caja.`,
        paymentId: null,
      });
    } catch (err) {
      if (isClaimConflictError(err)) {
        creditLease.clearAfterCompletion(targetRow.customerId);
        setCancelRow(null);
        setActionError(err?.message || 'Perdiste el control de gestión sobre este registro.');
        await loadList();
      } else {
        console.error('[CreditReceivablesPage] Error al anular la venta a crédito:', err);
        setActionError(err?.message || 'No se pudo anular la venta a crédito.');
        setCancelRow(null);
        await creditLease.releaseActive();
      }
    } finally {
      setIsCancelling(false);
    }
  };

  const handleDownloadCreditSaleReceipt = async (row) => {
    if (isDownloading) return;
    setIsDownloading(true);
    setActionError(null);
    try {
      const blob = await getCreditSaleReceipt(row.saleId);
      saveReceiptBlob(blob, creditSaleReceiptFileName(row.invoiceNumber, row.saleId));
    } catch (err) {
      console.error('[CreditReceivablesPage] Error al descargar el comprobante de venta a crédito:', err);
      setActionError(err?.message || 'No se pudo descargar el comprobante de venta a crédito.');
    } finally {
      setIsDownloading(false);
    }
  };

  const handleDownloadPaymentReceipt = async (paymentId) => {
    if (isDownloading || !paymentId) return;
    setIsDownloading(true);
    setActionError(null);
    try {
      const blob = await getCreditPaymentReceipt(paymentId);
      saveReceiptBlob(blob, creditPaymentReceiptFileName(paymentId));
    } catch (err) {
      console.error('[CreditReceivablesPage] Error al descargar el comprobante de abono:', err);
      setActionError(err?.message || 'No se pudo descargar el comprobante de abono.');
    } finally {
      setIsDownloading(false);
    }
  };

  const invoiceLabel = (row) => (row.invoiceNumber ? `F${String(row.invoiceNumber).padStart(5, '0')}` : `V${row.saleId}`);

  const pendingTable = (
    <>
      <div className="ent-table-scroll cxc-table-scroll">
        <table className="ent-table ent-table--caps cxc-table">
          <thead>
            <tr>
              <th>Pedido / Fecha</th>
              <th>CLIENTE</th>
              <th className="is-right">TOTAL</th>
              <th className="is-right">DEUDA</th>
              <th className="is-center">ESTADO</th>
              <th className="is-right" />
            </tr>
          </thead>
          <tbody>
            {items.map((row) => {
              const { originalUSD, paidUSD, percent } = collectionProgress(row);
              const statusLabel = receivableStatusDisplay(row);
              const statusTone = receivableStatusTone(row);
              return (
                <tr key={row.receivableId}>
                  <td>
                    <span className="cxc-doc-main">{invoiceLabel(row)}</span>
                    <span className="ent-cell-meta">Venta #{row.saleId} · Emisión: {formatDateVe(row.issuedAtUtc)}</span>
                    <span className={`ent-cell-meta cxc-due${row.isOverdue ? ' is-overdue' : ''}`}>
                      Vence: {formatDateVe(row.dueDateUtc)}
                    </span>
                  </td>
                  <td>
                    <div className="cxc-customer">
                      <span className="cxc-avatar" aria-hidden="true">{customerInitials(row.customerName)}</span>
                      <div className="cxc-customer-body">
                        <span className="ent-cell-main cxc-customer-name" title={row.customerName}>{row.customerName}</span>
                        <span className="ent-cell-meta">{row.customerCedulaOrRif || '—'}</span>
                        <ResourceLockBadge activeClaim={row.activeClaim} />
                      </div>
                    </div>
                  </td>
                  <td className="is-right">
                    <span className="cxc-total-original">{formatPrimary(originalUSD)}</span>
                    <span className="ent-cell-meta">Abonado: {formatPrimary(paidUSD)}</span>
                    <div
                      className="cxc-progress"
                      role="progressbar"
                      aria-label={`Progreso de cobro de ${invoiceLabel(row)}`}
                      aria-valuemin={0}
                      aria-valuemax={100}
                      aria-valuenow={Math.round(percent)}
                    >
                      <span className="cxc-progress-fill" style={{ width: `${percent}%` }} />
                    </div>
                  </td>
                  <td className="is-right">
                    <span className={`cxc-balance${row.isOverdue ? ' is-overdue' : ''}`}>{formatPrimary(row.balanceUSD)}</span>
                    {isDual && (
                      <span className="ent-cell-meta">{formatSecondary(row.balanceTodayBsS || 0)}</span>
                    )}
                  </td>
                  <td className="is-center">
                    <span className={`ent-pill cxc-status cxc-status--${statusTone}`}>● {statusLabel}</span>
                  </td>
                  <td className="is-right">
                    <div className="cxc-row-actions">
                      <button
                        type="button"
                        className="ent-btn ent-btn-primary ent-btn-sm"
                        onClick={() => openPaymentWithClaim(row)}
                        disabled={!isReceivableOpen(row) || isLockedByOther(row)}
                        title={isLockedByOther(row)
                          ? formatLockTooltip(row.activeClaim)
                          : (isReceivableOpen(row) ? `Registrar abono a ${invoiceLabel(row)}` : 'La obligación ya está liquidada o anulada')}
                      >
                        <Wallet size={14} aria-hidden="true" /> Cobrar
                      </button>
                      <RowActionsMenu
                        buttonLabel={`Más opciones para ${invoiceLabel(row)}`}
                        items={[
                          {
                            key: 'detail',
                            label: 'Ver detalle del pedido',
                            icon: <Eye size={15} />,
                            onClick: () => openOrderDetail(row, 'pending'),
                          },
                          {
                            key: 'statement',
                            label: 'Ver estado de cuenta',
                            icon: <FileText size={15} />,
                            onClick: () => setStatementRow(row),
                          },
                          {
                            key: 'receipt',
                            label: 'Descargar comprobante',
                            icon: <Download size={15} />,
                            disabled: isDownloading,
                            onClick: () => handleDownloadCreditSaleReceipt(row),
                          },
                          {
                            key: 'return',
                            label: 'Registrar devolución',
                            icon: <Undo2 size={15} />,
                            hidden: isDriver,
                            disabled: !canReturnReceivable(row) || isLockedByOther(row),
                            onClick: () => openReturnWithClaim(row),
                          },
                          {
                            key: 'cancel',
                            label: 'Anular venta',
                            icon: <Trash2 size={15} />,
                            danger: true,
                            dividerBefore: true,
                            disabled: !isReceivableCancelable(row) || isLockedByOther(row),
                            title: isLockedByOther(row)
                              ? formatLockTooltip(row.activeClaim)
                              : (isReceivableCancelable(row)
                                ? 'Anular la venta sin abonos (restituye stock y cupo)'
                                : 'La anulación simple solo procede cuando la obligación no tiene abonos'),
                            onClick: () => openCancelWithClaim(row),
                          },
                          {
                            key: 'force-release',
                            label: 'Forzar liberación',
                            icon: <Unlock size={15} />,
                            dividerBefore: true,
                            hidden: !isElevated || !isLockedByOther(row),
                            onClick: () => setForceReleaseTarget(row),
                          },
                        ]}
                      />
                    </div>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>

      <div className="credit-mobile-list cxc-mobile-list">
        {items.map((row) => {
          const statusTone = receivableStatusTone(row);
          return (
            <article key={`m-${row.receivableId}`} className="ent-card credit-mobile-card">
              <div className="credit-mobile-card-head">
                <div className="cxc-customer">
                  <span className="cxc-avatar" aria-hidden="true">{customerInitials(row.customerName)}</span>
                  <div className="cxc-customer-body">
                    <span className="ent-cell-main cxc-customer-name">{row.customerName}</span>
                    <span className="ent-cell-meta">{row.customerCedulaOrRif} · {invoiceLabel(row)}</span>
                    <ResourceLockBadge activeClaim={row.activeClaim} />
                  </div>
                </div>
                <span className={`ent-pill cxc-status cxc-status--${statusTone}`}>● {receivableStatusDisplay(row)}</span>
              </div>
              <div className="credit-mobile-card-grid">
                <div className="cxc-mobile-row">
                  <span className="text-muted">Saldo {primaryLabel}</span>
                  <span className="credit-amount-stack">
                    <strong className={`cxc-balance${row.isOverdue ? ' is-overdue' : ''}`}>{formatPrimary(row.balanceUSD)}</strong>
                    {isDual && (
                      <span className="credit-amount-secondary">{formatSecondary(row.balanceTodayBsS || 0)}</span>
                    )}
                  </span>
                </div>
                <div className="cxc-mobile-row">
                  <span className="text-muted">Vencimiento</span>
                  <span className={row.isOverdue ? 'cxc-due is-overdue' : 'cxc-due'}>
                    {formatDateVe(row.dueDateUtc)}{row.isOverdue ? ' · En mora' : ''}
                  </span>
                </div>
              </div>
              <div className="cxc-row-actions cxc-mobile-actions">
                <button
                  type="button"
                  className="ent-btn ent-btn-primary ent-btn-sm flex-1"
                  onClick={() => openPaymentWithClaim(row)}
                  disabled={!isReceivableOpen(row) || isLockedByOther(row)}
                  title={isLockedByOther(row) ? formatLockTooltip(row.activeClaim) : undefined}
                >
                  <Wallet size={14} aria-hidden="true" /> Cobrar
                </button>
                <RowActionsMenu
                  buttonLabel={`Más opciones para ${invoiceLabel(row)}`}
                  buttonClassName="ent-btn ent-btn-secondary"
                  items={[
                    {
                      key: 'detail',
                      label: 'Ver detalle del pedido',
                      icon: <Eye size={15} />,
                      onClick: () => openOrderDetail(row, 'pending'),
                    },
                    {
                      key: 'statement',
                      label: 'Ver estado de cuenta',
                      icon: <FileText size={15} />,
                      onClick: () => setStatementRow(row),
                    },
                    {
                      key: 'receipt',
                      label: 'Descargar comprobante',
                      icon: <Download size={15} />,
                      disabled: isDownloading,
                      onClick: () => handleDownloadCreditSaleReceipt(row),
                    },
                    {
                      key: 'return',
                      label: 'Registrar devolución',
                      icon: <Undo2 size={15} />,
                      hidden: isDriver,
                      disabled: !canReturnReceivable(row) || isLockedByOther(row),
                      onClick: () => openReturnWithClaim(row),
                    },
                    {
                      key: 'cancel',
                      label: 'Anular venta',
                      icon: <Trash2 size={15} />,
                      danger: true,
                      dividerBefore: true,
                      disabled: !isReceivableCancelable(row) || isLockedByOther(row),
                      onClick: () => openCancelWithClaim(row),
                    },
                    {
                      key: 'force-release',
                      label: 'Forzar liberación',
                      icon: <Unlock size={15} />,
                      dividerBefore: true,
                      hidden: !isElevated || !isLockedByOther(row),
                      onClick: () => setForceReleaseTarget(row),
                    },
                  ]}
                />
              </div>
            </article>
          );
        })}
      </div>
    </>
  );

  let pendingBody;
  if (isLoading && items.length === 0) {
    pendingBody = (
      <div className="ent-loading" role="status">
        <Loader2 size={20} className="animate-spin" aria-hidden="true" />
        Cargando cartera de cuentas por cobrar...
      </div>
    );
  } else if (items.length === 0 && !loadError) {
    pendingBody = (
      <div className="ent-empty">
        <span className="ent-empty-icon" aria-hidden="true">
          <Wallet size={26} />
        </span>
        <p className="ent-empty-title">Sin obligaciones para los filtros seleccionados.</p>
        <p className="ent-empty-subtitle">
          Ajuste los filtros o actualice la cartera para volver a intentarlo.
        </p>
      </div>
    );
  } else {
    pendingBody = pendingTable;
  }

  useTopbarConfig(() => ({
    icon: HandCoins,
    title: 'Cuentas por Cobrar',
    subtitle: `Cartera de ventas a crédito con deuda denominada en ${primaryLabel}: abonos FIFO o por factura, anulación sin pagos, devoluciones con reembolso y comprobantes.`,
    tabs: (
      <span className="ent-tabs cxc-section-tabs" role="tablist" aria-label="Secciones de cuentas por cobrar">
        <button
          type="button"
          role="tab"
          aria-selected={activeSection === 'pending'}
          className={`ent-tab cxc-section-tab${activeSection === 'pending' ? ' is-active' : ''}`}
          onClick={() => setActiveSection('pending')}
        >
          Deudas Pendientes <span className="ent-tab-count">{totals.openCount}</span>
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={activeSection === 'paid'}
          className={`ent-tab cxc-section-tab${activeSection === 'paid' ? ' is-active' : ''}`}
          onClick={() => setActiveSection('paid')}
        >
          Deudas Pagadas <span className="ent-tab-count">{paidCount}</span>
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={activeSection === 'advances'}
          className={`ent-tab cxc-section-tab${activeSection === 'advances' ? ' is-active' : ''}`}
          onClick={() => setActiveSection('advances')}
        >
          Anticipos / Saldo {advancesKpis ? <span className="ent-tab-count">{advancesKpis.customersWithBalanceCount}</span> : null}
        </button>
      </span>
    ),
    actions: (
      <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={loadList} disabled={isLoading}>
        <RefreshCw size={15} className={isLoading ? 'spin' : ''} aria-hidden="true" /> Actualizar
      </button>
    ),
  }), [primaryLabel, activeSection, totals.openCount, paidCount, advancesKpis, loadList, isLoading]);

  return (
    <div className="ent-page pending-orders-container credit-page cxc-page">
      {activeSection === 'pending' && (
        <>
          {/* Tira KPI compacta: cartera abierta, vencido y obligaciones (WPF CxcKpiStrip). */}
          <div className="ent-kpi-strip cxc-kpi-strip">
            <div className="ent-kpi">
              <span className="ent-kpi-accent" aria-hidden="true" />
              <div className="ent-kpi-body">
                <span className="ent-kpi-label">Cartera abierta</span>
                <span className="ent-kpi-value is-sm">{formatPrimary(totals.totalOpenUSD)}</span>
                <span className="ent-kpi-sub">
                  {isDual ? `${formatSecondary(totalOpenLocal)} · ` : ''}
                  {totals.openCount} {totals.openCount === 1 ? 'obligación abierta' : 'obligaciones abiertas'}
                </span>
              </div>
            </div>
            <div className="ent-kpi">
              <span className={`ent-kpi-accent${overdueAlert ? ' is-danger' : ' is-muted'}`} aria-hidden="true" />
              <div className="ent-kpi-body">
                <span className="ent-kpi-label">En mora (fuera de gracia)</span>
                <span className={`ent-kpi-value is-sm${overdueAlert ? ' cxc-kpi-value--danger' : ''}`}>
                  {formatPrimary(totals.totalOverdueUSD)}
                </span>
                <span className="ent-kpi-sub">
                  {overdueAlert ? 'Alerta de mora en la cartera filtrada' : 'Sin obligaciones vencidas'}
                </span>
              </div>
            </div>
            <div className="ent-kpi">
              <span className="ent-kpi-accent cxc-accent-info" aria-hidden="true" />
              <div className="ent-kpi-body">
                <span className="ent-kpi-label">Obligaciones</span>
                <span className="ent-kpi-value is-sm">{totals.openCount}</span>
                <span className="ent-kpi-sub">{totals.openCount === 1 ? 'abierta' : 'abiertas'}</span>
              </div>
            </div>
          </div>

          {successMessage && (
            <div className="credit-alert-inline" role="status">
              <span><CheckCircle2 size={16} /> {successMessage.text}</span>
              {successMessage.paymentId && (
                <button
                  type="button"
                  className="ent-btn ent-btn-secondary ent-btn-sm"
                  onClick={() => handleDownloadPaymentReceipt(successMessage.paymentId)}
                  disabled={isDownloading}
                >
                  <Download size={14} /> Descargar comprobante de abono
                </button>
              )}
              {settledNotice && (
                <>
                  <span className="text-xs">{settledNotice}</span>
                  <button
                    type="button"
                    className="ent-btn ent-btn-secondary ent-btn-sm"
                    onClick={() => { setActiveSection('paid'); setSettledNotice(null); }}
                  >
                    Ver en Pagadas
                  </button>
                </>
              )}
            </div>
          )}

          {actionError && (
            <div className="credit-alert-inline credit-alert-inline--error" role="alert">
              <span><AlertTriangle size={16} /> {actionError}</span>
            </div>
          )}

          {loadError && (
            <div className="credit-alert-inline credit-alert-inline--error" role="alert">
              <span><AlertTriangle size={16} /> {loadError}</span>
              <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={loadList}>Reintentar</button>
            </div>
          )}

          <section className="ent-table-card cxc-table-card">
            {/* Toolbar server-side integrada en la cabecera de la tarjeta de tabla. */}
            <div className="cxc-table-toolbar cxc-toolbar">
              <div className="ent-search cxc-search">
                <Search size={16} className="ent-search-icon" aria-hidden="true" />
                <input
                  id="credit-search-input"
                  type="text"
                  maxLength={120}
                  placeholder="Buscar por cliente, cédula/RIF o factura..."
                  value={searchQuery}
                  onChange={(e) => setSearchQuery(e.target.value)}
                  aria-label="Buscar en la cartera de cuentas por cobrar"
                />
                {searchQuery && (
                  <button
                    type="button"
                    className="ent-search-clear"
                    onClick={handleClearSearch}
                    title="Limpiar búsqueda"
                    aria-label="Limpiar búsqueda"
                  >
                    <X size={15} />
                  </button>
                )}
              </div>

              <select
                id="credit-status-filter"
                className="ent-select cxc-status-select"
                value={status}
                onChange={(e) => handleStatusChange(e.target.value)}
                aria-label="Estado de la obligación"
              >
                {RECEIVABLE_STATUS_OPTIONS.map((option) => (
                  <option key={option} value={option}>{option === 'Todas las pendientes' ? 'Todas las pendientes' : option}</option>
                ))}
              </select>

              <label className="cxc-overdue-toggle" htmlFor="credit-overdue-filter">
                <input
                  id="credit-overdue-filter"
                  type="checkbox"
                  className="cxc-overdue-input"
                  checked={overdueOnly}
                  onChange={(e) => handleOverdueChange(e.target.checked)}
                />
                <span className="cxc-overdue-pill">Solo en mora</span>
              </label>

              <div className="cxc-toolbar-actions">
                <button type="button" className="ent-btn ent-btn-primary" onClick={handleApplyFilters}>
                  Aplicar
                </button>
                <button type="button" className="ent-btn ent-btn-secondary" onClick={handleCancelFilters}>
                  Limpiar
                </button>
              </div>
            </div>

            {pendingBody}
            <EnterprisePagination
              currentPage={currentPage}
              totalPages={totalPages}
              totalCount={totalCount}
              onPageChange={handlePageChange}
              loading={isLoading}
              itemLabel="deudas"
              itemLabelSingular="deuda"
              pageSize={pageSize}
            />
          </section>

          {paymentRow && (
            <CreditPaymentModal
              isOpen={Boolean(paymentRow)}
              onClose={closePaymentModal}
              customerId={paymentRow.customerId}
              customerName={paymentRow.customerName}
              customerDocument={paymentRow.customerCedulaOrRif}
              todayRate={totals.todayRate}
              claimToken={creditLease.getTokenFor(paymentRow.customerId)}
              onSuccess={handlePaymentSuccess}
              onClaimConflict={handleModalClaimConflict}
              onViewOrderDetail={(row) => openOrderDetail(row, 'pending')}
            />
          )}

          {statementRow && (
            <CreditStatementModal
              isOpen={Boolean(statementRow)}
              onClose={() => setStatementRow(null)}
              customerId={statementRow.customerId}
              customerName={statementRow.customerName}
            />
          )}

          {returnRow && (
            <RegisterReturnModal
              isOpen={Boolean(returnRow)}
              onClose={closeReturnModal}
              saleId={returnRow.saleId}
              claimContext={returnRow.requiresClaim ? {
                claimToken: creditLease.getTokenFor(returnRow.customerId),
                sessionId: getClaimSessionId(),
                requireActiveClaim: true,
              } : null}
              onCompleted={handleReturnSuccess}
              onStartExchange={(ctx) => {
                setReturnRow(null);
                exchangeCtx?.startExchange?.({ ...ctx, claimContext: null });
              }}
            />
          )}

          <ReturnTicketModal
            isOpen={Boolean(returnTicket)}
            onClose={() => setReturnTicket(null)}
            ticket={returnTicket}
          />

          {cancelRow && (
            <Modal
              isOpen={Boolean(cancelRow)}
              onClose={closeCancelModal}
              title="Anular Venta a Crédito"
              maxWidth="480px"
            >
              <div className="text-center py-2">
                <div className="credit-cancel-icon">
                  <AlertTriangle size={24} />
                </div>
                <h3 className="font-bold text-base mb-2 text-primary">
                  ¿Anular la venta a crédito {invoiceLabel(cancelRow)}?
                </h3>
                <p className="text-xs text-muted mb-3 credit-modal-message">
                  La anulación simple solo procede sin abonos registrados: restituye el stock y el cupo del cliente, sin movimientos de caja. Esta acción no se puede deshacer.
                </p>

                <div className="form-group text-left">
                  <label htmlFor="credit-cancel-reason">Motivo (opcional)</label>
                  <textarea
                    id="credit-cancel-reason"
                    className="form-control"
                    maxLength={500}
                    rows={2}
                    value={cancelReason}
                    onChange={(e) => setCancelReason(e.target.value)}
                    disabled={isCancelling}
                  />
                </div>

                <div className="credit-modal-actions">
                  <button type="button" className="btn btn-outline" onClick={closeCancelModal} disabled={isCancelling}>
                    Cancelar
                  </button>
                  <button type="button" className="btn btn-danger" onClick={handleConfirmCancel} disabled={isCancelling}>
                    {isCancelling ? <Loader2 size={16} className="animate-spin" /> : <Trash2 size={16} />} Sí, Anular Venta
                  </button>
                </div>
              </div>
            </Modal>
          )}
        </>
      )}

      <div className={activeSection === 'paid' ? 'credit-paid-section' : 'credit-section-hidden'}>
        <CreditReceivablesPaidSection
          refreshKey={paidRefreshKey}
          onCountChange={setPaidCount}
          isActive={activeSection === 'paid'}
          onViewOrderDetail={(row) => openOrderDetail(row, 'paid')}
        />
      </div>

      {activeSection === 'advances' && advancesKpis && (
        <div className="ent-kpi-strip cxc-kpi-strip" style={{ marginBottom: '12px' }}>
          {(!advancesIsSingle || !advancesSingleIsUsd) && (
            <div className="ent-kpi">
              <span className="ent-kpi-accent" style={{ background: '#059669' }} aria-hidden="true" />
              <div className="ent-kpi-body cxc-kpi-inline">
                <span className="ent-kpi-label">
                  Saldo {displayCurrencyCode(advancesKpis.localCurrencyCode) || advancesKpis.localCurrencySymbol || 'Bs.S'}
                </span>
                <span className="ent-kpi-value is-sm">{advancesKpis.localCurrencySymbol} {formatNumberEs(advancesKpis.totalLocalActive)}</span>
              </div>
            </div>
          )}
          {(!advancesIsSingle || advancesSingleIsUsd) && (
            <div className="ent-kpi">
              <span className="ent-kpi-accent" aria-hidden="true" />
              <div className="ent-kpi-body cxc-kpi-inline">
                <span className="ent-kpi-label">
                  Saldo {displayCurrencyCode(advancesKpis.primaryCurrencyCode) || 'USD'}
                </span>
                <span className="ent-kpi-value is-sm">{advancesKpis.primaryCurrencySymbol} {formatNumberEs(advancesKpis.totalUsdActive)}</span>
              </div>
            </div>
          )}
          <div className="ent-kpi">
            <span className="ent-kpi-accent cxc-accent-info" aria-hidden="true" />
            <div className="ent-kpi-body cxc-kpi-inline">
              <span className="ent-kpi-label">Clientes con saldo</span>
              <span className="ent-kpi-value is-sm">{advancesKpis.customersWithBalanceCount}</span>
            </div>
          </div>
          <div className="ent-kpi">
            <span className="ent-kpi-accent" style={{ background: '#D97706' }} aria-hidden="true" />
            <div className="ent-kpi-body cxc-kpi-inline">
              <span className="ent-kpi-label">Por vencer / Vigencia</span>
              <span className="ent-kpi-value is-sm">{advancesKpis.expiringSoonCount}</span>
              <span className="ent-kpi-sub">
                {advancesKpis.advanceExpirationDays > 0 ? `${advancesKpis.advanceExpirationDays} días` : 'Sin vencimiento'}
              </span>
            </div>
          </div>
        </div>
      )}

      <CreditReceivablesAdvancesSection
        isActive={activeSection === 'advances'}
        isAdmin={normalizedRole === 'Admin'}
        isElevated={isElevated}
        onKpisChange={setAdvancesKpis}
      />

      <OrderDetailModal
        isOpen={Boolean(orderDetail)}
        onClose={() => {
          orderDetailRequestRef.current += 1;
          setOrderDetail(null);
        }}
        detail={orderDetail}
        lockBanner={(() => {
          const detailRow = orderDetail?.receivableId != null
            ? items.find((r) => r.receivableId === orderDetail.receivableId)
            : null;
          if (!detailRow || !isLockedByOther(detailRow)) return null;
          return (
            <ResourceLockBanner
              activeClaim={detailRow.activeClaim}
              title="Cartera en gestión por otra caja · Solo lectura"
              canForceRelease={isElevated}
              onForceRelease={() => setForceReleaseTarget(detailRow)}
              busy={isForcingRelease}
            />
          );
        })()}
        canGoPrevious={
          orderDetail?.receivableId != null
          && items.findIndex((r) => r.receivableId === orderDetail.receivableId) > 0
        }
        canGoNext={
          orderDetail?.receivableId != null
          && (() => {
            const idx = items.findIndex((r) => r.receivableId === orderDetail.receivableId);
            return idx >= 0 && idx < items.length - 1;
          })()
        }
        onPrevious={() => {
          const idx = items.findIndex((r) => r.receivableId === orderDetail?.receivableId);
          if (idx > 0) openOrderDetail(items[idx - 1], 'pending');
        }}
        onNext={() => {
          const idx = items.findIndex((r) => r.receivableId === orderDetail?.receivableId);
          if (idx >= 0 && idx < items.length - 1) openOrderDetail(items[idx + 1], 'pending');
        }}
        onOpenReturnTicket={handleOpenReturnTicket}
        footerActions={orderDetail && !isDriver ? (() => {
          const detailRow = orderDetail.receivableId != null
            ? items.find((r) => r.receivableId === orderDetail.receivableId)
            : null;
          const locked = Boolean(detailRow && isLockedByOther(detailRow));
          return (
            <button
              type="button"
              className="ent-btn ent-btn-secondary"
              disabled={locked}
              onClick={() => {
                const targetSaleId = orderDetail.saleId;
                setOrderDetail(null);
                if (detailRow) {
                  openReturnWithClaim(detailRow);
                } else {
                  setReturnRow({ saleId: targetSaleId, customerId: null, requiresClaim: false });
                }
              }}
            >
              <Undo2 size={15} aria-hidden="true" /> Devolver
            </button>
          );
        })() : null}
      />

      <ConfirmModal
        isOpen={Boolean(forceReleaseTarget)}
        onClose={() => { if (!isForcingRelease) setForceReleaseTarget(null); }}
        onConfirm={handleConfirmForceRelease}
        title="Forzar liberación de cartera"
        message={forceReleaseTarget
          ? `¿Desea liberar el control activo sobre la cartera CxC de '${forceReleaseTarget.customerName}'? El cajero actual perderá el bloqueo de gestión.`
          : ''}
        confirmText={isForcingRelease ? 'Liberando...' : 'Sí, liberar'}
        cancelText="Cancelar"
        variant="warning"
      />
    </div>
  );
}
