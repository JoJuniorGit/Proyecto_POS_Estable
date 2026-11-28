import { useState, useEffect, useCallback, useMemo, useRef } from 'react';
import { getPendingSalesPage, completeSale, addPaymentsBatchToHoldSale, cancelSale, claimSale, releaseSale } from '../services/salesApi';
import { resolvePaginationState } from '../services/api';
import { useExchangeRate } from '../context/ExchangeRateContext';
import { useAuth } from '../context/AuthContext';
import CheckoutModal from '../components/checkout/CheckoutModal';
import EditSaleModal from '../components/pos/EditSaleModal';
import SuccessScreen from '../components/checkout/SuccessScreen';
import Modal from '../components/ui/Modal';
import Pagination from '../components/ui/Pagination';
import PendingOrderDesktopRow from '../components/pending/PendingOrderDesktopRow';
import PendingOrderMobileCard from '../components/pending/PendingOrderMobileCard';
import { formatNumberEs } from '../utils/formatters';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../components/register/registerFormLogic';
import useDebounce from '../hooks/useDebounce';
import { useMediaQuery } from '../utils/useMediaQuery';
import { getLockInfo } from '../utils/holdLock';
import { createHoldOrderLockController } from '../utils/holdOrderLockController';
import { Search, Loader2, Clock, RefreshCw, Trash2, AlertTriangle } from 'lucide-react';
import RoleGuard from '../navigation/RoleGuard';
import { normalizeRole } from '../navigation/roleViews';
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

export default function PendingOrdersPage() {
  return (
    <RoleGuard view="pending">
      <PendingOrdersPageContent />
    </RoleGuard>
  );
}

function PendingOrdersPageContent() {
  const [sales, setSales] = useState([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(null);
  const [expandedSaleId, setExpandedSaleId] = useState(null);
  const [selectedSaleId, setSelectedSaleId] = useState(null);
  const [isDeleting, setIsDeleting] = useState(false);
  const [showConfirmCancel, setShowConfirmCancel] = useState(false);
  const [searchQuery, setSearchQuery] = useState('');
  const [completedLiquidation, setCompletedLiquidation] = useState(null);
  
  const { exchangeRate } = useExchangeRate();
  const { profile: monetaryProfile } = useMonetaryProfile();
  const { isDual, primaryLabel, localLabel } = resolvePendingOrdersCurrencyLabels(monetaryProfile);
  const { user } = useAuth();
  const currentUserId = user?.id;
  const normalizedRole = normalizeRole(user?.role);
  const isElevated = normalizedRole === 'Admin' || normalizedRole === 'Manager';

  const abonoBatchKeysRef = useRef(new Map());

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

      const pagination = resolvePaginationState(total, currentPage, pageSize);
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
    setExpandedSaleId(null);
    setSelectedSaleId(null);
    setCurrentPage(page);
  }, []);

  useEffect(() => {
    // Wait for the debounced search to be applied to page 1 before requesting.
    if (appliedSearch !== debouncedSearch.trim()) return;
    loadPendingData();
  }, [loadPendingData, appliedSearch, debouncedSearch]);

  useEffect(() => {
    const handleRefreshSignal = () => loadPendingData();
    window.addEventListener('onHoldSalesUpdated', handleRefreshSignal);

    return () => {
      window.removeEventListener('onHoldSalesUpdated', handleRefreshSignal);
    };
  }, [loadPendingData]);

  useEffect(() => {
    return () => {
      controller.releaseActive();
    };
  }, [controller]);

  const toggleExpand = (id) => {
    setSelectedSaleId(id);
    setExpandedSaleId(prev => prev === id ? null : id);
  };

  const releaseActiveLock = useCallback(() => controller.releaseActive(), [controller]);

  const handleStartCheckout = async (sale) => {
    const claimed = await controller.start(sale, 'Checkout', currentUserId);
    if (claimed) setSelectedSaleForCheckout(sale);
  };

  const handleEditSale = async (sale) => {
    const claimed = await controller.start(sale, 'Editing', currentUserId);
    if (claimed) {
      setSelectedSaleId(sale.id);
      setSelectedSaleForEdit(sale);
    }
  };

  const handleCloseCheckout = async () => {
    setSelectedSaleForCheckout(null);
    await releaseActiveLock();
    await loadPendingData();
  };

  const handleCloseEdit = async () => {
    setSelectedSaleForEdit(null);
    await releaseActiveLock();
    await loadPendingData();
  };

  const handleForceRelease = async (sale) => {
    await controller.forceRelease(sale);
  };

  const selectedSale = sales.find(s => s.id === selectedSaleId) || sales.find(s => s.id === expandedSaleId);
  const selectedSaleTotalPaidUSD = selectedSale?.totalPaidUSD || (selectedSale?.payments?.reduce((acc, p) => acc + (p.amount || 0), 0)) || 0;
  const hasPayments = selectedSaleTotalPaidUSD > 0 || (selectedSale?.payments && selectedSale.payments.length > 0);
  const canCancelSelectedSale = Boolean(selectedSale && !hasPayments);
  const selectedSaleLockInfo = selectedSale ? getLockInfo(selectedSale, currentUserId) : null;
  const selectedSaleLockedByOther = Boolean(selectedSaleLockInfo?.isLockedByOther);

  const handleConfirmCancelSale = async () => {
    if (!selectedSale || !canCancelSelectedSale) return;
    setIsDeleting(true);
    setError(null);
    const claimed = await controller.start(selectedSale, 'Editing', currentUserId);
    if (!claimed) {
      setShowConfirmCancel(false);
      setIsDeleting(false);
      return;
    }
    try {
      await cancelSale(selectedSale.id);
      setShowConfirmCancel(false);
      setSelectedSaleId(null);
      if (expandedSaleId === selectedSale.id) setExpandedSaleId(null);
      await loadPendingData();
      window.dispatchEvent(new CustomEvent('onHoldSalesUpdated'));
    } catch (err) {
      console.error('[PendingOrdersPage] Error al anular pedido:', err);
      setError(err.message || 'Error al anular el pedido.');
      setShowConfirmCancel(false);
    } finally {
      await controller.releaseActive();
      setIsDeleting(false);
    }
  };

  return (
    <div className="pending-orders-container">
      {/* ── 1. Encabezado Adaptativo ── */}
      <div className="pending-orders-header">
        <div>
          <h1 className="pending-orders-title">
            <Clock className="color-primary" size={26} /> Pedidos Guardados
          </h1>
          <p className="pending-orders-desc">
            Gestiona abonos en {localLabel} protegidos contra devaluación y liquida pedidos sin descontar inventario previamente.
          </p>
        </div>

        <div className="d-flex gap-2 flex-wrap flex-align-center">
          {selectedSale ? (
            <button
              className="btn btn-danger flex-align-center gap-2 font-bold ppo-danger-btn ppo-danger-btn-active"
              onClick={() => setShowConfirmCancel(true)}
              disabled={!canCancelSelectedSale || isDeleting || selectedSaleLockedByOther}
              title={selectedSaleLockedByOther ? selectedSaleLockInfo.label : (hasPayments ? "No se puede anular un pedido con abonos acumulados" : `Anular pedido #${selectedSale.id}`)}
            >
              <Trash2 size={16} /> Anular Pedido #{selectedSale.id}
            </button>
          ) : (
            <button
              className="btn btn-danger flex-align-center gap-2 font-bold ppo-danger-btn ppo-danger-btn-disabled"
              disabled={true}
              title="Seleccione un pedido en la lista para anularlo"
            >
              <Trash2 size={16} /> Anular Pedido
            </button>
          )}

          <button className="btn btn-outline flex-align-center gap-2" onClick={loadPendingData} disabled={loading}>
            <RefreshCw size={16} className={loading ? 'spin' : ''} /> Actualizar
          </button>
        </div>
      </div>

      {/* ── 2. Controles de Búsqueda y Tasa BCV ── */}
      <div className="pending-orders-controls-bar">
        <div className="pending-orders-search-wrapper">
          <input
            type="text"
            className="input-field w-full ppo-search-input"
            placeholder="Buscar por Cliente, Cédula/RIF o ID..."
            value={searchQuery}
            onChange={(e) => setSearchQuery(e.target.value)}
          />
          <Search size={18} className="ppo-search-icon opacity-50" />
        </div>

        {isDual && (
          <div className="pending-orders-bcv-badge">
            Tasa BCV del Día: <span className="rate-value">{formatNumberEs(exchangeRate)} {localLabel}/{primaryLabel}</span>
          </div>
        )}
      </div>

      {error && (
        <div className="alert-box danger-alert mb-4">
          {error}
        </div>
      )}

      {loading && sales.length === 0 ? (
        <div className="ppo-loading text-center">
          <Loader2 size={40} className="spin color-primary mb-4 mx-auto" />
          <p>Cargando pedidos guardados...</p>
        </div>
      ) : sales.length === 0 ? (
        <div className="card p-5 text-center text-muted">
          <p className="ppo-faded">
            {searchQuery.trim()
              ? 'No hay pedidos que coincidan con la búsqueda.'
              : 'No hay pedidos en espera pendientes.'}
          </p>
        </div>
      ) : (
        <>
          {/* ── 3A. VISTA ESCRITORIO (TABLA TRADICIONAL) ── */}
          {!isMobile && (
          <div className="pending-desktop-view">
            <table>
              <thead>
                <tr>
                  <th>ID / Fecha</th>
                  <th>Cliente</th>
                  <th className="text-right">Total Factura ({localLabel})</th>
                  <th className="text-right">Acciones</th>
                </tr>
              </thead>
              <tbody>
                {sales.map((sale) => (
                  <PendingOrderDesktopRow
                    key={sale.id}
                    sale={sale}
                    isExpanded={expandedSaleId === sale.id}
                    lockInfo={getLockInfo(sale, currentUserId)}
                    isElevated={isElevated}
                    onToggle={toggleExpand}
                    onCheckout={handleStartCheckout}
                    onEdit={handleEditSale}
                    onForceRelease={handleForceRelease}
                  />
                ))}
              </tbody>
            </table>
          </div>
          )}

          {/* ── 3B. VISTA MÓVIL (DISEÑO DE TARJETAS / CARD LAYOUT - OPCIÓN B) ── */}
          {isMobile && (
          <div className="pending-mobile-view">
            {sales.map((sale) => (
              <PendingOrderMobileCard
                key={sale.id}
                sale={sale}
                isExpanded={expandedSaleId === sale.id}
                lockInfo={getLockInfo(sale, currentUserId)}
                isElevated={isElevated}
                exchangeRate={exchangeRate}
                onToggle={toggleExpand}
                onCheckout={handleStartCheckout}
                onEdit={handleEditSale}
                onForceRelease={handleForceRelease}
              />
            ))}
          </div>
          )}

          <Pagination
            currentPage={currentPage}
            totalPages={totalPages}
            totalCount={totalCount}
            onPageChange={handlePageChange}
            loading={loading}
            itemLabel="pedidos"
          />
        </>
      )}

      {/* Checkout Modal for Completing OnHold Sales */}
      {selectedSaleForCheckout && (
        <CheckoutModal
          isOpen={!!selectedSaleForCheckout}
          onClose={handleCloseCheckout}
          overrideSale={selectedSaleForCheckout}
          onCompleteSale={async (paymentList, roundingAdjustment, isPendingPickup, idempotencyKey, isFullLiquidation) => {
            try {
              const targetSaleId = selectedSaleForCheckout.id;

              // CLEAN-05-RES: la liquidación total la decide el preview del servidor
              // (`isFullyPaid`); la UI no recalcula una tolerancia local.
              if (isFullLiquidation) {
                const invoiceNumber = await completeSale(targetSaleId, exchangeRate, paymentList, roundingAdjustment, null, isPendingPickup, idempotencyKey);
                setSelectedSaleForCheckout(null);
                await releaseActiveLock();
                await loadPendingData();
                window.dispatchEvent(new CustomEvent('pendingPickupsUpdated'));

                if (isPendingPickup) {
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
                let batchId = abonoBatchKeysRef.current.get(targetSaleId);
                if (!batchId) {
                  batchId = (typeof crypto !== 'undefined' && crypto.randomUUID
                    ? crypto.randomUUID()
                    : `abono-${targetSaleId}-${Date.now()}`);
                  abonoBatchKeysRef.current.set(targetSaleId, batchId);
                }
                await addPaymentsBatchToHoldSale(
                  targetSaleId,
                  paymentList.map((p) => ({
                    paymentMethodId: p.paymentMethodId,
                    amountBsS: p.amountBsS || p.amountLocal,
                    exchangeRate: exchangeRate,
                    referenceNumber: p.referenceNumber || null,
                  })),
                  batchId
                );
                setSelectedSaleForCheckout(null);
                await releaseActiveLock();
                await loadPendingData();
                abonoBatchKeysRef.current.delete(targetSaleId);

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
          onSuccess={loadPendingData}
        />
      )}

      {/* Modal de Confirmación Estilizado para Anulación desde la Sección */}
      {showConfirmCancel && selectedSale && (
        <Modal isOpen={true} onClose={() => setShowConfirmCancel(false)} title="Confirmar Anulación de Pedido" maxWidth="440px">
          <div className="text-center py-2">
            <div className="ppo-cancel-icon">
              <AlertTriangle size={24} />
            </div>
            <h3 className="font-bold text-base mb-2 text-primary">¿Está seguro de que desea anular el Pedido #{selectedSale.id}?</h3>
            <p className="text-xs text-muted mb-4 ppo-confirm-note">
              Esta acción anulará el pedido sin descontar caja y liberará las reservas asociadas. Esta acción no se puede deshacer.
            </p>
            <div className="d-flex justify-center gap-3">
              <button type="button" className="btn btn-outline" onClick={() => setShowConfirmCancel(false)} disabled={isDeleting}>
                Cancelar
              </button>
              <button type="button" className="btn btn-danger d-inline-flex flex-align-center gap-1" onClick={handleConfirmCancelSale} disabled={isDeleting}>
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
