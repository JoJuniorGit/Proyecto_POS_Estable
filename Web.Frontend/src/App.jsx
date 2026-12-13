import { useState, useEffect, useRef, lazy, Suspense, useCallback } from 'react';
import { AuthProvider, useAuth } from './context/AuthContext';
import { ExchangeRateProvider, useExchangeRate } from './context/ExchangeRateContext';
import { CurrencyFormatProvider } from './context/CurrencyFormatContext';
import { MonetaryProfileProvider } from './context/MonetaryProfileContext';
import { CartProvider, useCart } from './context/CartContext';
import { AuthorizationProvider, useAuthorization } from './components/authorization/AuthorizationProvider';
import AuthorizationNotifications from './components/authorization/AuthorizationNotifications';
import { ExchangeReturnProvider, useExchangeReturn } from './context/ExchangeReturnContext';
import ReturnTicketModal from './components/returns/ReturnTicketModal';
import Layout from './components/layout/Layout';
import LoginPage from './pages/LoginPage';
import CheckoutModal from './components/checkout/CheckoutModal';
import HoldSaleModal from './components/pos/HoldSaleModal';
import SuccessScreen from './components/checkout/SuccessScreen';
import FullScreenLoader from './components/ui/FullScreenLoader';
import SaleRecoveryModal from './components/pos/SaleRecoveryModal';
import { useShutdownGuard } from './hooks/useShutdownGuard';
import { hasOpenModals } from './utils/modalRegistry';
import { isSnapshotOwnedByCashier } from './utils/saleRecovery';
import { isValidView, normalizeRole, resolveAccessibleView } from './navigation/roleViews';
import AccessDenied from './navigation/AccessDenied';

// 8.6-M5: code splitting — cada página se carga como chunk propio (React.lazy).
const PosPage = lazy(() => import('./pages/PosPage'));
const CatalogPage = lazy(() => import('./pages/CatalogPage'));
const HistoryPage = lazy(() => import('./pages/HistoryPage'));
const ProfitabilityPage = lazy(() => import('./pages/ProfitabilityPage'));
const InventoryHealthPage = lazy(() => import('./pages/InventoryHealthPage'));
const PendingOrdersPage = lazy(() => import('./pages/PendingOrdersPage'));
const PendingPickupsPage = lazy(() => import('./pages/PendingPickupsPage'));
const CreditReceivablesPage = lazy(() => import('./pages/CreditReceivablesPage'));
const RegisterPage = lazy(() => import('./pages/RegisterPage'));
const RegisterClosePage = lazy(() => import('./pages/RegisterClosePage'));
const StockCountPage = lazy(() => import('./pages/StockCountPage'));
const SettingsPage = lazy(() => import('./pages/SettingsPage'));
const ExchangeRatePage = lazy(() => import('./pages/ExchangeRatePage'));

function getInitialView() {
  const hash = window.location.hash.replace('#', '').trim();
  if (hash && isValidView(hash)) {
    return hash;
  }
  const saved = localStorage.getItem('pos_active_view');
  if (saved && isValidView(saved)) {
    return saved;
  }
  return 'pos';
}

function MainApp() {
  const { isAuthenticated, user } = useAuth();
  const { isWaitOpen, cancelWait } = useAuthorization();
  const [currentView, setCurrentView] = useState(getInitialView);
  const [isCheckoutOpen, setIsCheckoutOpen] = useState(false);
  const [isHoldModalOpen, setIsHoldModalOpen] = useState(false);
  const [completedInvoice, setCompletedInvoice] = useState(null);
  const [completedHoldSuccess, setCompletedHoldSuccess] = useState(null);
  const [exchangeReturnTicket, setExchangeReturnTicket] = useState(null);
  const [isNotificationsOpen, setIsNotificationsOpen] = useState(false);
  const checkoutRef = useRef(null);
  const pendingExchangeCustomerRef = useRef(null);

  const { exchangeRate, isRateOutdated } = useExchangeRate();
  const { pendingExchange, exchangeSeq, clearExchange } = useExchangeReturn() || {};
  const { currentSale, totalUSD, totalBsS, resetCart, updateCustomer, items, pendingRecovery, recoveryError, recoveryProcessing, recoverPendingSale, discardPendingRecovery, flushSaleState } = useCart();
  // #12: el modal de recuperación solo se muestra al cajero dueño del snapshot.
  const isRecoveryVisible = Boolean(pendingRecovery) && isSnapshotOwnedByCashier(pendingRecovery, user?.id);

  const viewAccess = resolveAccessibleView(user?.role, currentView);
  const activeView = viewAccess.allowed ? currentView : viewAccess.view;
  // 8.150 (T8): la cola de notificaciones solo existe para sesiones Admin/Manager.
  const normalizedRole = normalizeRole(user?.role);
  const isElevatedSession = normalizedRole === 'Admin' || normalizedRole === 'Manager';

  useEffect(() => {
    if (!isAuthenticated) return;
    const resolved = resolveAccessibleView(user?.role, currentView);
    if (!resolved.allowed && resolved.view) {
      setCurrentView(resolved.view);
      localStorage.setItem('pos_active_view', resolved.view);
    }
  }, [isAuthenticated, user?.role, currentView]);

  useEffect(() => {
    function handleHashChange() {
      const hash = window.location.hash.replace('#', '').trim();
      if (isValidView(hash)) {
        setCurrentView(hash);
        localStorage.setItem('pos_active_view', hash);
      }
    }
    window.addEventListener('hashchange', handleHashChange);
    return () => window.removeEventListener('hashchange', handleHashChange);
  }, []);

  const handleNavigate = useCallback((view) => {
    setCurrentView(view);
    localStorage.setItem('pos_active_view', view);
    window.location.hash = view;
  }, []);

  useEffect(() => {
    if (!exchangeSeq || !pendingExchange) return;
    let cancelled = false;
    const prepareExchangeCart = async () => {
      handleNavigate('pos');
      setIsCheckoutOpen(false);
      const targetCustomerId = (!pendingExchange.isGeneralCustomer && pendingExchange.customerId)
        ? pendingExchange.customerId
        : null;
      pendingExchangeCustomerRef.current = targetCustomerId;
      const needsNewSale = !currentSale || currentSale.status !== 'Pending' || (currentSale.items?.length || 0) > 0;
      if (needsNewSale) {
        await resetCart();
        return;
      }
      if (!cancelled && targetCustomerId && currentSale.customerId !== targetCustomerId) {
        pendingExchangeCustomerRef.current = null;
        await updateCustomer(targetCustomerId);
      } else {
        pendingExchangeCustomerRef.current = null;
      }
    };
    prepareExchangeCart().catch((err) => {
      console.warn('[App] Error preparando carrito para cambio:', err);
    });
    return () => { cancelled = true; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [exchangeSeq]);

  useEffect(() => {
    const targetCustomerId = pendingExchangeCustomerRef.current;
    if (!targetCustomerId || !currentSale?.id || currentSale.status !== 'Pending') return;
    if (currentSale.customerId === targetCustomerId) {
      pendingExchangeCustomerRef.current = null;
      return;
    }
    pendingExchangeCustomerRef.current = null;
    updateCustomer(targetCustomerId).catch((err) => {
      console.warn('[App] No se pudo asignar el cliente del cambio al carrito:', err);
    });
  }, [currentSale?.id, currentSale?.status, currentSale?.customerId, updateCustomer]);

  const handleCheckoutSuccess = async (outcomeOrInvoice, cartResetOk = true) => {
    setIsCheckoutOpen(false);
    // 8.5-WEB5: si el CheckoutModal no logró iniciar una nueva venta, se re-intenta aquí antes de
    // anunciar el éxito (evita dejar el carrito con la venta ya liquidada).
    if (!cartResetOk) {
      const ok = await resetCart();
      if (!ok) {
        console.warn('[App] No se pudo iniciar la nueva venta tras la liquidación.');
      }
    }
    if (outcomeOrInvoice && typeof outcomeOrInvoice === 'object' && outcomeOrInvoice.exchangeReturn) {
      clearExchange?.();
      setExchangeReturnTicket(outcomeOrInvoice.exchangeReturn);
      return;
    }
    setCompletedInvoice(outcomeOrInvoice);
  };

  const handleHoldSuccess = async () => {
    const saleId = currentSale?.id;
    setIsHoldModalOpen(false);
    const ok = await resetCart();
    if (!ok) {
      // 8.5-WEB5: no anunciar éxito si el carrito no pudo iniciar una nueva venta.
      setCompletedHoldSuccess({
        title: "Pedido Guardado en Espera",
        badgeText: saleId ? `Pedido N° #${saleId}` : null,
        message: "El pedido fue guardado correctamente, pero no se pudo iniciar una nueva venta automáticamente. Intente crear una nueva venta manualmente o recargue la página."
      });
      return;
    }
    setCompletedHoldSuccess({
      title: "¡Pedido Guardado en Espera!",
      badgeText: saleId ? `Pedido N° #${saleId}` : null,
      message: "El pedido fue asignado al cliente y guardado en espera correctamente."
    });
  };

  const handleCloseHoldSuccess = useCallback(() => {
    setCompletedHoldSuccess(null);
    handleNavigate('pending');
  }, [handleNavigate]);

  const handleCloseCompletedInvoice = useCallback(() => {
    setCompletedInvoice(null);
  }, []);

  const isExternalModalOpen = isCheckoutOpen || isHoldModalOpen || Boolean(completedInvoice) || Boolean(completedHoldSuccess) || Boolean(exchangeReturnTicket) || isWaitOpen || isNotificationsOpen;

  const handleCloseExternalModal = () => {
    // 8.150 (T7): la espera de autorizacion bloquea la terminal; ESC la cancela como el boton.
    if (isWaitOpen) {
      cancelWait();
      return true;
    }
    if (isCheckoutOpen) {
      if (checkoutRef.current) {
        const closed = checkoutRef.current.requestClose();
        if (closed === false) return false;
      }
      setIsCheckoutOpen(false);
      return true;
    }
    if (isHoldModalOpen) {
      setIsHoldModalOpen(false);
      return true;
    }
    if (completedInvoice) {
      setCompletedInvoice(null);
      return true;
    }
    if (completedHoldSuccess) {
      setCompletedHoldSuccess(null);
      return true;
    }
    if (exchangeReturnTicket) {
      setExchangeReturnTicket(null);
      return true;
    }
    return false;
  };

  const renderView = () => {
    if (!activeView) {
      return <AccessDenied />;
    }
    switch (activeView) {
      case 'pos':
        return (
          <PosPage
            onOpenCheckout={() => setIsCheckoutOpen(true)}
            onOpenHold={() => setIsHoldModalOpen(true)}
            isExternalModalOpen={isExternalModalOpen}
            onCloseExternalModal={handleCloseExternalModal}
          />
        );
      case 'catalog':
        return <CatalogPage />;
      case 'history':
        return <HistoryPage />;
      case 'profitability':
        return <ProfitabilityPage />;
      case 'inventory-health':
        return <InventoryHealthPage />;
      case 'pending':
        return <PendingOrdersPage onNavigate={handleNavigate} />;
      case 'pickups':
        return <PendingPickupsPage />;
      case 'credit':
        return <CreditReceivablesPage />;
      case 'register':
        return <RegisterPage />;
      case 'closing':
        return <RegisterClosePage />;
      case 'stock-count':
        return <StockCountPage />;
      case 'settings':
        return <SettingsPage />;
      case 'exchange':
        return <ExchangeRatePage />;
      default:
        return <AccessDenied />;
    }
  };

  const getHasVolatileState = useCallback(() => (
    items.length > 0 ||
    isCheckoutOpen ||
    isHoldModalOpen ||
    Boolean(completedInvoice) ||
    Boolean(completedHoldSuccess) ||
    Boolean(exchangeReturnTicket) ||
    isRecoveryVisible ||
    Boolean(checkoutRef.current?.hasPayments) ||
    hasOpenModals()
  ), [items.length, isCheckoutOpen, isHoldModalOpen, completedInvoice, completedHoldSuccess, exchangeReturnTicket, isRecoveryVisible]);

  useShutdownGuard({ getHasVolatileState, flushState: flushSaleState });

  if (!isAuthenticated) {
    return <LoginPage />;
  }

  return (
    <Layout
      currentView={activeView}
      onNavigate={handleNavigate}
      exchangeRate={exchangeRate}
      isRateOutdated={isRateOutdated}
    >
      <Suspense fallback={<FullScreenLoader />}>
        {renderView()}
      </Suspense>

      {/* Modal de Checkout / Cobro */}
      <CheckoutModal
        ref={checkoutRef}
        isOpen={isCheckoutOpen}
        onClose={() => setIsCheckoutOpen(false)}
        onSuccess={handleCheckoutSuccess}
      />

      {/* Modal de Guardar en Espera */}
      <HoldSaleModal
        isOpen={isHoldModalOpen}
        onClose={() => setIsHoldModalOpen(false)}
        saleId={currentSale?.id}
        currentCustomer={currentSale?.customer || (currentSale?.customerName && currentSale?.customerName !== 'Consumidor Final' ? { id: currentSale.customerId, name: currentSale.customerName, cedulaOrRif: currentSale.customerCedula, creditLimitUSD: currentSale.customerCreditLimitUSD || 0 } : null)}
        saleTotalUSD={totalUSD}
        saleTotalBsS={totalBsS}
        exchangeRate={exchangeRate}
        onSuccess={handleHoldSuccess}
      />

      {/* Overlay de Éxito / Confirmación de Factura */}
      {completedInvoice && (
        <SuccessScreen
          invoiceNumber={completedInvoice}
          onClose={handleCloseCompletedInvoice}
        />
      )}

      <ReturnTicketModal
        isOpen={Boolean(exchangeReturnTicket)}
        onClose={() => setExchangeReturnTicket(null)}
        ticket={exchangeReturnTicket}
      />

      {/* Overlay de Éxito / Confirmación de Guardado en Espera */}
      {completedHoldSuccess && (
        <SuccessScreen
          type="hold"
          title={completedHoldSuccess.title}
          badgeText={completedHoldSuccess.badgeText}
          message={completedHoldSuccess.message}
          buttonText="Ver Pedidos Guardados"
          onClose={handleCloseHoldSuccess}
        />
      )}

      <SaleRecoveryModal
        isOpen={isRecoveryVisible}
        recovery={pendingRecovery}
        isProcessing={recoveryProcessing}
        error={recoveryError}
        onRecover={recoverPendingSale}
        onDiscard={discardPendingRecovery}
      />

      {/* 8.150 (T8): aprobar/rechazar solicitudes remotas solo para Admin/Manager */}
      {isElevatedSession && (
        <AuthorizationNotifications onOpenChange={setIsNotificationsOpen} />
      )}
    </Layout>
  );
}

export default function App() {
  return (
    <AuthProvider>
      <ExchangeRateProvider>
        <CurrencyFormatProvider>
          <MonetaryProfileProvider>
            <ExchangeReturnProvider>
              <CartProvider>
                <AuthorizationProvider>
                  <MainApp />
                </AuthorizationProvider>
              </CartProvider>
            </ExchangeReturnProvider>
          </MonetaryProfileProvider>
        </CurrencyFormatProvider>
      </ExchangeRateProvider>
    </AuthProvider>
  );
}
