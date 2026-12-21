import { Fragment, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  claimPendingPickup,
  deliverPartialPickup,
  getDeliveryNoteBlob,
  getPendingPickupsPage,
  heartbeatPendingPickup,
  releasePendingPickup,
} from '../services/pendingPickupApi';
import { resolvePaginationState } from '../services/api';
import { formatNumberEs, formatQuantity, effectiveTotalUsd } from '../utils/formatters';
import { roundAwayFromZero } from '../utils/money';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { useAuth } from '../context/AuthContext';
import { displayCurrencyCode } from '../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../components/register/registerFormLogic';
import {
  PackageCheck,
  User,
  CheckCircle,
  Loader2,
  AlertCircle,
  RefreshCw,
  Search,
  ChevronRight,
  ChevronDown,
  Eye,
  Printer,
  RotateCcw,
  Unlock,
  X,
} from 'lucide-react';
import RoleGuard from '../navigation/RoleGuard';
import { normalizeRole } from '../navigation/roleViews';
import { useExchangeReturn } from '../context/ExchangeReturnContext';
import { getReturnsForSale, getReturnTicket, resolveReturnTicket } from '../services/salesReturnApi';
import { getClaimSessionId } from '../utils/claimSession';
import RegisterReturnModal from '../components/returns/RegisterReturnModal';
import ReturnTicketModal from '../components/returns/ReturnTicketModal';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import OrderDetailModal from '../components/shared/OrderDetailModal';
import ConfirmModal from '../components/ui/ConfirmModal';
import ResourceLockBadge from '../components/shared/ResourceLockBadge';
import ResourceLockBanner from '../components/shared/ResourceLockBanner';
import { useTopbarConfig } from '../context/TopbarContext';
import { createCoalescedTrigger } from '../utils/signalrDebounce';
import PartialDeliveryModal from '../components/pending/PartialDeliveryModal';
import { computeProgress } from '../utils/deliveryProgress';
import useDebounce from '../hooks/useDebounce';
import { useClaimLease } from '../hooks/useClaimLease';
import { canForceReleaseRole, formatLockTooltip, isClaimConflictError, isLockedByOther } from '../utils/resourceLock';
import { useMediaQuery } from '../utils/useMediaQuery';
import './PendingPickupsPage.css';

/** S2: accepted values mirror `ApplyPendingPickupStatusFilter` in SalesHistoryService. */
const STATUS_FILTER_OPTIONS = [
  { value: '', label: 'Todas' },
  { value: 'NotPickedUp', label: 'No retirado' },
  { value: 'Partial', label: 'Parcial' },
];

/** S2: accepted values mirror `ApplyPendingPickupSort` in SalesHistoryService. */
const SORT_OPTIONS = [
  { value: '', label: 'Más reciente' },
  { value: 'OldestFirst', label: 'Más antiguo' },
  { value: 'MostPendingUnits', label: 'Más unidades pendientes' },
];

/**
 * 8.211-T4b2b2b (S9): etiquetas del perfil monetario activo para retiros pendientes. En `Single`
 * sólo existe la primaria; la línea USD duplicada se oculta.
 * @param {{ mode?: string, primaryCurrencyCode?: string, secondaryCurrencyCode?: string }} profile
 */
export function resolvePendingPickupsCurrencyLabels(profile) {
  const local = resolveLocalCurrencyProfile(profile);
  return {
    isDual: local.isDual,
    primaryLabel: displayCurrencyCode(profile?.primaryCurrencyCode) || 'USD',
    localLabel: local.label || 'Bs.S',
  };
}

function toFiniteNumber(value, fallback = 0) {
  const number = Number(value);
  return Number.isFinite(number) ? number : fallback;
}

/**
 * Equivalente web de `PendingPickupClientDto`: cantidad total, entregada y pendiente por factura.
 * Prefiere los agregados del DTO y cae a las líneas cuando la respuesta no los trae.
 * @param {object} pickup
 * @returns {{ total: number, delivered: number, pending: number, percent: number }}
 */
function getPickupProgressMetrics(pickup) {
  let total = toFiniteNumber(pickup?.totalUnits);
  let delivered = toFiniteNumber(pickup?.deliveredUnits);

  if (total <= 0) {
    const computed = computeProgress(pickup?.items);
    total = computed.totalUnits;
    delivered = computed.deliveredUnits;
  }

  const pending = Math.max(0, total - delivered);
  const percent = total > 0 ? Math.min(100, Math.max(0, (delivered / total) * 100)) : 0;

  return { total, delivered, pending, percent: roundAwayFromZero(percent, 2) };
}

/**
 * Equivalente de `PendingPickupClientDto.PendingValueBsS`: valor proporcional de la mercancía
 * pendiente. Usa el precio de línea y cae al prorrateo de la factura cuando no hay precios.
 * @param {object} pickup
 * @returns {{ local: number, primary: number }}
 */
function getPendingValue(pickup) {
  const totalBsS = Math.max(0, toFiniteNumber(pickup?.totalBsS));
  const { total, pending } = getPickupProgressMetrics(pickup);
  const items = Array.isArray(pickup?.items) ? pickup.items : [];
  let pendingBsS = 0;

  for (const item of items) {
    if (!item) continue;
    const quantity = toFiniteNumber(item.quantity);
    const unitPrice = toFiniteNumber(item.unitPriceBsS) > 0
      ? toFiniteNumber(item.unitPriceBsS)
      : quantity > 0
        ? toFiniteNumber(item.subtotalBsS) / quantity
        : 0;
    pendingBsS += unitPrice * Math.max(0, toFiniteNumber(item.pendingQuantity));
  }

  if ((items.length === 0 || pendingBsS === 0) && total > 0) {
    pendingBsS = totalBsS * pending / total;
  }

  const local = Math.min(totalBsS, Math.max(0, roundAwayFromZero(pendingBsS, 2)));
  const appliedRate = toFiniteNumber(pickup?.appliedRate);
  const primary = appliedRate > 0
    ? roundAwayFromZero(local / appliedRate, 4)
    : total > 0
      ? roundAwayFromZero(effectiveTotalUsd(pickup) * pending / total, 4)
      : 0;

  return { local, primary };
}

function getInvoiceLabel(pickup) {
  const invoiceNumber = toFiniteNumber(pickup?.invoiceNumber);
  if (invoiceNumber > 0) return `N° ${String(Math.trunc(invoiceNumber)).padStart(6, '0')}`;
  return `#${pickup?.saleId ?? ''}`;
}

function getInvoiceTitle(pickup) {
  return pickup?.invoiceNumber
    ? `Factura N° ${pickup.invoiceNumber}`
    : `Pedido #${pickup?.saleId ?? ''}`;
}

function getCustomerInitials(name) {
  const parts = String(name || '').trim().split(/\s+/).filter(Boolean);
  if (parts.length === 0) return '?';
  if (parts.length === 1) return parts[0].slice(0, 2).toUpperCase();
  return `${parts[0][0]}${parts[parts.length - 1][0]}`.toUpperCase();
}

function getCustomerMeta(pickup) {
  const cedula = String(pickup?.customerCedula || '').trim();
  const phone = String(pickup?.customerPhone || '').trim();
  if (cedula && phone) return `${cedula} · ${phone}`;
  return cedula || phone || 'Sin documento ni teléfono';
}

function getCustomerKey(pickup) {
  const cedula = String(pickup?.customerCedula || '').trim();
  if (cedula) return `c:${cedula.toLowerCase()}`;
  const name = String(pickup?.customerName || '').trim();
  return name ? `n:${name.toLowerCase()}` : '';
}

function formatPickupDate(value) {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return '—';
  return date.toLocaleDateString('es-VE', { day: '2-digit', month: '2-digit', year: 'numeric' });
}

function formatPickupTime(value) {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return '—';
  return date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
}

function PickupStatus({ pickup, size }) {
  if (pickup.deliveryStatus !== 'PartiallyDelivered') {
    const sizeClass = size === 'mobile' ? 'ppk-custody-badge-md' : 'ppk-custody-badge-xl';
    return (
      <span className={`badge badge-warning ppk-custody-badge ${sizeClass}`}>
        En Custodia
      </span>
    );
  }

  const progress = computeProgress(pickup.items || []);
  const sizeClass = size === 'mobile' ? 'ppk-partial-state-mobile' : 'ppk-partial-state-desktop';

  return (
    <div className={`ppk-partial-state ${sizeClass}`}>
      <span className="badge ppk-partial-badge">Entrega Parcial</span>
      <progress
        className="ppk-partial-progress"
        value={progress.percent}
        max="100"
        aria-label={`Progreso de entrega: ${progress.label}`}
      >
        {progress.percent}%
      </progress>
      <span className="ppk-progress-label">{progress.label} artículos</span>
    </div>
  );
}

export default function PendingPickupsPage() {
  return (
    <RoleGuard view="pickups">
      <PendingPickupsPageContent />
    </RoleGuard>
  );
}

function PendingPickupsPageContent() {
  const { user } = useAuth();
  const isDriver = normalizeRole(user?.role) === 'Driver';
  const canForceRelease = canForceReleaseRole(user?.role);
  const exchangeCtx = useExchangeReturn();
  const [returnPickupSaleId, setReturnPickupSaleId] = useState(null);
  const [returnTicket, setReturnTicket] = useState(null);
  const [pickupReturnsMap, setPickupReturnsMap] = useState({});
  const { profile: monetaryProfile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual, primaryLabel, localLabel } = resolvePendingPickupsCurrencyLabels(monetaryProfile);
  const [pickups, setPickups] = useState([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(null);
  const [searchQuery, setSearchQuery] = useState('');
  const [expandedSaleId, setExpandedSaleId] = useState(null);
  const [selectedPickup, setSelectedPickup] = useState(null);
  const [prefillPending, setPrefillPending] = useState(false);
  const [successMessage, setSuccessMessage] = useState(null);
  const [deliveryReceipt, setDeliveryReceipt] = useState(null);
  const [printError, setPrintError] = useState(null);
  const [isPrinting, setIsPrinting] = useState(false);
  const [detailConflictMessage, setDetailConflictMessage] = useState(null);
  const [forceReleaseTarget, setForceReleaseTarget] = useState(null);
  const [isForcingRelease, setIsForcingRelease] = useState(false);
  const isMobile = useMediaQuery('(max-width: 768px)');

  // S2: server-side pagination at 25/page; the badge reflects the whole filtered total.
  const PAGE_SIZE = 25;
  const [currentPage, setCurrentPage] = useState(1);
  const [totalCount, setTotalCount] = useState(0);
  const [totalPages, setTotalPages] = useState(1);
  const [appliedSearch, setAppliedSearch] = useState('');
  const [statusFilter, setStatusFilter] = useState('');
  const [sortOrder, setSortOrder] = useState('');
  // Search-filtered chip counts come from the response headers; null until the first page loads.
  const [statusCounts, setStatusCounts] = useState(null);
  const requestIdRef = useRef(0);
  const debouncedSearch = useDebounce(searchQuery, 300);

  // S5: apply the debounced search and reset to page 1 in the same state batch.
  useEffect(() => {
    setAppliedSearch(debouncedSearch.trim());
    setCurrentPage(1);
  }, [debouncedSearch]);

  const loadPickups = useCallback(async () => {
    const requestId = ++requestIdRef.current;
    setLoading(true);
    setError(null);
    try {
      const {
        items,
        totalCount: total,
        notPickedCount,
        partialCount,
      } = await getPendingPickupsPage({
        limit: PAGE_SIZE,
        offset: (currentPage - 1) * PAGE_SIZE,
        search: appliedSearch,
        status: statusFilter,
        sort: sortOrder,
      });
      if (requestId !== requestIdRef.current) return null;

      setStatusCounts({
        notPicked: Math.max(0, Number(notPickedCount) || 0),
        partial: Math.max(0, Number(partialCount) || 0),
      });

      const pagination = resolvePaginationState(total, currentPage, PAGE_SIZE);
      setTotalCount(pagination.totalCount);
      setTotalPages(pagination.totalPages);

      if (pagination.currentPage !== currentPage) {
        setCurrentPage(pagination.currentPage);
        return null;
      }

      const loadedItems = items || [];
      setPickups(loadedItems);
      setSelectedPickup((currentPickup) => {
        if (!currentPickup) return currentPickup;
        return loadedItems.find((item) => item.saleId === currentPickup.saleId) || null;
      });
      return loadedItems;
    } catch (err) {
      if (requestId !== requestIdRef.current) return null;
      console.error('[PendingPickupsPage] Error cargando retiros pendientes:', err);
      setError('No se pudieron cargar los pedidos pendientes por retirar.');
      return null;
    } finally {
      if (requestId === requestIdRef.current) setLoading(false);
    }
  }, [currentPage, appliedSearch, statusFilter, sortOrder]);

  const handlePageChange = useCallback((page) => {
    setExpandedSaleId(null);
    setCurrentPage(page);
  }, []);

  // S2: status/sort run server-side, so any change restarts at page 1.
  const handleStatusFilterChange = useCallback((value) => {
    if (value === statusFilter) return;
    setExpandedSaleId(null);
    setStatusFilter(value);
    setCurrentPage(1);
  }, [statusFilter]);

  const handleSortChange = useCallback((value) => {
    if (value === sortOrder) return;
    setExpandedSaleId(null);
    setSortOrder(value);
    setCurrentPage(1);
  }, [sortOrder]);

  useEffect(() => {
    // Wait for the debounced search to be applied to page 1 before requesting.
    if (appliedSearch !== debouncedSearch.trim()) return;
    loadPickups();
  }, [loadPickups, appliedSearch, debouncedSearch]);

  useEffect(() => {
    const trigger = createCoalescedTrigger(() => loadPickups());
    const handlePickupsUpdate = () => trigger.schedule();
    window.addEventListener('pendingPickupsUpdated', handlePickupsUpdate);
    window.addEventListener('onPendingPickupsUpdated', handlePickupsUpdate);
    return () => {
      window.removeEventListener('pendingPickupsUpdated', handlePickupsUpdate);
      window.removeEventListener('onPendingPickupsUpdated', handlePickupsUpdate);
      trigger.cancel();
    };
  }, [loadPickups]);

  const pickupLease = useClaimLease({
    claimFn: claimPendingPickup,
    heartbeatFn: heartbeatPendingPickup,
    releaseFn: releasePendingPickup,
    onConflict: (_saleId, err) => {
      setDetailConflictMessage(err?.message || 'Este retiro está siendo gestionado por otra caja.');
      setError(err?.message || 'Este retiro está siendo gestionado por otra caja.');
      loadPickups();
    },
    onLeaseLost: (_saleId, err) => {
      setSelectedPickup(null);
      setDetailConflictMessage(err?.message || 'Perdiste el control de gestión sobre este retiro.');
      setError(err?.message || 'Perdiste el control de gestión sobre este retiro.');
      loadPickups();
    },
  });

  const openDetailWithClaim = async (pickupOrId) => {
    const targetPickup = typeof pickupOrId === 'object'
      ? pickupOrId
      : pickups.find((p) => p.saleId === pickupOrId);
    if (!targetPickup) {
      setExpandedSaleId(null);
      return;
    }

    setExpandedSaleId(targetPickup.saleId);
    setDetailConflictMessage(null);
    setError(null);

    if (isLockedByOther(targetPickup)) {
      await pickupLease.releaseActive();
      setDetailConflictMessage(formatLockTooltip(targetPickup.activeClaim));
      return;
    }

    try {
      const claim = await pickupLease.acquire(targetPickup.saleId);
      if (claim) {
        setPickups((prev) => prev.map((row) => (row.saleId === targetPickup.saleId
          ? { ...row, activeClaim: claim }
          : row)));
      }
    } catch {
      // handled by onConflict
    }
  };

  useEffect(() => {
    if (!expandedSaleId) return undefined;
    let cancelled = false;
    getReturnsForSale(expandedSaleId)
      .then((rows) => {
        if (!cancelled) {
          setPickupReturnsMap((prev) => ({ ...prev, [expandedSaleId]: Array.isArray(rows) ? rows : [] }));
        }
      })
      .catch(() => {});
    return () => { cancelled = true; };
  }, [expandedSaleId]);

  const closeDetailWithRelease = async () => {
    setExpandedSaleId(null);
    setDetailConflictMessage(null);
    if (!selectedPickup && !returnPickupSaleId) {
      await pickupLease.releaseActive();
    }
  };

  const toggleExpand = (id) => {
    if (expandedSaleId === id) {
      closeDetailWithRelease();
    } else {
      openDetailWithClaim(id);
    }
  };

  const clearSearch = () => {
    setSearchQuery('');
  };

  // Empty-state action: restore the unfiltered first page in one state batch.
  const handleClearFilters = () => {
    setSearchQuery('');
    setAppliedSearch('');
    setStatusFilter('');
    setSortOrder('');
    setExpandedSaleId(null);
    setCurrentPage(1);
  };

  const handleConfirmPickupClick = (pickup, shouldPrefillPending = false) => {
    setError(null);
    setPrintError(null);
    setPrefillPending(shouldPrefillPending);
    setSelectedPickup(pickup);
  };

  // Every custody operation now starts from the detail view; close it before opening the
  // dispatch modal so only one modal owns the focus and Escape handling at a time.
  const handleDetailDelivery = async (pickup, shouldPrefillPending = false) => {
    if (!pickup) return;
    if (isLockedByOther(pickup) || detailConflictMessage) {
      setError(detailConflictMessage || formatLockTooltip(pickup.activeClaim));
      return;
    }

    if (pickupLease.activeResourceId !== pickup.saleId) {
      try {
        await pickupLease.acquire(pickup.saleId);
      } catch {
        return;
      }
    }

    setExpandedSaleId(null);
    handleConfirmPickupClick(pickup, shouldPrefillPending);
  };

  const handleClosePartialDeliveryModal = async () => {
    setSelectedPickup(null);
    await pickupLease.releaseActive();
  };

  const handleDetailReturn = async (pickup) => {
    if (!pickup || isDriver) return;
    if (isLockedByOther(pickup) || detailConflictMessage) {
      setError(detailConflictMessage || formatLockTooltip(pickup.activeClaim));
      return;
    }
    if (pickupLease.activeResourceId !== pickup.saleId) {
      try {
        await pickupLease.acquire(pickup.saleId);
      } catch {
        return;
      }
    }
    setExpandedSaleId(null);
    setReturnPickupSaleId(pickup.saleId);
  };

  const handleCloseReturnModal = async () => {
    setReturnPickupSaleId(null);
    await pickupLease.releaseActive();
  };

  const handleReturnCompleted = async (result) => {
    const targetSaleId = returnPickupSaleId;
    pickupLease.clearAfterCompletion(targetSaleId);
    setReturnPickupSaleId(null);
    await loadPickups();
    setSuccessMessage(`Devolución ${result.returnNumber} registrada correctamente.`);
    const ticket = await resolveReturnTicket(result);
    if (ticket) setReturnTicket(ticket);
  };

  const handleOpenReturnTicket = async (returnId) => {
    try {
      const ticket = await getReturnTicket(returnId);
      if (ticket) setReturnTicket(ticket);
    } catch (err) {
      setError(err?.message || 'No se pudo cargar el comprobante de devolución.');
    }
  };

  const handlePartialDelivery = async ({ saleId, items, notes, idempotencyKey }) => {
    const claimToken = pickupLease.getTokenFor(saleId);
    const receipt = await deliverPartialPickup(saleId, items, notes, idempotencyKey, { claimToken });
    pickupLease.clearAfterCompletion(saleId);
    const invoiceNumber = receipt.invoiceNumber || saleId;
    setSuccessMessage(`Retiro registrado con éxito para la Factura N° ${invoiceNumber}.`);
    setDeliveryReceipt(receipt);
    setPrintError(null);
    setError(null);
    setSelectedPickup(null);
    await loadPickups();
  };

  const handleRejectedPartialDelivery = async (rejectedError, saleId) => {
    if (isClaimConflictError(rejectedError)) {
      pickupLease.clearAfterCompletion(saleId);
      setSelectedPickup(null);
      setError(rejectedError.message || 'Perdiste el control de gestión sobre este retiro.');
      await loadPickups();
      return;
    }

    const refreshedPickups = await loadPickups();
    if (refreshedPickups && !refreshedPickups.some((pickup) => pickup.saleId === saleId)) {
      setError(rejectedError.message || 'El pedido ya no tiene cantidades pendientes por retirar.');
    }
  };

  const handleConfirmForceRelease = async () => {
    if (!forceReleaseTarget || isForcingRelease) return;
    const target = forceReleaseTarget;
    setIsForcingRelease(true);
    setError(null);
    try {
      await pickupLease.forceRelease(target.saleId);
      setForceReleaseTarget(null);
      setSuccessMessage(`Bloqueo liberado para ${getInvoiceTitle(target)}.`);
      const refreshed = await loadPickups();
      if (expandedSaleId === target.saleId) {
        const refreshedItem = refreshed?.find((row) => row.saleId === target.saleId);
        if (refreshedItem) {
          await openDetailWithClaim(refreshedItem);
        } else {
          setExpandedSaleId(null);
        }
      }
    } catch (err) {
      setError(err?.message || 'No se pudo forzar la liberación del retiro.');
    } finally {
      setIsForcingRelease(false);
    }
  };

  const handlePrintDeliveryNote = async () => {
    if (!deliveryReceipt || isPrinting) return;

    let printWindow;
    setIsPrinting(true);
    setPrintError(null);
    try {
      printWindow = window.open('about:blank', '_blank');
      if (!printWindow) {
        throw new Error('El navegador bloqueó la ventana de impresión. Permita ventanas emergentes e intente de nuevo.');
      }

      const note = await getDeliveryNoteBlob(deliveryReceipt.saleId, deliveryReceipt.deliveryId);
      const objectUrl = URL.createObjectURL(note);
      printWindow.opener = null;
      printWindow.location.replace(objectUrl);
      window.setTimeout(() => URL.revokeObjectURL(objectUrl), 60_000);
    } catch (err) {
      if (printWindow && !printWindow.closed) printWindow.close();
      setPrintError(err.message || 'No se pudo abrir la Nota de Despacho. El retiro permanece registrado.');
    } finally {
      setIsPrinting(false);
    }
  };

  // KPIs de la página actual; sólo los conteos de custodia y parciales se reemplazan por
  // los totales server-side (search-only) cuando la primera página ya respondió.
  const kpiSummary = useMemo(() => {
    const customerKeys = new Set();
    let unitsToDeliver = 0;
    let pendingLines = 0;
    let partialPickups = 0;
    let custodyLocal = 0;
    let custodyPrimary = 0;

    for (const pickup of pickups) {
      const metrics = getPickupProgressMetrics(pickup);
      const value = getPendingValue(pickup);

      unitsToDeliver += metrics.pending;
      pendingLines += (pickup.items || []).filter(
        (item) => toFiniteNumber(item?.pendingQuantity) > 0
      ).length;
      if (metrics.delivered > 0 && metrics.pending > 0) partialPickups += 1;
      custodyLocal += value.local;
      custodyPrimary += value.primary;

      const customerKey = getCustomerKey(pickup);
      if (customerKey) customerKeys.add(customerKey);
    }

    return {
      activeCustody: pickups.length,
      distinctCustomers: customerKeys.size,
      unitsToDeliver: roundAwayFromZero(unitsToDeliver, 3),
      pendingLines,
      partialPickups,
      custodyLocal: roundAwayFromZero(custodyLocal, 2),
      custodyPrimary: roundAwayFromZero(custodyPrimary, 4),
    };
  }, [pickups]);

  const hasServerCounts = statusCounts !== null;
  const allStatusCount = (statusCounts?.notPicked ?? 0) + (statusCounts?.partial ?? 0);
  const statusTabCounts = {
    '': allStatusCount,
    NotPickedUp: statusCounts?.notPicked ?? 0,
    Partial: statusCounts?.partial ?? 0,
  };
  const activeCustodyCount = hasServerCounts
    ? statusCounts.notPicked + statusCounts.partial
    : kpiSummary.activeCustody;
  const partialPickupsCount = hasServerCounts
    ? statusCounts.partial
    : kpiSummary.partialPickups;

  const hasActiveSearch = Boolean(searchQuery.trim());
  const hasActiveStatusFilter = Boolean(statusFilter);
  const canClearFilters = hasActiveSearch || hasActiveStatusFilter || Boolean(sortOrder);

  const detailPickupIndex = expandedSaleId == null ? -1 : pickups.findIndex((p) => p.saleId === expandedSaleId);
  const detailPickup = detailPickupIndex >= 0 ? pickups[detailPickupIndex] : null;
  const detailPickupReturns = detailPickup ? (pickupReturnsMap[detailPickup.saleId] || []) : [];
  const detailPickupModel = detailPickup
    ? {
        title: getInvoiceLabel(detailPickup),
        returnBadgeLabel: detailPickupReturns.length > 0 ? `Dev. parcial (${detailPickupReturns.length})` : null,
        returns: detailPickupReturns,
        subtitle: `Pagado: ${formatPickupDate(detailPickup.date)} · ${formatPickupTime(detailPickup.date)}`,
        statusLabel: detailPickup.deliveryStatus === 'PartiallyDelivered' ? 'Parcial' : 'Sin retirar',
        statusTone: detailPickup.deliveryStatus === 'PartiallyDelivered' ? 'warning' : 'info',
        customerName: detailPickup.customerName || 'Consumidor Final',
        customerDocument: detailPickup.customerCedula || null,
        operatorLabel: 'Cajero',
        operatorName: detailPickup.cashierName || 'Usuario Desconocido',
        items: (detailPickup.items || []).map((item, idx) => ({
          id: item.id ?? idx,
          productName: item.productName,
          quantity: item.quantity,
          deliveredQuantity: item.deliveredQuantity ?? 0,
          pendingQuantity: item.pendingQuantity ?? 0,
          unitPriceLocal: item.unitPriceBsS,
          subtotalLocal: item.subtotalBsS,
        })),
        showDeliveryProgress: true,
        rateLabel: 'Tasa aplicada',
        rateValue: detailPickup.appliedRate || 0,
        primaryTotal: effectiveTotalUsd(detailPickup),
        localTotal: detailPickup.totalBsS || 0,
        primaryTotalLabel: 'Total Factura',
      }
    : null;

  const loadingBlock = (
    <div className="ent-loading" role="status">
      <Loader2 size={20} className="animate-spin" aria-hidden="true" />
      Cargando retiros pendientes...
    </div>
  );

  const emptyBlock = (
    <div className="ent-empty ppk-empty">
      <span className="ent-empty-icon" aria-hidden="true">
        <PackageCheck size={26} />
      </span>
      <p className="ent-empty-title">
        {hasActiveSearch
          ? 'Sin resultados para tu búsqueda'
          : hasActiveStatusFilter
            ? 'Sin resultados con los filtros seleccionados'
            : 'No hay mercancía pendiente por retirar'}
      </p>
      <p className="ent-empty-subtitle">
        {hasActiveSearch
          ? 'No se encontraron pedidos que coincidan con la búsqueda.'
          : hasActiveStatusFilter
            ? 'Prueba con otro estado o limpia los filtros para ver todos los retiros.'
            : 'Todos los apartados pagados han sido entregados a sus respectivos clientes.'}
      </p>
      <div className="ent-empty-actions">
        {canClearFilters ? (
          <button type="button" className="ent-btn ent-btn-secondary" onClick={handleClearFilters}>
            <X size={14} aria-hidden="true" /> Limpiar filtros
          </button>
        ) : (
          <button
            type="button"
            className="ent-btn ent-btn-secondary"
            onClick={loadPickups}
            disabled={loading}
          >
            <RefreshCw size={14} aria-hidden="true" /> Actualizar
          </button>
        )}
      </div>
    </div>
  );

  const paginationFooter = (
    <EnterprisePagination
      currentPage={currentPage}
      totalPages={totalPages}
      totalCount={totalCount}
      onPageChange={handlePageChange}
      loading={loading}
      itemLabel="retiros"
      itemLabelSingular="retiro"
      pageSize={PAGE_SIZE}
    />
  );

  // S2: status and sort travel to the server so the whole custody dataset is filtered/sorted,
  // not only the 25 rows of the current page.
  const toolbarContent = (
    <>
      <div className="ent-search ppk-search">
        <Search size={16} className="ent-search-icon" aria-hidden="true" />
        <input
          type="text"
          maxLength={120}
          value={searchQuery}
          onChange={(event) => setSearchQuery(event.target.value)}
          placeholder="Buscar por N° factura, cliente, cédula/RIF o producto..."
          aria-label="Buscar retiros pendientes"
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

      <div className="ent-tabs ppk-status-tabs" role="group" aria-label="Filtrar retiros por estado">
        {STATUS_FILTER_OPTIONS.map((option) => (
          <button
            key={option.value || 'all'}
            type="button"
            className={`ent-tab${statusFilter === option.value ? ' is-active' : ''}`}
            aria-pressed={statusFilter === option.value}
            onClick={() => handleStatusFilterChange(option.value)}
          >
            {option.label}
            <span className="ent-tab-count">{statusTabCounts[option.value]}</span>
          </button>
        ))}
      </div>

      <select
        className="ent-select ppk-sort-select"
        value={sortOrder}
        onChange={(event) => handleSortChange(event.target.value)}
        aria-label="Ordenar retiros"
      >
        {SORT_OPTIONS.map((option) => (
          <option key={option.value || 'newest'} value={option.value}>
            {option.label}
          </option>
        ))}
      </select>

      <span className="ent-chip is-accent ppk-results-chip">
        Resultados: {totalCount} {totalCount === 1 ? 'pedido' : 'pedidos'}
      </span>
    </>
  );

  let desktopBody;
  if (loading && pickups.length === 0) {
    desktopBody = loadingBlock;
  } else if (pickups.length === 0 && !error) {
    desktopBody = emptyBlock;
  } else {
    desktopBody = (
      <>
        <div className="ent-table-scroll">
          <table className="ent-table ent-table--caps ppk-table">
            <thead>
              <tr>
                <th>Pedido / Fecha</th>
                <th>Cliente</th>
                <th className="is-center">Pendiente</th>
                <th className="is-center">Estado</th>
                <th className="is-right" />
              </tr>
            </thead>
            <tbody>
              {pickups.map((pickup) => {
                const isExpanded = expandedSaleId === pickup.saleId;
                const isPartial = pickup.deliveryStatus === 'PartiallyDelivered';
                const metrics = getPickupProgressMetrics(pickup);
                const customerName = pickup.customerName || 'Consumidor Final';

                return (
                  <Fragment key={pickup.saleId}>
                    <tr
                      className={`ppk-row${isExpanded ? ' is-selected' : ''}`}
                      onClick={() => toggleExpand(pickup.saleId)}
                    >
                      <td>
                        <div className="ppk-invoice-cell">
                          <span className="ppk-row-chevron" aria-hidden="true">
                            {isExpanded ? <ChevronDown size={16} /> : <ChevronRight size={16} />}
                          </span>
                          <div className="ppk-invoice-body">
                            <span className="ppk-invoice-id" title={getInvoiceTitle(pickup)}>
                              {getInvoiceLabel(pickup)}
                            </span>
                            <span className="ent-cell-meta">
                              {formatPickupDate(pickup.date)}
                            </span>
                          </div>
                        </div>
                      </td>

                      <td>
                        <div className="ppk-customer-cell">
                          <span className="ppk-avatar" aria-hidden="true">
                            {getCustomerInitials(customerName)}
                          </span>
                          <div className="ppk-customer-body">
                            <span className="ppk-customer-name" title={customerName}>
                              {customerName}
                            </span>
                            <span className="ent-cell-meta ppk-customer-meta">
                              {getCustomerMeta(pickup)}
                            </span>
                            <ResourceLockBadge activeClaim={pickup.activeClaim} />
                          </div>
                        </div>
                      </td>

                      <td>
                        <div className="ppk-pending-cell">
                          <span
                            className={`ppk-pending-ratio${isPartial ? ' is-partial' : ''}`}
                            title={`${formatQuantity(metrics.delivered)} de ${formatQuantity(metrics.total)} entregadas`}
                          >
                            {formatQuantity(metrics.pending)} de {formatQuantity(metrics.total)} pend.
                          </span>
                          <span
                            className="ppk-progress-track"
                            role="progressbar"
                            aria-valuemin="0"
                            aria-valuemax="100"
                            aria-valuenow={metrics.percent}
                            aria-label={`Progreso de entrega: ${formatQuantity(metrics.delivered)} de ${formatQuantity(metrics.total)} unidades`}
                          >
                            <span
                              className="ppk-progress-fill"
                              style={{ width: `${metrics.percent}%` }}
                            />
                          </span>
                        </div>
                      </td>

                      <td className="is-center">
                        <span className={`ppk-status-pill${isPartial ? ' is-partial' : ''}`}>
                          <span className="ppk-status-dot" aria-hidden="true" />
                          {isPartial ? 'Parcial' : 'Sin retirar'}
                        </span>
                      </td>

                      <td className="ent-cell-actions" onClick={(event) => event.stopPropagation()}>
                        <div className="ppk-row-actions">
                          {canForceRelease && isLockedByOther(pickup) && (
                            <button
                              type="button"
                              className="ent-btn-icon"
                              title="Forzar liberación de reclamo"
                              aria-label={`Forzar liberación del retiro #${pickup.saleId}`}
                              onClick={() => setForceReleaseTarget(pickup)}
                            >
                              <Unlock size={15} aria-hidden="true" />
                            </button>
                          )}
                          <button
                            type="button"
                            className={`ent-btn-icon ppk-eye-btn${isExpanded ? ' is-open' : ''}`}
                            title="Ver detalle"
                            aria-label={`Ver detalle del retiro #${pickup.saleId}`}
                            aria-expanded={isExpanded}
                            onClick={() => openDetailWithClaim(pickup)}
                          >
                            <Eye size={16} aria-hidden="true" />
                          </button>
                        </div>
                      </td>
                    </tr>
                  </Fragment>
                );
              })}
            </tbody>
          </table>
        </div>
        {paginationFooter}
      </>
    );
  }

  useTopbarConfig(() => ({
    icon: PackageCheck,
    title: 'Retiros Pendientes',
    subtitle: 'Mercancía pagada al 100% pendiente de entrega física al cliente.',
    actions: (
      <button
        type="button"
        className="ent-btn ent-btn-secondary ent-btn-sm"
        onClick={loadPickups}
        disabled={loading}
      >
        <RefreshCw size={15} className={loading ? 'spin' : ''} aria-hidden="true" />
        Actualizar
      </button>
    ),
  }), [loadPickups, loading]);

  return (
    <div className="ent-page pending-orders-container ppk-container">
      <div className="ent-kpi-strip ppk-kpi-strip">
        <div className="ent-kpi">
          <span className="ent-kpi-accent" aria-hidden="true" />
          <div className="ent-kpi-body">
            <span className="ent-kpi-label">Custodias activas</span>
            <span className="ent-kpi-value is-sm">{activeCustodyCount}</span>
            <span className="ent-kpi-sub">
              {kpiSummary.distinctCustomers === 1
                ? '1 cliente en esta página'
                : `${kpiSummary.distinctCustomers} clientes en esta página`}
            </span>
          </div>
        </div>

        <div className="ent-kpi">
          <span className="ent-kpi-accent is-warning" aria-hidden="true" />
          <div className="ent-kpi-body">
            <span className="ent-kpi-label">
              Unidades por entregar
              <span className="ppk-kpi-scope">Página actual</span>
            </span>
            <span className="ent-kpi-value is-sm">{formatQuantity(kpiSummary.unitsToDeliver)} uds.</span>
            <span className="ent-kpi-sub">
              {kpiSummary.pendingLines === 1
                ? '1 línea de producto por despachar'
                : `${kpiSummary.pendingLines} líneas de producto por despachar`}
            </span>
          </div>
        </div>

        <div className="ent-kpi">
          <span className="ent-kpi-accent ppk-kpi-accent is-info" aria-hidden="true" />
          <div className="ent-kpi-body">
            <span className="ent-kpi-label">Retiros parciales</span>
            <span className="ent-kpi-value is-sm">
              {partialPickupsCount} {partialPickupsCount === 1 ? 'parcial' : 'parciales'}
            </span>
            <span className="ent-kpi-sub">
              {partialPickupsCount === 0
                ? 'Sin entregas parciales registradas'
                : partialPickupsCount === 1
                  ? 'Factura con retiro parcial en curso'
                  : 'Facturas con retiro parcial en curso'}
            </span>
          </div>
        </div>

        <div className="ent-kpi">
          <span className="ent-kpi-accent is-success" aria-hidden="true" />
          <div className="ent-kpi-body">
            <span className="ent-kpi-label">
              Valor en custodia
              <span className="ppk-kpi-scope">Página actual</span>
            </span>
            <span
              className="ent-kpi-value is-sm"
              title={`Valor pendiente en ${localLabel}${isDual ? ` y ${primaryLabel}` : ''}`}
            >
              {formatSecondary(kpiSummary.custodyLocal)}
            </span>
            {isDual && (
              <span className="ent-kpi-sub">{formatPrimary(kpiSummary.custodyPrimary)}</span>
            )}
          </div>
        </div>
      </div>

      {successMessage && (
        <div className="alert-box success-alert mb-4 flex-align-center gap-2 ppk-success-alert" role="status" aria-live="polite">
          <CheckCircle size={20} className="flex-shrink-0" aria-hidden="true" />
          <span className="ppk-success-message">{successMessage}</span>
          {deliveryReceipt && (
            <button
              type="button"
              className="ent-btn ent-btn-secondary ent-btn-sm ppk-print-button"
              onClick={handlePrintDeliveryNote}
              disabled={isPrinting}
            >
              {isPrinting ? (
                <Loader2 className="animate-spin" size={16} aria-hidden="true" />
              ) : (
                <Printer size={16} aria-hidden="true" />
              )}
              {isPrinting ? 'Preparando...' : 'Imprimir Nota de Despacho'}
            </button>
          )}
          <button
            type="button"
            className="btn btn-sm btn-link text-success ml-auto ppk-alert-close"
            onClick={() => {
              setSuccessMessage(null);
              setDeliveryReceipt(null);
              setPrintError(null);
            }}
          >
            Aceptar
          </button>
        </div>
      )}

      {printError && (
        <div className="alert-box danger-alert mb-4 ppk-print-error" role="alert">
          <AlertCircle size={20} className="flex-shrink-0" aria-hidden="true" />
          <span>{printError}</span>
        </div>
      )}

      {error && (
        <div className="alert-box danger-alert mb-4" role="alert">
          <AlertCircle size={20} className="flex-shrink-0" aria-hidden="true" />
          <span>{error}</span>
        </div>
      )}

      {isMobile ? (
        <>
          <div className="ent-toolbar-card ppk-toolbar-card">{toolbarContent}</div>

          {loading && pickups.length === 0 ? (
            <div className="ent-table-card">{loadingBlock}</div>
          ) : pickups.length === 0 && !error ? (
            <div className="ent-table-card">{emptyBlock}</div>
          ) : (
            <>
              <div className="pending-mobile-view ppk-mobile-list">
                {pickups.map((pickup) => {
                  const isExpanded = expandedSaleId === pickup.saleId;

                  return (
                    <div key={pickup.saleId} className="pending-mobile-card">
                      <div className="pending-mobile-card-header">
                        <div>
                          <div
                            className="font-bold text-base flex-align-center gap-1 cursor-pointer"
                            onClick={() => toggleExpand(pickup.saleId)}
                          >
                            {isExpanded
                              ? <ChevronDown size={18} className="ppk-caret-mobile" />
                              : <ChevronRight size={18} className="ppk-caret-mobile" />}
                            Factura N° {pickup.invoiceNumber || pickup.saleId}
                          </div>
                          <div className="text-xs text-muted mt-1">
                            {new Date(pickup.date).toLocaleDateString()} {new Date(pickup.date).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}
                          </div>
                        </div>

                        <PickupStatus pickup={pickup} size="mobile" />
                      </div>

                      <div className="pending-mobile-card-customer">
                        <div className="flex-align-center gap-1 font-bold pending-mobile-card-customer-name overflow-hidden ppk-customer-mobile">
                          <User size={15} className="text-muted flex-shrink-0" />
                          <span
                            title={pickup.customerName || 'Consumidor Final'}
                            className="text-truncate d-inline-block ppk-maxw100"
                          >
                            {pickup.customerName || 'Consumidor Final'}
                          </span>
                        </div>
                        <div className="text-xs text-muted mt-1 ml-4 d-flex flex-column ppk-customer-meta-col">
                          <span>RIF/Cédula: <strong>{pickup.customerCedula || 'N/A'}</strong></span>
                          {pickup.customerPhone && <span>Tel: <strong>{pickup.customerPhone}</strong></span>}
                          <ResourceLockBadge activeClaim={pickup.activeClaim} />
                        </div>
                      </div>

                      <div className="pending-mobile-card-summary ppk-summary-grid">
                        {isDual && (
                          <div>
                            <div className="text-xs text-muted mb-1">Total ({primaryLabel})</div>
                            <div className="font-bold text-primary text-nowrap ppk-total-sm">
                              {formatPrimary(effectiveTotalUsd(pickup))}
                            </div>
                          </div>
                        )}
                        <div className={isDual ? 'text-right' : ''}>
                          <div className="text-xs text-muted mb-1">Total ({localLabel})</div>
                          <div className="font-bold font-mono text-primary text-nowrap ppk-total-sm">
                            {formatNumberEs(pickup.totalBsS)}
                          </div>
                        </div>
                      </div>

                      <div className="pending-mobile-card-actions d-flex gap-2 align-center">
                        <button
                          type="button"
                          className="ent-btn ent-btn-secondary flex-1"
                          onClick={() => openDetailWithClaim(pickup)}
                        >
                          <Eye size={17} aria-hidden="true" /> Ver detalle
                        </button>
                        {canForceRelease && isLockedByOther(pickup) && (
                          <button
                            type="button"
                            className="ent-btn ent-btn-secondary"
                            onClick={() => setForceReleaseTarget(pickup)}
                          >
                            <Unlock size={15} aria-hidden="true" /> Liberar
                          </button>
                        )}
                      </div>
                    </div>
                  );
                })}
              </div>

              <div className="ent-table-card ppk-mobile-pagination">
                {paginationFooter}
              </div>
            </>
          )}
        </>
      ) : (
        <section className="ent-table-card ppk-table-card">
          <div className="ent-table-toolbar ppk-toolbar">{toolbarContent}</div>
          {desktopBody}
        </section>
      )}

      {selectedPickup && (
        <PartialDeliveryModal
          pickup={selectedPickup}
          prefillPending={prefillPending}
          onClose={handleClosePartialDeliveryModal}
          onConfirm={handlePartialDelivery}
          onRejected={handleRejectedPartialDelivery}
        />
      )}

      <OrderDetailModal
        isOpen={Boolean(detailPickupModel)}
        onClose={closeDetailWithRelease}
        detail={detailPickupModel}
        lockBanner={detailPickup && (isLockedByOther(detailPickup) || detailConflictMessage) ? (
          <ResourceLockBanner
            activeClaim={detailPickup.activeClaim}
            message={detailConflictMessage}
            canForceRelease={canForceRelease}
            onForceRelease={() => setForceReleaseTarget(detailPickup)}
            busy={isForcingRelease}
          />
        ) : null}
        canGoPrevious={detailPickupIndex > 0}
        canGoNext={detailPickupIndex >= 0 && detailPickupIndex < pickups.length - 1}
        onPrevious={() => {
          if (detailPickupIndex > 0) {
            openDetailWithClaim(pickups[detailPickupIndex - 1]);
          }
        }}
        onNext={() => {
          if (detailPickupIndex >= 0 && detailPickupIndex < pickups.length - 1) {
            openDetailWithClaim(pickups[detailPickupIndex + 1]);
          }
        }}
        onOpenReturnTicket={handleOpenReturnTicket}
        footerActions={detailPickup ? (
          <>
            {!isDriver && (
              <button
                type="button"
                className="ent-btn ent-btn-secondary"
                disabled={Boolean(isLockedByOther(detailPickup) || detailConflictMessage)}
                onClick={() => handleDetailReturn(detailPickup)}
              >
                <RotateCcw size={15} aria-hidden="true" /> Devolver
              </button>
            )}
            <button
              type="button"
              className="ent-btn ent-btn-secondary"
              disabled={Boolean(isLockedByOther(detailPickup) || detailConflictMessage)}
              onClick={() => handleDetailDelivery(detailPickup)}
            >
              <PackageCheck size={15} aria-hidden="true" /> Entrega Parcial
            </button>
            <button
              type="button"
              className="ent-btn ent-btn-primary"
              disabled={Boolean(isLockedByOther(detailPickup) || detailConflictMessage)}
              onClick={() => handleDetailDelivery(detailPickup, true)}
            >
              <CheckCircle size={15} aria-hidden="true" /> Retiro Completo (100%)
            </button>
          </>
        ) : null}
      />

      <RegisterReturnModal
        isOpen={Boolean(returnPickupSaleId)}
        onClose={handleCloseReturnModal}
        saleId={returnPickupSaleId}
        claimContext={returnPickupSaleId ? {
          claimToken: pickupLease.getTokenFor(returnPickupSaleId),
          sessionId: getClaimSessionId(),
          requireActiveClaim: true,
        } : null}
        onCompleted={handleReturnCompleted}
        onStartExchange={(ctx) => {
          setReturnPickupSaleId(null);
          exchangeCtx?.startExchange?.({ ...ctx, claimContext: null });
        }}
      />

      <ReturnTicketModal
        isOpen={Boolean(returnTicket)}
        onClose={() => setReturnTicket(null)}
        ticket={returnTicket}
      />

      <ConfirmModal
        isOpen={Boolean(forceReleaseTarget)}
        onClose={() => { if (!isForcingRelease) setForceReleaseTarget(null); }}
        onConfirm={handleConfirmForceRelease}
        title="Forzar liberación de reclamo"
        message={forceReleaseTarget
          ? `¿Desea liberar el control activo sobre ${getInvoiceTitle(forceReleaseTarget)}? El cajero actual perderá el bloqueo de gestión.`
          : ''}
        confirmText={isForcingRelease ? 'Liberando...' : 'Sí, liberar'}
        cancelText="Cancelar"
        variant="warning"
      />
    </div>
  );
}
