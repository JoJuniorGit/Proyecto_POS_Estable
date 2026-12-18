import { forwardRef, useCallback, useEffect, useImperativeHandle, useRef, useState } from 'react';
import { User, Search, UserPlus, X, ChevronDown, ChevronUp, Loader2, Check } from 'lucide-react';
import { getCustomers, createCustomer } from '../../services/customerApi';
import useDebounce from '../../hooks/useDebounce';
import { isDefaultCustomer, normalizeCustomerAddress, validateCustomerContact } from '../../utils/customer';
import { sanitizeCedulaRifInput, sanitizePhoneInput } from '../../utils/inputSanitizers';
import './CustomerSelectorCard.css';

const CustomerSelectorCard = forwardRef(function CustomerSelectorCard({
  currentCustomer,
  isPendingPickup = false,
  forceExpand = false,
  onSelectCustomer,
  disabled = false,
  readOnly = false,
  compact = false
}, ref) {
  const [isExpanded, setIsExpanded] = useState(false);
  const [query, setQuery] = useState('');
  const debouncedQuery = useDebounce(query, 300);
  const [customers, setCustomers] = useState([]);
  const [loadingCustomers, setLoadingCustomers] = useState(false);
  const [isDropdownOpen, setIsDropdownOpen] = useState(false);

  // Form para crear cliente nuevo
  const [isCreatingCustomer, setIsCreatingCustomer] = useState(false);
  const [newCustomer, setNewCustomer] = useState({ cedulaOrRif: '', name: '', phone: '', address: '' });

  const [saving, setSaving] = useState(false);
  const [error, setError] = useState(null);

  const searchInputRef = useRef(null);
  const containerRef = useRef(null);
  const blurTimeoutRef = useRef(null);

  const isDefaultCust = isDefaultCustomer(currentCustomer);

  // Cancelar y guardar/plegar automáticamente la lista de clientes
  const handleCancelAndCollapse = () => {
    setIsDropdownOpen(false);
    setIsExpanded(false);
    setIsCreatingCustomer(false);
    setQuery('');
    setError(null);
    setNewCustomer((prev) => ({ ...prev, address: '' }));
  };

  const loadCustomers = useCallback(async (q) => {
    setLoadingCustomers(true);
    try {
      const data = await getCustomers(q);
      setCustomers((data || []).filter((c) => !isDefaultCustomer(c)));
    } catch (err) {
      console.error('[CustomerSelectorCard] Error al buscar clientes:', err);
    } finally {
      setLoadingCustomers(false);
    }
  }, []);

  // Auto-expandir cuando se marca Mercancía en Custodia y el cliente es Consumidor Final
  useEffect(() => {
    if (!readOnly && (forceExpand || (isPendingPickup && isDefaultCust))) {
      setIsExpanded(true);
      setIsDropdownOpen(true);
      loadCustomers('');
      setTimeout(() => {
        if (searchInputRef.current) searchInputRef.current.focus();
      }, 80);
    }
  }, [forceExpand, isPendingPickup, isDefaultCust, readOnly, loadCustomers]);

  // Manejar tecla Escape para cerrar dropdown y cancelar cambio
  useEffect(() => {
    function handleKeyDown(e) {
      if (e.key === 'Escape' && isExpanded) {
        handleCancelAndCollapse();
      }
    }
    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [isExpanded]);

  // Cerrar y cancelar al hacer clic o tap fuera del contenedor
  useEffect(() => {
    function handleClickOutside(event) {
      if (containerRef.current && !containerRef.current.contains(event.target)) {
        if (isExpanded && !saving) {
          handleCancelAndCollapse();
        }
      }
    }

    document.addEventListener('mousedown', handleClickOutside);
    document.addEventListener('touchstart', handleClickOutside);
    return () => {
      document.removeEventListener('mousedown', handleClickOutside);
      document.removeEventListener('touchstart', handleClickOutside);
    };
  }, [isExpanded, saving]);

  // Limpiar timer de blur al desmontar
  useEffect(() => {
    return () => {
      if (blurTimeoutRef.current) clearTimeout(blurTimeoutRef.current);
    };
  }, []);

  useEffect(() => {
    if (isExpanded) {
      loadCustomers(debouncedQuery);
    }
  }, [debouncedQuery, isExpanded, loadCustomers]);

  // El card de crédito del checkout reutiliza esta ficha para "Cambiar cliente" sin duplicar
  // el selector: abre la búsqueda y lleva el foco al campo de texto.
  useImperativeHandle(ref, () => ({
    openPicker: () => {
      if (disabled || readOnly) return;
      setIsExpanded(true);
      setIsDropdownOpen(true);
      setIsCreatingCustomer(false);
      setError(null);
      loadCustomers(query);
      setTimeout(() => searchInputRef.current?.focus(), 80);
    }
  }), [disabled, readOnly, query, loadCustomers]);

  const handleToggleExpand = () => {
    if (disabled || readOnly) return;
    const nextState = !isExpanded;
    setIsExpanded(nextState);
    setError(null);
    if (nextState) {
      setIsDropdownOpen(true);
      loadCustomers(query);
      setTimeout(() => {
        if (searchInputRef.current) searchInputRef.current.focus();
      }, 80);
    } else {
      setIsDropdownOpen(false);
      setIsCreatingCustomer(false);
    }
  };

  const handleSearchChange = (e) => {
    const val = e.target.value;
    setQuery(val);
    setIsDropdownOpen(true);
  };

  const handleInputFocus = () => {
    if (blurTimeoutRef.current) {
      clearTimeout(blurTimeoutRef.current);
    }
    setIsDropdownOpen(true);
  };

  const handleInputBlur = (e) => {
    const nextTarget = e.relatedTarget;
    // Si el foco se movió a otro elemento dentro del contenedor (ej. scrollbar o botón crear)
    if (containerRef.current && nextTarget && containerRef.current.contains(nextTarget)) {
      return;
    }

    // Al perder el foco del buscador, guardar/ocultar automáticamente la lista y cancelar el cambio de clientes
    blurTimeoutRef.current = setTimeout(() => {
      if (containerRef.current && containerRef.current.contains(document.activeElement)) {
        return;
      }
      handleCancelAndCollapse();
    }, 180);
  };

  const handleChooseCustomer = async (cust) => {
    if (!onSelectCustomer || disabled) return;
    setSaving(true);
    setError(null);
    try {
      await onSelectCustomer(cust);
      setIsExpanded(false);
      setIsDropdownOpen(false);
      setIsCreatingCustomer(false);
      setQuery('');
    } catch (err) {
      console.error('[CustomerSelectorCard] Error al seleccionar cliente:', err);
      setError(err.message || 'Error al asignar el cliente a la venta');
    } finally {
      setSaving(false);
    }
  };

  const handleCreateCustomerSubmit = async (e) => {
    e.preventDefault();
    const validationError = validateCustomerContact(newCustomer);
    if (validationError) {
      setError(validationError);
      return;
    }
    setSaving(true);
    setError(null);
    try {
      const created = await createCustomer({
        cedulaOrRif: newCustomer.cedulaOrRif.trim(),
        name: newCustomer.name.trim(),
        phone: newCustomer.phone.trim() || undefined,
        address: normalizeCustomerAddress(newCustomer.address)
      });
      await onSelectCustomer(created);
      setIsCreatingCustomer(false);
      setIsExpanded(false);
      setIsDropdownOpen(false);
      setNewCustomer({ cedulaOrRif: '', name: '', phone: '', address: '' });
      setQuery('');
    } catch (err) {
      console.error('[CustomerSelectorCard] Error al crear cliente:', err);
      setError(err.message || 'Error al registrar nuevo cliente.');
    } finally {
      setSaving(false);
    }
  };

  const isWarningHighlight = isPendingPickup && isDefaultCust;

  const chipName = isDefaultCust
    ? 'Consumidor Final'
    : (currentCustomer?.name || currentCustomer?.customerName || '');
  const chipCedula = isDefaultCust
    ? 'V-00000000'
    : (currentCustomer?.cedulaOrRif || currentCustomer?.customerCedula || '');
  const chipAddress = !isDefaultCust ? currentCustomer?.address : null;
  const chipText = `${chipCedula ? `${chipName} · ${chipCedula}` : chipName}${chipAddress ? ` · ${chipAddress}` : ''}`;

  return (
    <div
      ref={containerRef}
      className={`csc-card${compact ? ' csc-card--compact' : ''}`}
      style={compact ? undefined : {
        border: isWarningHighlight ? '1px solid var(--warning)' : '1px solid var(--border)',
        backgroundColor: isWarningHighlight ? 'var(--warning-light)' : 'var(--bg-surface)'
      }}
    >
      {compact ? (
        <div className={`csc-chip${isWarningHighlight ? ' csc-chip--warn' : ''}`}>
          <User size={14} className="flex-shrink-0" aria-hidden="true" />
          <span className="csc-chip-text" title={chipText}>{chipText}</span>
          {!readOnly && (
            <button
              type="button"
              disabled={disabled || saving}
              onClick={handleToggleExpand}
              className="csc-chip-btn"
              aria-expanded={isExpanded}
            >
              {saving ? <Loader2 className="animate-spin" size={12} /> : isExpanded ? 'Cerrar' : (isDefaultCust ? 'Asignar' : 'Cambiar')}
            </button>
          )}
        </div>
      ) : (
      <div className="flex-align-center justify-between gap-2">
        <div className="flex-align-center gap-2 csc-fill">
          <div
            className="flex-center flex-shrink-0 csc-avatar"
            style={{
              backgroundColor: isDefaultCust ? 'var(--bg-hover)' : 'var(--accent-primary-light)',
              color: isDefaultCust ? 'var(--text-muted)' : 'var(--accent-primary)'
            }}
          >
            <User size={18} />
          </div>
          <div className="csc-fill">
            <div className="text-xs text-muted font-medium">Cliente Asignado:</div>
            <div
              className="font-bold text-sm text-primary text-truncate csc-cust-name"
              title={isDefaultCust ? 'Consumidor Final (V-00000000)' : `${currentCustomer.name || currentCustomer.customerName}`}
            >
              {isDefaultCust
                ? 'Consumidor Final (V-00000000)'
                : `${currentCustomer.name || currentCustomer.customerName} ${currentCustomer.cedulaOrRif || currentCustomer.customerCedula ? `(${currentCustomer.cedulaOrRif || currentCustomer.customerCedula})` : ''}`}
            </div>
            {!!currentCustomer?.address && !isDefaultCust && (
              <div className="text-xs text-muted text-truncate" title={currentCustomer.address}>
                Dirección: {currentCustomer.address}
              </div>
            )}
          </div>
        </div>

        {!readOnly && (
          <button
            type="button"
            disabled={disabled || saving}
            onClick={handleToggleExpand}
            className="btn btn-sm btn-outline-secondary d-inline-flex flex-align-center gap-1 flex-shrink-0 csc-toggle-btn"
            style={{
              borderColor: isWarningHighlight ? 'var(--warning)' : 'var(--border)',
              color: isWarningHighlight ? 'var(--warning)' : 'var(--text-primary)'
            }}
          >
            {saving ? (
              <Loader2 className="animate-spin" size={14} />
            ) : isExpanded ? (
              <>
                <span>Cerrar</span> <ChevronUp size={14} />
              </>
            ) : isDefaultCust ? (
              <>
                <span>+ Asignar Cliente</span> <ChevronDown size={14} />
              </>
            ) : (
              <>
                <span>✏️ Cambiar</span> <ChevronDown size={14} />
              </>
            )}
          </button>
        )}
      </div>
      )}

      {/* Alerta si es necesario asignar cliente para Mercancía en Custodia */}
      {!compact && isWarningHighlight && !isExpanded && (
        <div className="text-xs mt-2 font-medium text-warning d-flex flex-align-center gap-1">
          ⚠️ Mercancía en custodia requiere asignar un cliente identificado.
        </div>
      )}

      {/* Buscador Colapsable */}
      {isExpanded && (
        <div className={compact ? 'csc-popover' : 'mt-3 pt-3 border-top csc-relative'}>
          {error && (
            <div className="alert alert-danger mb-2 py-1 px-2 text-xs csc-radius-6">
              {error}
            </div>
          )}

          {!isCreatingCustomer ? (
            <div className="csc-relative">
              <div className="d-flex gap-2 mb-2 csc-relative">
                <div className="csc-relative flex-1">
                  <input
                    ref={searchInputRef}
                    type="text"
                    className="form-input text-sm csc-search-input"
                    placeholder="Buscar por Nombre o Cédula/RIF..."
                    maxLength={120}
                    value={query}
                    onChange={handleSearchChange}
                    onFocus={handleInputFocus}
                    onBlur={handleInputBlur}
                  />
                  <Search size={15} className="csc-search-icon" />
                  {query && (
                    <button
                      type="button"
                      onClick={() => { setQuery(''); setIsDropdownOpen(true); loadCustomers(''); }}
                      className="csc-clear-btn"
                    >
                      <X size={14} />
                    </button>
                  )}
                </div>

                <button
                  type="button"
                  onClick={() => setIsCreatingCustomer(true)}
                  className="btn btn-sm btn-primary d-inline-flex flex-align-center gap-1 flex-shrink-0 text-nowrap font-semibold csc-create-btn"
                >
                  <UserPlus size={14} /> + Crear
                </button>
              </div>

              {/* Lista de Resultados Desplegable Flotante (Floating Dropdown Overlay) */}
              {isDropdownOpen && (
                <div
                  className="custom-scrollbar csc-dropdown"
                  onMouseDown={(e) => {
                    // Evitar que el mousedown robe el foco al input antes del onClick
                    e.preventDefault();
                  }}
                >
                  {loadingCustomers ? (
                    <div className="text-center py-3 text-xs text-muted d-flex flex-align-center justify-center gap-1">
                      <Loader2 className="animate-spin" size={14} /> Buscando clientes...
                    </div>
                  ) : customers.length === 0 ? (
                    <div className="text-center py-3 text-xs text-muted">
                      No se encontraron clientes coincidentes.
                    </div>
                  ) : (
                    (query.trim() ? customers : customers.slice(0, 8)).map((c) => {
                      const isChosen = currentCustomer?.id === c.id;
                      return (
                        <div
                          key={c.id}
                          onMouseDown={(e) => {
                            e.preventDefault();
                          }}
                          onClick={() => handleChooseCustomer(c)}
                          className="d-flex justify-between flex-align-center px-3 py-2 text-left cursor-pointer border-bottom csc-result-item"
                          style={{
                            backgroundColor: isChosen ? 'var(--accent-primary-light)' : 'transparent'
                          }}
                          onMouseEnter={(e) => { if (!isChosen) e.currentTarget.style.backgroundColor = 'var(--bg-hover)'; }}
                          onMouseLeave={(e) => { if (!isChosen) e.currentTarget.style.backgroundColor = 'transparent'; }}
                        >
                          <div className="csc-fill">
                            <div
                              className="font-bold text-sm text-primary text-truncate csc-result-name"
                              title={c.name}
                            >
                              {c.name}
                            </div>
                            <div className="text-xs text-muted csc-result-meta">
                              {c.cedulaOrRif} {c.phone ? `• ${c.phone}` : ''} {c.address ? `• ${c.address}` : ''}
                            </div>
                          </div>
                          {isChosen && <Check size={16} className="text-primary flex-shrink-0 ml-2" />}
                        </div>
                      );
                    })
                  )}
                </div>
              )}
            </div>
          ) : (
            /* Formulario de Creación de Cliente */
            <form onSubmit={handleCreateCustomerSubmit} className="p-3 border rounded csc-create-form">
              <div className="font-bold text-xs text-primary mb-2">➕ Registrar Nuevo Cliente</div>

              <div className="d-flex gap-2 mb-2">
                <input
                  type="text"
                  className="form-input text-xs csc-create-input"
                  placeholder="Cédula / RIF (ej. V-12345678)"
                  maxLength={20}
                  value={newCustomer.cedulaOrRif}
                  onChange={(e) => setNewCustomer({ ...newCustomer, cedulaOrRif: sanitizeCedulaRifInput(e.target.value) })}
                  required
                />
                <input
                  type="text"
                  className="form-input text-xs csc-create-input"
                  placeholder="Nombre completo"
                  maxLength={50}
                  value={newCustomer.name}
                  onChange={(e) => setNewCustomer({ ...newCustomer, name: e.target.value })}
                  required
                />
              </div>

              <div className="d-flex gap-2 mb-3">
                <input
                  type="text"
                  className="form-input text-xs csc-create-input"
                  placeholder="Teléfono (Opcional)"
                  maxLength={20}
                  value={newCustomer.phone}
                  onChange={(e) => setNewCustomer({ ...newCustomer, phone: sanitizePhoneInput(e.target.value) })}
                />
              </div>

              <div className="d-flex gap-2 mb-3">
                <input
                  type="text"
                  className="form-input text-xs csc-create-input"
                  placeholder="Dirección (opcional)"
                  maxLength={300}
                  value={newCustomer.address ?? ''}
                  onChange={(e) => setNewCustomer({ ...newCustomer, address: e.target.value })}
                />
              </div>

              <div className="d-flex justify-end gap-2">
                <button
                  type="button"
                  className="btn btn-xs btn-outline-secondary csc-cancel-btn"
                  onClick={() => { setIsCreatingCustomer(false); setNewCustomer((prev) => ({ ...prev, address: '' })); }}
                >
                  Cancelar
                </button>
                <button
                  type="submit"
                  disabled={saving}
                  className="btn btn-xs btn-primary d-inline-flex flex-align-center gap-1 csc-save-btn"
                >
                  {saving ? <Loader2 className="animate-spin" size={12} /> : <Check size={12} />}
                  Guardar y Asignar
                </button>
              </div>
            </form>
          )}
        </div>
      )}
    </div>
  );
});

export default CustomerSelectorCard;
