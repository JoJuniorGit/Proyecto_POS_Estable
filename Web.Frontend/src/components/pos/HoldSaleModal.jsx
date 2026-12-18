import React, { useState, useEffect, useRef, useCallback, useId } from 'react';
import Modal from '../ui/Modal';
import useDebounce from '../../hooks/useDebounce';
import { getCustomers, createCustomer } from '../../services/customerApi';
import { holdSale } from '../../services/salesApi';
import { createIdempotentAttemptHolder } from '../../utils/idempotency.js';
import { sanitizeCedulaRifInput, sanitizePhoneInput } from '../../utils/inputSanitizers';
import { normalizeCustomerAddress, validateCustomerContact } from '../../utils/customer';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { MONETARY_MODE_DUAL } from '../../utils/monetaryProfile';
import { roundUsd } from '../../utils/money';
import { Search, UserPlus, Clock, Loader2, RefreshCw, X, ChevronRight } from 'lucide-react';
import './HoldSaleModal.css';

export function getCustomerInitials(name) {
  const parts = String(name ?? '')
    .trim()
    .split(/\s+/)
    .filter(Boolean);
  if (parts.length === 0) return '?';
  return parts.slice(0, 2).map(part => part[0]).join('').toUpperCase();
}

/** Sin texto se muestran los recientes (3); con texto, todos los resultados del backend. */
export function getVisibleCustomers(customers, query) {
  const list = Array.isArray(customers) ? customers : [];
  return String(query ?? '').trim() ? list : list.slice(0, 3);
}

/** Traduce una tecla del buscador a una acción del desplegable (lógica pura, testeable). */
export function resolveSearchKeyAction(key, { isOpen, activeIndex, resultCount }) {
  if (key === 'Escape') return { type: isOpen ? 'close' : 'none' };
  if (!isOpen || resultCount <= 0) return { type: 'none' };

  if (key === 'ArrowDown') {
    return { type: 'move', index: activeIndex < resultCount - 1 ? activeIndex + 1 : 0 };
  }
  if (key === 'ArrowUp') {
    return { type: 'move', index: activeIndex > 0 ? activeIndex - 1 : resultCount - 1 };
  }
  if (key === 'Enter') {
    return { type: 'select', index: activeIndex >= 0 && activeIndex < resultCount ? activeIndex : 0 };
  }
  return { type: 'none' };
}

export function HoldSaleCustomerRow({ customer, active = false, onSelect, onHover, optionId }) {
  return (
    <button
      type="button"
      id={optionId}
      role="option"
      aria-selected={active}
      tabIndex={-1}
      className={`hold-customer-option${active ? ' is-active' : ''}`}
      onClick={onSelect}
      onMouseEnter={onHover}
      onMouseDown={(e) => e.preventDefault()}
    >
      <span className="hold-customer-avatar" aria-hidden="true">{getCustomerInitials(customer?.name)}</span>
      <span className="hold-customer-main">
        <span className="hold-customer-name">{customer?.name}</span>
        <span className="hold-customer-meta">
          <span className="hold-customer-doc">{customer?.cedulaOrRif}</span>
          {customer?.phone && <span className="hold-customer-phone">{customer.phone}</span>}
          {customer?.address && <span className="hold-customer-phone">{customer.address}</span>}
        </span>
      </span>
      <ChevronRight size={15} className="hold-customer-chevron" aria-hidden="true" />
    </button>
  );
}

export function HoldSaleCustomerEmpty({ query, onCreate }) {
  const trimmed = String(query ?? '').trim();
  return (
    <div className="hold-dropdown-empty">
      <p className="hold-empty-text">
        {trimmed
          ? <>No se encontraron clientes para «{trimmed}»</>
          : 'No hay clientes registrados disponibles.'}
      </p>
      <button type="button" className="hold-empty-create" onClick={onCreate}>
        <UserPlus size={14} aria-hidden="true" /> + Crear cliente nuevo
      </button>
    </div>
  );
}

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
  const [activeIndex, setActiveIndex] = useState(-1);
  const listboxId = useId();

  // New customer creation state
  const [isCreatingCustomer, setIsCreatingCustomer] = useState(false);
  const [newCustomer, setNewCustomer] = useState({ cedulaOrRif: '', name: '', phone: '', address: '' });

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
      setActiveIndex(-1);
      setQuery('');
    } else {
      setQuery('');
      setNewCustomer((prev) => ({ ...prev, address: '' }));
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
        setActiveIndex(-1);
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

  const visibleCustomers = getVisibleCustomers(customers, query);

  useEffect(() => {
    setActiveIndex(-1);
  }, [debouncedQuery, isDropdownOpen]);

  useEffect(() => {
    if (!isDropdownOpen || activeIndex < 0) return;
    document.getElementById(`${listboxId}-option-${activeIndex}`)?.scrollIntoView({ block: 'nearest' });
  }, [activeIndex, isDropdownOpen, listboxId]);

  const selectCustomer = (customer) => {
    if (!customer) return;
    setSelectedCustomer(customer);
    setIsDropdownOpen(false);
    setActiveIndex(-1);
    setQuery('');
  };

  const handleSearchChange = (e) => {
    setQuery(e.target.value);
    setActiveIndex(-1);
    // Volver al buscador descarta el formulario de alta: la búsqueda manda.
    setIsCreatingCustomer(false);
    setIsDropdownOpen(true);
  };

  const handleSearchKeyDown = (e) => {
    const action = resolveSearchKeyAction(e.key, {
      isOpen: isDropdownOpen && !isCreatingCustomer,
      activeIndex,
      resultCount: visibleCustomers.length,
    });

    if (action.type === 'move') {
      e.preventDefault();
      setActiveIndex(action.index);
      return;
    }
    if (action.type === 'select') {
      e.preventDefault();
      e.stopPropagation();
      selectCustomer(visibleCustomers[action.index]);
      return;
    }
    if (action.type === 'close') {
      e.preventDefault();
      e.stopPropagation();
      setIsDropdownOpen(false);
      setActiveIndex(-1);
    }
  };

  const handleClearSearch = () => {
    setQuery('');
    setActiveIndex(-1);
    setIsCreatingCustomer(false);
    setIsDropdownOpen(true);
    loadCustomers('');
    searchInputRef.current?.focus();
  };

  const handleClearOrChangeCustomer = () => {
    setSelectedCustomer(null);
    setQuery('');
    loadCustomers('');
    setTimeout(() => {
      if (searchInputRef.current) { searchInputRef.current.focus(); setIsDropdownOpen(true); }
    }, 50);
  };

  const openCreateCustomerForm = (prefill = '') => {
    setNewCustomer({ cedulaOrRif: '', name: String(prefill ?? '').trim(), phone: '', address: '' });
    setIsCreatingCustomer(true);
    setIsDropdownOpen(false);
    setActiveIndex(-1);
    setError(null);
  };

  const handleToggleCreateCustomer = () => {
    if (isCreatingCustomer) {
      setIsCreatingCustomer(false);
      return;
    }
    openCreateCustomerForm('');
  };

  const handleCreateCustomer = async (e) => {
    e.preventDefault();
    setError(null);
    const validationError = validateCustomerContact(newCustomer);
    if (validationError) {
      setError(validationError);
      return;
    }
    try {
      const created = await createCustomer({
        cedulaOrRif: newCustomer.cedulaOrRif,
        name: newCustomer.name,
        phone: newCustomer.phone,
        address: normalizeCustomerAddress(newCustomer.address),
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
    <Modal
      isOpen={isOpen}
      onClose={handleCancel}
      maxWidth="540px"
      hideHeader
      overflowVisible
      className="hold-modal"
      ariaLabel="Guardar Pedido en Espera"
    >
      <header className="hold-header">
        <div className="hold-header-main">
          <span className="hold-icon-badge" aria-hidden="true">
            <Clock size={18} />
          </span>
          <h2 className="hold-title">Guardar Pedido en Espera</h2>
        </div>
        <button
          type="button"
          className="modal-close-btn hold-close-btn"
          onClick={handleCancel}
          disabled={submitting}
          aria-label="Cerrar"
        >
          <X size={18} aria-hidden="true" />
        </button>
      </header>

      <div className="hold-body">
        {error && <div className="alert alert-danger hold-alert">{error}</div>}

        {/* Customer Selection */}
        <section className="hold-section">
          {selectedCustomer ? (
            <div className="hold-selected-card">
              <span className="hold-customer-avatar" aria-hidden="true">
                {getCustomerInitials(selectedCustomer.name)}
              </span>
              <div className="hold-selected-main">
                <span className="hold-selected-name">{selectedCustomer.name}</span>
                <div className="hold-selected-meta">
                  <span className="hold-customer-doc">{selectedCustomer.cedulaOrRif}</span>
                  {selectedCustomer.phone && (
                    <span className="hold-customer-phone">{selectedCustomer.phone}</span>
                  )}
                  {selectedCustomer.address && (
                    <span className="hold-customer-phone">{selectedCustomer.address}</span>
                  )}
                </div>
              </div>
              <button
                type="button"
                onClick={handleClearOrChangeCustomer}
                className="hold-change-btn"
                disabled={submitting}
              >
                <RefreshCw size={14} aria-hidden="true" /> Cambiar
              </button>
            </div>
          ) : (
            <div>
              <label className="hold-form-label" htmlFor="hold-customer-search">
                Cliente (Requerido)
              </label>

              <div className="hold-search-row" ref={searchWrapRef}>
                <div className="hold-search-field">
                  <Search size={16} className="hold-search-icon" aria-hidden="true" />
                  <input
                    ref={searchInputRef}
                    id="hold-customer-search"
                    type="text"
                    className="form-input hold-search-input"
                    placeholder="Buscar por Nombre o Cédula/RIF..."
                    maxLength={120}
                    value={query}
                    onChange={handleSearchChange}
                    onKeyDown={handleSearchKeyDown}
                    onFocus={() => {
                      setIsCreatingCustomer(false);
                      setIsDropdownOpen(true);
                      setActiveIndex(-1);
                    }}
                    role="combobox"
                    aria-expanded={isDropdownOpen}
                    aria-controls={listboxId}
                    aria-autocomplete="list"
                    aria-activedescendant={activeIndex >= 0 ? `${listboxId}-option-${activeIndex}` : undefined}
                    autoComplete="off"
                    spellCheck={false}
                    data-autofocus
                    disabled={submitting}
                  />
                  {query && (
                    <button
                      type="button"
                      onClick={handleClearSearch}
                      className="hold-search-clear"
                      aria-label="Limpiar búsqueda"
                      disabled={submitting}
                    >
                      <X size={14} aria-hidden="true" />
                    </button>
                  )}
                </div>

                <button
                  type="button"
                  onClick={handleToggleCreateCustomer}
                  className="hold-create-btn"
                  disabled={submitting}
                >
                  <UserPlus size={16} aria-hidden="true" /> Crear Cliente
                </button>

                {/* Floating results dropdown — overlays content instead of pushing it down */}
                {isDropdownOpen && !isCreatingCustomer && (
                  <div
                    className="custom-scrollbar hold-dropdown"
                    id={listboxId}
                    role="listbox"
                    aria-label="Resultados de clientes"
                  >
                    {loadingCustomers ? (
                      <div className="hold-dropdown-status">
                        <Loader2 className="animate-spin" size={16} aria-hidden="true" /> Buscando clientes...
                      </div>
                    ) : visibleCustomers.length === 0 ? (
                      <HoldSaleCustomerEmpty
                        query={query}
                        onCreate={() => openCreateCustomerForm(query)}
                      />
                    ) : (
                      <>
                        <div className="hold-dropdown-head">
                          {visibleCustomers.length} {visibleCustomers.length === 1 ? 'cliente encontrado' : 'clientes encontrados'}
                        </div>
                        {visibleCustomers.map((c, idx) => (
                          <HoldSaleCustomerRow
                            key={c.id}
                            customer={c}
                            active={activeIndex === idx}
                            optionId={`${listboxId}-option-${idx}`}
                            onSelect={() => selectCustomer(c)}
                            onHover={() => setActiveIndex(idx)}
                          />
                        ))}
                      </>
                    )}
                  </div>
                )}
              </div>

              {isCreatingCustomer && (
                <form
                  onSubmit={handleCreateCustomer}
                  className="hold-new-customer-form"
                >
                  <div className="hold-form-heading">Registrar Nuevo Cliente</div>
                  <div className="hold-field-row">
                    <input type="text" className="form-input hold-field" placeholder="Cédula/RIF" maxLength={20} value={newCustomer.cedulaOrRif} onChange={e => setNewCustomer({...newCustomer, cedulaOrRif: sanitizeCedulaRifInput(e.target.value)})} required />
                    <input type="text" className="form-input hold-field" placeholder="Nombre completo" maxLength={50} value={newCustomer.name} onChange={e => setNewCustomer({...newCustomer, name: e.target.value})} required />
                  </div>
                  <div className="hold-field-row">
                    <input type="text" className="form-input hold-field" placeholder="Teléfono (Opcional)" maxLength={20} value={newCustomer.phone} onChange={e => setNewCustomer({...newCustomer, phone: sanitizePhoneInput(e.target.value)})} />
                  </div>
                  <div className="hold-field-row">
                    <input type="text" className="form-input hold-field" placeholder="Dirección (opcional)" maxLength={300} value={newCustomer.address ?? ''} onChange={e => setNewCustomer({...newCustomer, address: e.target.value})} />
                  </div>
                  <button type="submit" className="btn btn-sm btn-primary hold-save-customer-btn">Guardar Cliente</button>
                </form>
              )}
            </div>
          )}
        </section>

        {/* Summary Box — moneda local destacada sobre la referencia primaria en Dual */}
        <section className="hold-total-card">
          <div className="hold-total-head">
            <span className="hold-total-label">TOTAL A GUARDAR</span>
            {isDual && (
              <span className="hold-total-ref">
                Ref: {formatPrimary(saleTotalBsS > 0 && exchangeRate > 0 ? roundUsd(saleTotalBsS / exchangeRate) : saleTotalUSD)}
              </span>
            )}
          </div>
          <div className="hold-total-amount">
            {formatSecondary(saleTotalBsS > 0 ? saleTotalBsS : saleTotalUSD * exchangeRate)}
          </div>
        </section>

        {/* Footer Actions */}
        <div className="hold-footer">
          <button
            type="button"
            className="btn btn-outline hold-footer-btn"
            onClick={handleCancel}
            disabled={submitting}
          >
            Cancelar
          </button>
          <button
            type="button"
            onClick={handleConfirmHold}
            disabled={!selectedCustomer || submitting}
            className="hold-confirm-btn"
          >
            {submitting ? <Loader2 className="animate-spin" size={16} /> : <Clock size={16} />}
            <span>Guardar Pedido</span>
          </button>
        </div>
      </div>
    </Modal>
  );
}
