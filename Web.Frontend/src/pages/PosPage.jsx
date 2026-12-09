import { useRef, useState, useCallback, useEffect } from 'react';
import { useCartState, useCartActions } from '../context/CartContext';
import { useExchangeRate } from '../context/ExchangeRateContext';
import { usePosHotkeys } from '../hooks/usePosHotkeys';
import './PosPage.css';
import { useScannerTrap } from '../hooks/useScannerTrap';
import { usePosModalFlow, resolveIsAnyModalOpen } from '../hooks/usePosModalFlow';
import { useMobileBackGuard } from '../hooks/useMobileBackGuard';
import SearchBar from '../components/pos/SearchBar';
import EmptyCart from '../components/pos/EmptyCart';
import CartTable from '../components/pos/CartTable';
import CartList from '../components/pos/CartList';
import SummaryPanel from '../components/pos/SummaryPanel';
import CustomerModal from '../components/pos/CustomerModal';
import BarcodeScannerModal from '../components/pos/BarcodeScannerModal';
import VariantSelectorModal from '../components/pos/VariantSelectorModal';
import ManualPriceModal from '../components/pos/ManualPriceModal';
import ConfirmModal from '../components/ui/ConfirmModal';
import { getProductBySku } from '../services/productsApi';
import { getCategories, toCategoryOptions } from '../services/categoriesApi';
import { isValidBarcode } from '../utils/barcodeValidator';
import { Edit2, ScanLine, Trash2 } from 'lucide-react';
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

export async function togglePriceListSafely({ currentSale, changePriceList, setError } = {}) {
  const nextType = currentSale?.priceListType === 'Wholesale' ? 'Retail' : 'Wholesale';
  try {
    return await changePriceList?.(nextType);
  } catch (err) {
    console.error('[PosPage] Error al cambiar lista de precios con F7:', err);
    setError?.(err?.message || 'No se pudo cambiar la lista de precios.');
    return null;
  }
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
  const { exchangeRate, syncBcvRate } = useExchangeRate();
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
    setError,
  } = useCartState();
  const { pendingExchange, clearExchange } = useExchangeReturn() || {};

  const {
    addItem,
    applySaleUpdate,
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
    isManualPriceOpen,
    setIsManualPriceOpen,
    handleCloseActiveModal,
  } = usePosModalFlow(isExternalModalOpen, onCloseExternalModal);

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

  // LOTE 22C (S6): una sola compuerta para atajos y pistola; incluye checkout/confirmaciones.
  const isAnyModalOpen = resolveIsAnyModalOpen({
    activeModal,
    isConfirmClearOpen,
    isConfirmExitOpen,
  });

  usePosHotkeys({
    activeModal,
    isAnyModalOpen,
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
    onManualPrice: () => {
      setIsManualPriceOpen(true);
    },
    onTogglePriceList: () => togglePriceListSafely({ currentSale, changePriceList, setError }),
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

  useScannerTrap(handleScannedCode, undefined, { enabled: !isAnyModalOpen });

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

      <div className="pos-customer-bar mb-3 px-1">
        <span className="pos-customer-label">Cliente:</span>
        <strong className="pos-customer-name">
          {currentSale?.customerName || 'Consumidor Final'}
        </strong>
        {currentSale?.customerCedula && (
          <span className="pos-cust-cedula-badge">
            {currentSale.customerCedula}
          </span>
        )}
        <button
          type="button"
          className="pos-customer-edit-btn"
          onClick={() => setIsCustomerModalOpen(true)}
          title="Cambiar cliente (F3)"
        >
          <Edit2 size={12} aria-hidden="true" />
          <span>Cambiar (F3)</span>
        </button>
      </div>

      <div className="pos-layout">
        <div className="pos-left-column">
          <div className="pos-search-row" data-testid="pos-left-toolbar">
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
              aria-label="Escanear código de barras"
              title="Escanear código de barras"
              onClick={() => setIsScannerOpen(true)}
              className="pos-scanner-btn"
              data-testid="pos-scanner-btn"
            >
              <ScanLine size={19} aria-hidden="true" />
            </button>
          </div>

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
          <div className="pos-right-toolbar" data-testid="pos-right-toolbar">
            <button
              type="button"
              className="pos-manual-price-btn"
              data-testid="pos-manual-price-btn"
              title="Precio manual (F6)"
              aria-label="Precio manual (F6)"
              onClick={() => setIsManualPriceOpen(true)}
            >
              <svg
                width="20"
                height="20"
                viewBox="0 0 24 24"
                fill="none"
                stroke="currentColor"
                strokeWidth="1.85"
                strokeLinecap="round"
                strokeLinejoin="round"
                aria-hidden="true"
                focusable="false"
              >
                <path d="M12.6 2.6A2 2 0 0 0 11.2 2H4a2 2 0 0 0-2 2v7.2a2 2 0 0 0 .6 1.4l8.7 8.7a2.4 2.4 0 0 0 3.4 0l6.6-6.6a2.4 2.4 0 0 0 0-3.4z" />
                <circle cx="7.5" cy="7.5" r="1" />
                <path d="M15.1 20.9l-2.7.7.7-2.7 4.3-4.3 2 2-4.3 4.3z" />
                <path d="m17.4 16.6 2 2" />
              </svg>
            </button>
            <button
              type="button"
              className="pos-delete-item-btn"
              data-testid="pos-delete-item-btn"
              title="Eliminar producto seleccionado"
              disabled={!selectedItemId}
              onClick={() => {
                if (selectedItemId) removeItem(selectedItemId);
              }}
            >
              <Trash2 size={15} aria-hidden="true" />
              <span>Eliminar</span>
            </button>
          </div>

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

      <ManualPriceModal
        isOpen={isManualPriceOpen}
        onClose={() => setIsManualPriceOpen(false)}
        currentSale={currentSale}
        ensureSale={createNewSale}
        exchangeRate={exchangeRate}
        onSaleUpdated={applySaleUpdate}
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
