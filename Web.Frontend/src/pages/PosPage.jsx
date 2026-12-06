import { useRef, useState, useCallback, useEffect } from 'react';
import { useCartState, useCartActions } from '../context/CartContext';
import { useExchangeRate } from '../context/ExchangeRateContext';
import { usePosHotkeys } from '../hooks/usePosHotkeys';
import './PosPage.css';
import { useScannerTrap } from '../hooks/useScannerTrap';
import { usePosModalFlow } from '../hooks/usePosModalFlow';
import { useMobileBackGuard } from '../hooks/useMobileBackGuard';
import SearchBar from '../components/pos/SearchBar';
import EmptyCart from '../components/pos/EmptyCart';
import CartTable from '../components/pos/CartTable';
import CartList from '../components/pos/CartList';
import SummaryPanel from '../components/pos/SummaryPanel';
import CustomerModal from '../components/pos/CustomerModal';
import BarcodeScannerModal from '../components/pos/BarcodeScannerModal';
import VariantSelectorModal from '../components/pos/VariantSelectorModal';
import ConfirmModal from '../components/ui/ConfirmModal';
import { getProductBySku } from '../services/productsApi';
import { getCategories, toCategoryOptions } from '../services/categoriesApi';
import { isValidBarcode } from '../utils/barcodeValidator';
import { Edit2, ScanLine } from 'lucide-react';
import RoleGuard from '../navigation/RoleGuard';
import { useExchangeReturn } from '../context/ExchangeReturnContext';
import '../components/returns/salesReturns.css';

const PRODUCT_REF_CACHE_TTL_MS = 1200;
const productRefCache = new Map();

export function resolveProductRefDeduped(code, { resolve = getProductBySku, now = Date.now(), ttlMs = PRODUCT_REF_CACHE_TTL_MS } = {}) {
  const cached = productRefCache.get(code);
  if (cached && now - cached.createdAt < ttlMs) return cached.promise;

  const promise = resolve(code);
  productRefCache.set(code, { createdAt: now, promise });

  for (const [key, entry] of productRefCache) {
    if (key !== code && now - entry.createdAt >= ttlMs) productRefCache.delete(key);
  }

  return promise;
}

export function clearProductRefCache() {
  productRefCache.clear();
}

export default function PosPage(props) {
  return (
    <RoleGuard view="pos">
      <PosPageContent {...props} />
    </RoleGuard>
  );
}

function PosPageContent({
  onOpenCheckout,
  onOpenHold,
  isExternalModalOpen = false,
  onCloseExternalModal,
}) {
  const searchBarRef = useRef(null);
  const abortControllerRef = useRef(null);
  const resolveScannedProduct = useCallback((code) => resolveProductRefDeduped(code), []);
  const { syncBcvRate } = useExchangeRate();
  const [isConfirmClearOpen, setIsConfirmClearOpen] = useState(false);

  // 8.179-T3 (S4): categorías para filtrar las sugerencias de búsqueda. Carga no bloqueante:
  // si falla, el selector no se renderiza y el POS sigue operativo ("Todas" implícito).
  const [categories, setCategories] = useState([]);
  const [categoryId, setCategoryId] = useState('');

  const {
    currentSale,
    items,
    totalBsS,
    selectedItemId,
    setSelectedItemId,
    error,
  } = useCartState();
  const { pendingExchange, clearExchange } = useExchangeReturn() || {};

  const {
    addItem,
    updateQuantity,
    removeItem,
    updateCustomer,
    createNewSale,
    changePriceList,
  } = useCartActions();

  const {
    activeModal,
    isCustomerModalOpen,
    setIsCustomerModalOpen,
    isScannerOpen,
    setIsScannerOpen,
    variantParentProduct,
    setVariantParentProduct,
    handleCloseActiveModal,
  } = usePosModalFlow(isExternalModalOpen, onCloseExternalModal);

  usePosHotkeys({
    activeModal,
    onCloseActiveModal: handleCloseActiveModal,
    onEscapeBackground: () => {
      searchBarRef.current?.clear();
      setSelectedItemId(null);
    },
    onCheckout: () => {
      if (items.length > 0) onOpenCheckout();
    },
    onSearchFocus: () => {
      searchBarRef.current?.focus();
    },
    onChangeCustomer: () => {
      if (currentSale?.id) setIsCustomerModalOpen(true);
    },
    onHold: () => {
      if (items.length > 0) onOpenHold();
    },
    onSyncRate: async () => {
      try {
        await syncBcvRate();
      } catch (err) {
        console.error('[PosPage] Error al sincronizar tasa con F5:', err);
      }
    },
    onTogglePriceList: () => {
      const nextType = currentSale?.priceListType === 'Wholesale' ? 'Retail' : 'Wholesale';
      changePriceList(nextType);
    },
    onClearCart: () => {
      if (items.length > 0) {
        setIsConfirmClearOpen(true);
      }
    },
    onDeleteItem: () => {
      if (selectedItemId) removeItem(selectedItemId);
    },
    onIncreaseQuantity: () => {
      const targetId = selectedItemId || (items.length > 0 ? items[items.length - 1].id : null);
      if (targetId) {
        const item = items.find((i) => i.id === targetId);
        if (item) {
          const step = !item.isFractional ? 1 : (item.unitOfMeasure === 'Grs' || item.unitOfMeasure === 'Ml' ? 100 : item.unitOfMeasure === 'Lb' ? 0.25 : 0.100);
          const newQty = Math.round((item.quantity + step) * 1000) / 1000;
          updateQuantity(item.id, newQty);
        }
      }
    },
    onDecreaseQuantity: () => {
      const targetId = selectedItemId || (items.length > 0 ? items[items.length - 1].id : null);
      if (targetId) {
        const item = items.find((i) => i.id === targetId);
        if (item) {
          const step = !item.isFractional ? 1 : (item.unitOfMeasure === 'Grs' || item.unitOfMeasure === 'Ml' ? 100 : item.unitOfMeasure === 'Lb' ? 0.25 : 0.100);
          const newQty = Math.round((item.quantity - step) * 1000) / 1000;
          if (newQty >= step) {
            updateQuantity(item.id, newQty);
          }
        }
      }
    },
  });

  // Intercepción de navegación "Atrás" en móviles para cerrar modales y prevenir pérdida de carritos
  const {
    isConfirmExitOpen,
    handleCancelExit,
    handleConfirmExit,
  } = useMobileBackGuard({
    activeModal,
    onCloseModal: handleCloseActiveModal,
    hasItems: items.length > 0,
    enabled: true,
  });

  useEffect(() => {
    const controller = new AbortController();
    getCategories(controller.signal)
      .then((data) => {
        if (!controller.signal.aborted) setCategories(data);
      })
      .catch((err) => {
        if (err?.name !== 'AbortError') {
          console.error('[PosPage] Error cargando categorías para el filtro:', err);
        }
      });
    return () => controller.abort();
  }, []);

  const categoryOptions = toCategoryOptions(categories);

  const handleSelectProduct = (product) => {
    if (product?.isGroupHeader) {
      setVariantParentProduct(product);
    } else {
      addItem(product, 1);
    }
  };

  const handleSelectCustomer = async (customerId) => {
    try {
      await updateCustomer(customerId);
    } catch (err) {
      console.error('[PosPage] Error al seleccionar cliente:', err);
    } finally {
      setIsCustomerModalOpen(false);
    }
  };

  const handleScannedCode = async (code) => {
    if (!isValidBarcode(code)) {
      searchBarRef.current?.setQuery('');
      return;
    }

    abortControllerRef.current?.abort();
    const controller = new AbortController();
    abortControllerRef.current = controller;

    try {
      const product = await resolveScannedProduct(code);
      if (controller.signal.aborted) return;

      if (product?.id && !product.isCashAdvance) {
        if (product.isGroupHeader) {
          setVariantParentProduct(product);
        } else {
          await addItem(product, 1);
        }
      }
    } catch (err) {
      if (err?.name === 'AbortError' || controller.signal.aborted) {
        return;
      }
      console.error('[PosPage] Error resolviendo código escaneado:', err);
    } finally {
      if (!controller.signal.aborted) {
        searchBarRef.current?.setQuery('');
      }
    }
  };

  useScannerTrap(handleScannedCode);

return (
    <div className="pos-page">
      {pendingExchange && (
        <div className="sr-pos-exchange-banner">
          <div>
            <strong>Modo Cambio por Mercancía · Factura origen N° {String(pendingExchange.originalInvoiceNumber || pendingExchange.originalSaleId).padStart(6, '0')}</strong>
            <div style={{ fontSize: '12.5px', opacity: 0.9 }}>
              Crédito devuelto: Bs.S {Number(pendingExchange.availableCreditBsS || 0).toFixed(2)} · Carrito: Bs.S {Number(totalBsS || 0).toFixed(2)} ·{' '}
              {Number(totalBsS || 0) >= Number(pendingExchange.availableCreditBsS || 0)
                ? `Diferencia a pagar: Bs.S ${Math.max(0, Number(totalBsS || 0) - Number(pendingExchange.availableCreditBsS || 0)).toFixed(2)}`
                : `Saldo a Favor restante: Bs.S ${Math.max(0, Number(pendingExchange.availableCreditBsS || 0) - Number(totalBsS || 0)).toFixed(2)}`}
            </div>
          </div>
          <button type="button" className="btn btn-outline btn-sm" onClick={clearExchange}>
            Cancelar Cambio
          </button>
        </div>
      )}
      {error && (
        <div className="alert alert-danger mb-4">
          {error}
        </div>
      )}

      <div className="d-flex align-items-center justify-content-center gap-2 mb-3 px-1 flex-wrap text-center pos-customer-bar">
        <span className="pos-customer-label">
          Cliente:&nbsp;
        </span>
        <strong className="pos-customer-name">
          {currentSale?.customerName || 'Consumidor Final'}
        </strong>
        {currentSale?.customerCedula && (
          <span
            className="badge d-inline-flex align-items-center justify-content-center pos-cust-cedula-badge"
          >
            {currentSale.customerCedula}
          </span>
        )}
        <button
          type="button"
          className="btn btn-sm d-inline-flex align-items-center justify-content-center gap-1 ms-1 pos-customer-edit-btn"
          onClick={() => setIsCustomerModalOpen(true)}
          title="Cambiar cliente (F3)"
        >
          <Edit2 size={12} />
          <span>Cambiar (F3)</span>
        </button>
      </div>

      <div className="pos-search-bar mb-3 pos-search-row">
        <div className="pos-search-input-wrap">
          <SearchBar
            ref={searchBarRef}
            onSelectProduct={handleSelectProduct}
            categoryId={categoryId}
          />
        </div>
        {/* 8.179-T3 (S4): filtro de categoría de las sugerencias. El tope de ancho evita
            comprimir el buscador en pantallas angostas. */}
        {categoryOptions.length > 0 && (
          <select
            className="form-select pos-category-select"
            aria-label="Filtrar sugerencias por categoría"
            title="Filtrar sugerencias por categoría (incluye subcategorías)"
            value={categoryId}
            onChange={(e) => setCategoryId(e.target.value)}
          >
            <option value="">Todas</option>
            {categoryOptions.map((option) => (
              <option key={option.value} value={option.value} title={option.path}>
                {option.label}
              </option>
            ))}
          </select>
        )}
        <button
          type="button"
          aria-label="Escanear código de barras con la cámara"
          title="Escanear código de barras con la cámara"
          onClick={() => setIsScannerOpen(true)}
          className="pos-scanner-btn"
        >
          <ScanLine size={20} />
        </button>
      </div>

      <div className="pos-layout">
        <div className="pos-left-column">
          {items.length === 0 ? (
            <EmptyCart />
          ) : (
            <>
              {/* Tabla para Desktop */}
              <div className="desktop-only">
                <CartTable
                  items={items}
                  selectedItemId={selectedItemId}
                  onSelectItem={setSelectedItemId}
                  onUpdateQty={updateQuantity}
                  onRemoveItem={removeItem}
                />
              </div>
              {/* Lista en Tarjetas para Móvil */}
              <div className="mobile-only">
                <CartList
                  items={items}
                  selectedItemId={selectedItemId}
                  onSelectItem={setSelectedItemId}
                  onUpdateQty={updateQuantity}
                  onRemoveItem={removeItem}
                />
              </div>
            </>
          )}
        </div>

        <div className="pos-right-column">
          <SummaryPanel
            onCheckout={onOpenCheckout}
            onHold={onOpenHold}
            onOpenScanner={() => setIsScannerOpen(true)}
          />
        </div>
      </div>

      <CustomerModal
        isOpen={isCustomerModalOpen}
        onClose={() => setIsCustomerModalOpen(false)}
        onSelectCustomer={handleSelectCustomer}
      />

      <BarcodeScannerModal
        isOpen={isScannerOpen}
        onClose={() => setIsScannerOpen(false)}
        onCodeScanned={handleScannedCode}
        resolveProduct={resolveScannedProduct}
        currentSale={currentSale}
        onUpdateQuantity={updateQuantity}
      />

      <VariantSelectorModal
        isOpen={!!variantParentProduct}
        onClose={() => setVariantParentProduct(null)}
        parentProduct={variantParentProduct}
        onSelectVariant={(variant) => addItem(variant, 1)}
      />

      {/* Modal de confirmación personalizada al intentar salir con productos en el carrito */}
      <ConfirmModal
        isOpen={isConfirmExitOpen}
        onClose={handleCancelExit}
        onConfirm={handleConfirmExit}
        title="¿Abandonar venta actual?"
        message="Tiene productos agregados en el carrito de compras. Si abandona la página ahora, se perderá la venta en curso."
        cancelText="Continuar en POS"
        confirmText="Salir del Sistema"
        variant="warning"
      />

      {/* Modal de confirmación personalizada para limpiar carrito */}
      <ConfirmModal
        isOpen={isConfirmClearOpen}
        onClose={() => setIsConfirmClearOpen(false)}
        onConfirm={() => {
          setIsConfirmClearOpen(false);
          createNewSale();
        }}
        title="¿Limpiar carrito?"
        message="¿Desea limpiar el carrito de compras e iniciar una nueva venta? Esta acción no se puede deshacer."
        cancelText="Cancelar"
        confirmText="Limpiar Carrito"
        variant="warning"
      />
    </div>
  );
}
