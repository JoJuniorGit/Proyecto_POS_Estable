import React, { useState, useEffect, useRef, useCallback } from 'react';
import Modal from '../ui/Modal';
import useDebounce from '../../hooks/useDebounce';
import { getCustomers, createCustomer } from '../../services/customerApi';
import { holdSale } from '../../services/salesApi';
import { createIdempotentAttemptHolder } from '../../utils/idempotency.js';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { MONETARY_MODE_DUAL } from '../../utils/monetaryProfile';
import { Search, UserPlus, Clock, Loader2, RefreshCw, X } from 'lucide-react';
import './HoldSaleModal.css';

export default function HoldSaleModal({ isOpen, onClose, saleId, currentCustomer, saleTotalUSD, saleTotalBsS = 0, exchangeRate, onSuccess }) {
  // 8.211-T4b2b1 (S9): el hold normal opera en Dual; las etiquetas locales y la referencia
  // primaria salen del perfil. Este modal solo asigna cliente y guarda el pedido.
  const { mode, formatPrimary, formatSecondary } = useMonetaryProfile();
  const isDual = mode === MONETARY_MODE_DUAL;

  const [query, setQuery] = useState('');
  const debouncedQuery = useDebounce(query, 250);
  const [customers, setCustomers] = useState([]);
  const [loadingCustomers, setLoadingCustomers] = useState(false);
  const [selectedCustomer, setSelectedCustomer] = useState(null);
  const searchInputRef = useRef(null);
  const searchWrapRef = useRef(null);
  const customerAbortRef = useRef(null);
  const lastLoadedQueryRef = useRef(null);
  const [isDropdownOpen, setIsDropdownOpen] = useState(false);

  // New customer creation state
  const [isCreatingCustomer, setIsCreatingCustomer] = useState(false);
  const [newCustomer, setNewCustomer] = useState({ cedulaOrRif: '', name: '', phone: '' });

  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState(null);

  const holdKeyHolderRef = useRef(null);
  const submitLockRef = useRef(false);
  if (!holdKeyHolderRef.current) {
    holdKeyHolderRef.current = createIdempotentAttemptHolder();
  }
  const wasOpenRef = useRef(false);

  useEffect(() => {
    if (isOpen) {
      loadCustomers('');

      const nextCustomer = (currentCustomer && !currentCustomer.isDefault && currentCustomer.cedulaOrRif !== 'V-00000000')
        ? currentCustomer
        : null;
      setSelectedCustomer(prev => (prev?.id === nextCustomer?.id && prev?.cedulaOrRif === nextCustomer?.cedulaOrRif ? prev : nextCustomer));

      setError(null);
      setIsCreatingCustomer(false);
      setIsDropdownOpen(false);
      setQuery('');
    } else {
      setQuery('');
      customerAbortRef.current?.abort();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isOpen, currentCustomer?.id, currentCustomer?.cedulaOrRif, currentCustomer?.isDefault]);

  useEffect(() => {
    if (isOpen && !wasOpenRef.current) {
      holdKeyHolderRef.current.reset();
    }
    wasOpenRef.current = isOpen;
  }, [isOpen]);

  // Close the floating dropdown when clicking outside the search area
  useEffect(() => {
    if (!isOpen || selectedCustomer) return;
    function handleMousedown(e) {
      if (searchWrapRef.current && !searchWrapRef.current.contains(e.target)) {
        setIsDropdownOpen(false);
      }
    }
    document.addEventListener('mousedown', handleMousedown);
    return () => document.removeEventListener('mousedown', handleMousedown);
  }, [isOpen, selectedCustomer]);

  const loadCustomers = useCallback(async (q) => {
    customerAbortRef.current?.abort();
    const controller = new AbortController();
    customerAbortRef.current = controller;
    lastLoadedQueryRef.current = q;
    setLoadingCustomers(true);
    try {
      const data = await getCustomers(q, controller.signal);
      if (controller.signal.aborted) return;
      // Ocultar al Consumidor Final (V-00000000 / IsDefault)
      setCustomers((data || []).filter(c => !c.isDefault && c.cedulaOrRif !== 'V-00000000'));
    } catch (err) {
      if (err?.name !== 'AbortError') {
        console.error('[HoldSaleModal] Error al cargar clientes:', err);
      }
    } finally {
      if (!controller.signal.aborted) setLoadingCustomers(false);
    }
  }, []);

  useEffect(() => {
    if (!isOpen) return;
    if (lastLoadedQueryRef.current === debouncedQuery) return;
    loadCustomers(debouncedQuery);
  }, [isOpen, debouncedQuery, loadCustomers]);

  useEffect(() => () => customerAbortRef.current?.abort(), []);

  const handleSearchChange = (e) => {
    setQuery(e.target.value);
    setIsDropdownOpen(true);
  };

  const handleClearOrChangeCustomer = () => {
    setSelectedCustomer(null);
    setQuery('');
    loadCustomers('');
    setTimeout(() => {
      if (searchInputRef.current) { searchInputRef.current.focus(); setIsDropdownOpen(true); }
    }, 50);
  };

  const handleCreateCustomer = async (e) => {
    e.preventDefault();
    setError(null);
    try {
      const created = await createCustomer({
        cedulaOrRif: newCustomer.cedulaOrRif,
        name: newCustomer.name,
        phone: newCustomer.phone,
      });
      setSelectedCustomer(created);
      setIsCreatingCustomer(false);
      setIsDropdownOpen(false);
      setQuery(created.cedulaOrRif);
      loadCustomers(created.cedulaOrRif);
    } catch (err) {
      setError(err.message || 'Error al crear cliente');
    }
  };

  const handleCancel = () => {
    holdKeyHolderRef.current.reset();
    onClose?.();
  };

  const handleConfirmHold = async () => {
    if (submitLockRef.current) return;
    submitLockRef.current = true;
    try {
      if (!selectedCustomer) {
        setError('Debes seleccionar o crear un cliente registrado para poner en espera.');
        return;
      }

      if (selectedCustomer.isDefault || selectedCustomer.cedulaOrRif === 'V-00000000') {
        setError('No se permite guardar pedidos en espera a nombre del Consumidor Final.');
        return;
      }

      setSubmitting(true);
      setError(null);

      try {
        // Este modal no registra abonos: solo vincula el cliente y deja la venta en espera.
        const request = {
          customerId: selectedCustomer.id,
          exchangeRate: exchangeRate,
        };
        const idempotencyKey = holdKeyHolderRef.current.getKey(
          JSON.stringify({ kind: 'hold-sale', saleId, ...request })
        );

        await holdSale(saleId, request, 0, null, idempotencyKey);
        holdKeyHolderRef.current.reset();
        onSuccess();
      } catch (err) {
        setError(err.message || 'Error al guardar pedido en espera.');
      } finally {
        setSubmitting(false);
      }
    } finally {
      submitLockRef.current = false;
    }
  };

  return (
    <Modal isOpen={isOpen} onClose={handleCancel} title="Guardar Pedido en Espera" maxWidth="580px">
      <div className="hold-modal-pad">
        {error && <div className="alert alert-danger mb-3 text-center">{error}</div>}

        {/* Customer Selection */}
        <div className="mb-4">
          {selectedCustomer ? (
            <div className="border hold-card">
              <div className="d-flex flex-between flex-align-center mb-2">
                <span className="text-muted font-semibold hold-label-upper">
                  Cliente Asignado
                </span>
                <button
                  type="button"
                  onClick={handleClearOrChangeCustomer}
                  className="d-inline-flex flex-align-center hold-change-btn"
                >
                  <RefreshCw size={13} /> Cambiar Cliente
                </button>
              </div>

              <div className="font-bold text-primary hold-customer-name">
                {selectedCustomer.name}
              </div>
              <div className="text-muted hold-customer-meta">
                {selectedCustomer.cedulaOrRif} {selectedCustomer.phone ? `• ${selectedCustomer.phone}` : ''}
              </div>
            </div>
          ) : (
            <div>
              <label className="form-label font-bold mb-2 hold-form-label">
                Cliente (Requerido)
              </label>
              <div className="d-flex flex-row flex-align-center gap-2 mb-2 w-full">
                <div ref={searchWrapRef} className="hold-search-wrap">
                  <input
                    ref={searchInputRef}
                    type="text"
                    className="form-input text-center hold-search-input"
                    placeholder="Buscar por Nombre o Cédula/RIF..."
                    value={query}
                    onChange={handleSearchChange}
                    onFocus={() => setIsDropdownOpen(true)}
                  />
                  <Search size={16} className="hold-search-icon" />
                  {query && (
                    <button
                      type="button"
                      onClick={() => { setQuery(''); setIsDropdownOpen(true); loadCustomers(''); }}
                      className="hold-search-clear"
                    >
                      <X size={14} />
                    </button>
                  )}

                  {/* Floating results dropdown — overlays content instead of pushing it down */}
                  {isDropdownOpen && !isCreatingCustomer && (
                    <div
                      className="custom-scrollbar hold-dropdown"
                    >
                      {loadingCustomers ? (
                        <div className="d-flex flex-align-center justify-center text-muted p-3 gap-2">
                          <Loader2 className="animate-spin" size={16} /> Buscando clientes...
                        </div>
                      ) : customers.length === 0 ? (
                        <div className="text-muted p-3 text-center text-sm">
                          No se encontraron clientes registrados disponibles.
                        </div>
                      ) : (
                        (!query.trim() ? customers.slice(0, 3) : customers).map((c, idx) => {
                          const isItemChosen = selectedCustomer?.id === c.id;
                          return (
                            <div
                              key={c.id}
                              onClick={() => { setSelectedCustomer(c); setIsDropdownOpen(false); }}
                              className={`d-flex flex-between flex-align-center text-left hold-dropdown-item${isItemChosen ? ' hold-dropdown-item--selected' : ''}${idx < customers.length - 1 ? ' hold-dropdown-item--divider' : ''}`}
                            >
                              <div className="hold-item-main">
                                <strong
                                  className="text-primary text-truncate d-block hold-item-name"
                                  title={c.name}
                                >
                                  {c.name}
                                </strong>
                                <div className="text-muted hold-meta">
                                  {c.cedulaOrRif} {c.phone ? `• ${c.phone}` : ''}
                                </div>
                              </div>
                            </div>
                          );
                        })
                      )}
                    </div>
                  )}
                </div>
                <button
                  type="button"
                  onClick={() => { setIsCreatingCustomer(!isCreatingCustomer); setIsDropdownOpen(false); }}
                  className="d-inline-flex hold-create-btn"
                >
                  <UserPlus size={16} /> Crear Cliente
                </button>
              </div>

              {isCreatingCustomer && (
                <form
                  onSubmit={handleCreateCustomer}
                  className="border hold-new-customer-form"
                >
                  <div className="font-bold mb-2 text-center text-primary">Registrar Nuevo Cliente</div>
                  <div className="d-flex gap-2 mb-2">
                    <input type="text" className="form-input text-center hold-field" placeholder="Cédula/RIF" value={newCustomer.cedulaOrRif} onChange={e => setNewCustomer({...newCustomer, cedulaOrRif: e.target.value})} required />
                    <input type="text" className="form-input text-center hold-field" placeholder="Nombre completo" value={newCustomer.name} onChange={e => setNewCustomer({...newCustomer, name: e.target.value})} required />
                  </div>
                  <div className="d-flex gap-2 mb-2">
                    <input type="text" className="form-input text-center hold-field" placeholder="Teléfono (Opcional)" value={newCustomer.phone} onChange={e => setNewCustomer({...newCustomer, phone: e.target.value})} />
                  </div>
                  <button type="submit" className="btn btn-sm btn-primary">Guardar Cliente</button>
                </form>
              )}
            </div>
          )}
        </div>

        {/* Summary Box — moneda local destacada sobre la referencia primaria en Dual */}
        <div className="checkout-summary-box mb-4">
          <div className="checkout-summary-row hold-summary-row">
            <span>Total del Pedido:</span>
            <div className="text-right">
              <div className="font-bold text-nowrap color-primary hold-total-lg">
                {formatSecondary(saleTotalBsS > 0 ? saleTotalBsS : saleTotalUSD * exchangeRate)}
              </div>
              {isDual && (
                <div className="text-xs text-muted font-medium">
                  Ref: {formatPrimary(saleTotalBsS > 0 && exchangeRate > 0 ? Math.round((saleTotalBsS / exchangeRate) * 100) / 100 : saleTotalUSD)}
                </div>
              )}
            </div>
          </div>
        </div>

        {/* Footer Actions */}
        <div className="d-flex flex-row flex-align-center justify-center gap-3 w-full mt-4">
          <button
            type="button"
            className="btn btn-outline hold-footer-btn"
            onClick={handleCancel}
            disabled={submitting}
          >
            CANCELAR
          </button>
          <button
            type="button"
            onClick={handleConfirmHold}
            disabled={!selectedCustomer || submitting}
            className="hold-confirm-btn"
          >
            {submitting ? <Loader2 className="animate-spin" size={16} /> : <Clock size={16} />}
            <span>Guardar</span>
          </button>
        </div>
      </div>
    </Modal>
  );
}
