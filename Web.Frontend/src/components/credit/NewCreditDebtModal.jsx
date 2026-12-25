import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import { createCreditDebt } from '../../services/creditApi';
import { getCustomers } from '../../services/customerApi';
import { getProductSuggestions } from '../../services/productsApi';
import useDebounce from '../../hooks/useDebounce';
import { useExchangeRate } from '../../context/ExchangeRateContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { AlertTriangle, Loader2, Plus, Search, Trash2, UserCheck } from 'lucide-react';
import './NewCreditDebtModal.css';

function parseAmount(text) {
  const normalized = String(text ?? '').replace(',', '.').trim();
  if (!normalized) return 0;
  const value = Number(normalized);
  return Number.isFinite(value) ? value : 0;
}

/**
 * 8.254 (S2): alta de deuda de crédito desde Cuentas por Cobrar web. Modos excluyentes:
 * productos del inventario (descuenta stock al registrar) o monto manual + concepto. Sin
 * factura ni historial de ventas; el servidor valida precios, cupo y elegibilidad.
 */
export default function NewCreditDebtModal({ isOpen, onClose, presetDebtor = null, onSuccess }) {
  const { exchangeRate } = useExchangeRate();
  const { formatPrimary, formatSecondary } = useMonetaryProfile();

  const [customer, setCustomer] = useState(null);
  const [customerQuery, setCustomerQuery] = useState('');
  const [customerResults, setCustomerResults] = useState([]);
  const [isLoadingCustomers, setIsLoadingCustomers] = useState(false);
  const [isProductMode, setIsProductMode] = useState(true);
  const [productQuery, setProductQuery] = useState('');
  const [productResults, setProductResults] = useState([]);
  const [isLoadingProducts, setIsLoadingProducts] = useState(false);
  const [products, setProducts] = useState([]);
  const [concept, setConcept] = useState('');
  const [amountText, setAmountText] = useState('');
  const [isAmountBsS, setIsAmountBsS] = useState(false);
  const [error, setError] = useState(null);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const idempotencyKeyRef = useRef(null);
  const productSearchRef = useRef(0);

  const debouncedCustomerQuery = useDebounce(customerQuery, 250);
  const debouncedProductQuery = useDebounce(productQuery, 250);

  useEffect(() => {
    if (!isOpen) return;
    setError(null);
    setIsProductMode(true);
    setProductQuery('');
    setProductResults([]);
    setProducts([]);
    setConcept('');
    setAmountText('');
    setIsAmountBsS(false);
    setCustomerQuery('');
    idempotencyKeyRef.current = null;
    if (presetDebtor?.customerId) {
      setCustomer({
        id: presetDebtor.customerId,
        name: presetDebtor.customerName,
        cedulaOrRif: presetDebtor.customerCedulaOrRif,
      });
    } else {
      setCustomer(null);
    }
  }, [isOpen, presetDebtor]);

  useEffect(() => {
    if (!isOpen) return undefined;
    const controller = new AbortController();
    setIsLoadingCustomers(true);
    getCustomers(debouncedCustomerQuery, controller.signal)
      .then((data) => {
        if (controller.signal.aborted) return;
        setCustomerResults(Array.isArray(data) ? data : []);
      })
      .catch((err) => {
        if (err?.name === 'AbortError') return;
        setCustomerResults([]);
      })
      .finally(() => {
        if (!controller.signal.aborted) setIsLoadingCustomers(false);
      });
    return () => controller.abort();
  }, [isOpen, debouncedCustomerQuery]);

  useEffect(() => {
    if (!isOpen || !isProductMode) return undefined;
    const query = debouncedProductQuery.trim();
    if (!query) {
      setProductResults([]);
      return undefined;
    }
    const controller = new AbortController();
    setIsLoadingProducts(true);
    const requestId = ++productSearchRef.current;
    getProductSuggestions(query, controller.signal)
      .then((rows) => {
        if (controller.signal.aborted || requestId !== productSearchRef.current) return;
        setProductResults(Array.isArray(rows) ? rows : []);
      })
      .catch((err) => {
        if (err?.name === 'AbortError') return;
        setProductResults([]);
      })
      .finally(() => {
        if (!controller.signal.aborted && requestId === productSearchRef.current) {
          setIsLoadingProducts(false);
        }
      });
    return () => controller.abort();
  }, [isOpen, isProductMode, debouncedProductQuery]);

  const parsedAmount = useMemo(() => parseAmount(amountText), [amountText]);

  const conversionDisplay = useMemo(() => {
    if (isProductMode || parsedAmount <= 0 || exchangeRate <= 0) return null;
    return isAmountBsS
      ? `Equivale a ${formatPrimary(parsedAmount / exchangeRate)}`
      : `Equivale a ${formatSecondary(parsedAmount * exchangeRate)}`;
  }, [isProductMode, parsedAmount, exchangeRate, isAmountBsS, formatPrimary, formatSecondary]);

  const addProduct = (product) => {
    if (!product?.id) return;
    setProducts((prev) => {
      const existing = prev.find((row) => row.productId === product.id);
      if (existing) {
        return prev.map((row) => row.productId === product.id
          ? { ...row, quantity: Number(row.quantity || 1) + 1 }
          : row);
      }
      return [...prev, { productId: product.id, name: product.name || `Producto #${product.id}`, sku: product.sku || '', quantity: 1 }];
    });
    setProductQuery('');
    setProductResults([]);
    setError(null);
  };

  const updateProductQty = (productId, raw) => {
    const value = parseAmount(raw);
    setProducts((prev) => prev.map((row) => row.productId === productId
      ? { ...row, quantity: value }
      : row));
  };

  const removeProduct = (productId) => {
    setProducts((prev) => prev.filter((row) => row.productId !== productId));
  };

  const toggleCurrency = () => {
    if (exchangeRate > 0 && parsedAmount > 0) {
      const converted = isAmountBsS ? parsedAmount / exchangeRate : parsedAmount * exchangeRate;
      setAmountText(String(Math.round(converted * 100) / 100));
    }
    setIsAmountBsS((prev) => !prev);
  };

  const validate = useCallback(() => {
    const typedName = customerQuery.trim();
    if (!customer?.id && typedName.length < 2) {
      return 'Escriba el nombre del deudor o seleccione uno existente.';
    }
    if (exchangeRate <= 0) return 'No hay una tasa de cambio vigente. Actualícela antes de registrar la deuda.';
    if (isProductMode) {
      if (products.length === 0) return 'Agregue al menos un producto a la deuda.';
      if (products.some((row) => Number(row.quantity) <= 0)) return 'La cantidad de cada producto debe ser mayor a cero.';
    } else {
      if (!concept.trim()) return 'El concepto es obligatorio para una deuda de monto manual.';
      if (parsedAmount <= 0) return 'Ingrese un monto de deuda mayor a cero.';
    }
    return null;
  }, [customer, customerQuery, exchangeRate, isProductMode, products, concept, parsedAmount]);

  const handleSubmit = useCallback(async () => {
    if (isSubmitting) return;
    const validationError = validate();
    if (validationError) {
      setError(validationError);
      return;
    }

    const payload = {
      customerId: customer?.id ?? 0,
      newCustomerName: customer ? null : customerQuery.trim(),
      exchangeRate,
      concept: concept.trim() || null,
    };
    if (isProductMode) {
      payload.items = products.map((row) => ({ productId: row.productId, quantity: Number(row.quantity) }));
    } else if (isAmountBsS) {
      payload.amountBsS = parsedAmount;
    } else {
      payload.amountUSD = parsedAmount;
    }

    setIsSubmitting(true);
    setError(null);
    try {
      // La misma clave se conserva mientras el reintento sea del mismo intento logico.
      if (!idempotencyKeyRef.current) {
        idempotencyKeyRef.current = (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function')
          ? crypto.randomUUID()
          : `debt-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
      }
      const result = await createCreditDebt({ ...payload, idempotencyKey: idempotencyKeyRef.current });
      idempotencyKeyRef.current = null;
      onSuccess?.(result);
      onClose?.(true);
    } catch (err) {
      setError(err?.message || 'No se pudo registrar la deuda.');
    } finally {
      setIsSubmitting(false);
    }
  }, [isSubmitting, validate, customer, customerQuery, exchangeRate, concept, isProductMode, products, isAmountBsS, parsedAmount, onSuccess, onClose]);

  return (
    <Modal isOpen={isOpen} onClose={() => !isSubmitting && onClose?.(false)} title="Nueva deuda de crédito" maxWidth="640px">
      <div className="new-debt-modal">
        <p className="text-xs text-muted mb-3">
          Sin factura ni historial de ventas hasta su cobro. Si el nombre no existe, se crea un deudor nuevo y las deudas del mismo deudor se acumulan.
        </p>

        {/* Cliente */}
        <div className="new-debt-customer">
          {customer ? (
            <>
              <div className="new-debt-customer-info">
                <UserCheck size={16} aria-hidden="true" />
                <span><strong>{customer.name}</strong>{customer.cedulaOrRif ? ` · ${customer.cedulaOrRif}` : ''}</span>
              </div>
              <button type="button" className="btn btn-outline btn-sm" onClick={() => setCustomer(null)} disabled={isSubmitting}>
                Cambiar
              </button>
            </>
          ) : (
            <>
              <div className="new-debt-customer-search">
                <Search size={15} aria-hidden="true" />
                <input
                  type="text"
                  className="form-control"
                  placeholder="Escriba el nombre del deudor o cédula/RIF..."
                  value={customerQuery}
                  onChange={(e) => { setCustomerQuery(e.target.value); setError(null); }}
                  disabled={isSubmitting}
                  aria-label="Nombre del deudor"
                />
              </div>
              {!isLoadingCustomers && customerQuery.trim().length >= 2 && (
                <span className="text-xs text-muted">
                  {customerResults.length > 0
                    ? 'Seleccione un deudor existente o continúe para crear uno nuevo con ese nombre.'
                    : `No existe un deudor con ese nombre: se creará uno nuevo ("${customerQuery.trim()}").`}
                </span>
              )}
              {isLoadingCustomers && <span className="text-xs text-muted">Buscando deudores...</span>}
              {!isLoadingCustomers && customerResults.length > 0 && (
                <div className="new-debt-results" role="listbox" aria-label="Clientes">
                  {customerResults.map((item) => (
                    <button
                      key={item.id}
                      type="button"
                      className="new-debt-result"
                      onClick={() => { setCustomer(item); setCustomerQuery(''); setError(null); }}
                    >
                      <strong>{item.name}</strong>
                      <span className="text-xs text-muted">{item.cedulaOrRif || '—'}</span>
                    </button>
                  ))}
                </div>
              )}
            </>
          )}
        </div>

        {/* Modo */}
        <div className="new-debt-mode-toggle" role="group" aria-label="Modalidad de la deuda">
          <button
            type="button"
            className={`btn ${isProductMode ? 'btn-primary' : 'btn-outline'}`}
            aria-pressed={isProductMode}
            onClick={() => { setIsProductMode(true); setError(null); }}
            disabled={isSubmitting}
          >
            Productos del inventario
          </button>
          <button
            type="button"
            className={`btn ${!isProductMode ? 'btn-primary' : 'btn-outline'}`}
            aria-pressed={!isProductMode}
            onClick={() => { setIsProductMode(false); setError(null); }}
            disabled={isSubmitting}
          >
            Monto manual
          </button>
        </div>

        {isProductMode ? (
          <div className="new-debt-products">
            <div className="new-debt-customer-search">
              <Search size={15} aria-hidden="true" />
              <input
                type="text"
                className="form-control"
                placeholder="Buscar producto por nombre o SKU..."
                value={productQuery}
                onChange={(e) => setProductQuery(e.target.value)}
                disabled={isSubmitting}
                aria-label="Buscar producto"
              />
            </div>
            {isLoadingProducts && <span className="text-xs text-muted">Buscando productos...</span>}
            {productResults.length > 0 && (
              <div className="new-debt-results" role="listbox" aria-label="Productos">
                {productResults.map((product) => (
                  <button
                    key={product.id}
                    type="button"
                    className="new-debt-result"
                    onClick={() => addProduct(product)}
                  >
                    <strong>{product.name}</strong>
                    <span className="text-xs text-muted">{product.sku || '—'}</span>
                  </button>
                ))}
              </div>
            )}
            {products.length > 0 && (
              <div className="new-debt-product-list">
                {products.map((row) => (
                  <div key={row.productId} className="new-debt-product-row">
                    <span className="new-debt-product-name">
                      {row.name} <span className="text-xs text-muted">{row.sku}</span>
                    </span>
                    <input
                      type="number"
                      min="0.001"
                      step="1"
                      className="form-control new-debt-qty"
                      value={row.quantity}
                      onChange={(e) => updateProductQty(row.productId, e.target.value)}
                      disabled={isSubmitting}
                      aria-label={`Cantidad de ${row.name}`}
                    />
                    <button
                      type="button"
                      className="new-debt-remove"
                      onClick={() => removeProduct(row.productId)}
                      disabled={isSubmitting}
                      aria-label={`Quitar ${row.name}`}
                    >
                      <Trash2 size={15} />
                    </button>
                  </div>
                ))}
              </div>
            )}
            <p className="text-xs text-muted">
              {products.length === 0 ? 'Agregue productos a la deuda.' : `${products.length} producto(s) seleccionado(s).`}
            </p>
          </div>
        ) : (
          <div className="new-debt-manual">
            <div className="form-group">
              <label htmlFor="new-debt-amount">Monto de la deuda</label>
              <div className="new-debt-amount-row">
                <input
                  id="new-debt-amount"
                  type="number"
                  min="0.01"
                  step="0.01"
                  className="form-control"
                  value={amountText}
                  onChange={(e) => { setAmountText(e.target.value); setError(null); }}
                  disabled={isSubmitting}
                />
                <button
                  type="button"
                  className="btn btn-outline"
                  onClick={toggleCurrency}
                  disabled={isSubmitting}
                  title="Cambiar moneda del monto"
                >
                  {isAmountBsS ? 'Bs.S' : 'USD'}
                </button>
              </div>
              {conversionDisplay && <small className="text-muted">{conversionDisplay}</small>}
            </div>
          </div>
        )}

        <div className="form-group">
          <label htmlFor="new-debt-concept">Concepto</label>
          <input
            id="new-debt-concept"
            type="text"
            className="form-control"
            maxLength={200}
            placeholder="Obligatorio en monto manual; opcional con productos"
            value={concept}
            onChange={(e) => { setConcept(e.target.value); setError(null); }}
            disabled={isSubmitting}
          />
        </div>

        {error && (
          <div className="alert alert-danger mb-3 chk-alert-note" role="alert">
            <AlertTriangle size={16} /> {error}
          </div>
        )}

        <div className="new-debt-actions">
          <button type="button" className="btn btn-outline" onClick={() => onClose?.(false)} disabled={isSubmitting}>
            Cancelar
          </button>
          <button type="button" className="btn btn-primary" onClick={handleSubmit} disabled={isSubmitting}>
            {isSubmitting ? <Loader2 size={16} className="animate-spin" /> : <Plus size={16} />} Registrar deuda
          </button>
        </div>
      </div>
    </Modal>
  );
}
