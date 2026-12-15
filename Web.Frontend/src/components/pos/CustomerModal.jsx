import React, { useState, useEffect } from 'react';
import Modal from '../ui/Modal';
import { getCustomers, createCustomer } from '../../services/customerApi';
import CreditProfilePanel from '../credit/CreditProfilePanel';
import { canEditCreditProfileByRole } from '../credit/creditLogic';
import { useAuth } from '../../context/AuthContext';
import useDebounce from '../../hooks/useDebounce';
import { normalizeCustomerAddress } from '../../utils/customer';
import { Search, UserPlus, Users, AlertCircle, Check, CheckCircle2, X } from 'lucide-react';
import './CustomerModal.css';
import '../credit/credit.css';

const VALID_RIF_PREFIXES = ['V', 'E', 'J', 'G', 'P'];
const VALID_PHONE_PREFIXES = [
  '0412', '0414', '0424', '0416', '0426', '0212', '0241', '0242', '0243', '0244', '0245', '0251', '0276', '0261'
];

export default function CustomerModal({
  isOpen,
  onClose,
  onSelectCustomer,
  customer = null,
}) {
  const [tab, setTab] = useState('search'); // 'search' | 'create'
  const [query, setQuery] = useState('');
  const [customers, setCustomers] = useState([]);
  const [loading, setLoading] = useState(false);
  const [selectedCustomer, setSelectedCustomer] = useState(null);
  const [error, setError] = useState(null);

  // T5 (S1/S4) / 8.188: el perfil crediticio solo lo editan Admin/Manager; el cajero lo ve en
  // lectura. La normalización de rol (alias canónico/numérico) vive en creditLogic para que el
  // gate sea idéntico al del backend (PUT credit-profile).
  const { user } = useAuth();
  const canEditCreditProfile = canEditCreditProfileByRole(user?.role);

  // Form for new customer
  const [cedulaOrRif, setCedulaOrRif] = useState('');
  const [name, setName] = useState('');
  const [phone, setPhone] = useState('');
  const [address, setAddress] = useState('');

  // Pre-populate Dirección when editing an existing customer (optional prop).
  useEffect(() => {
    if (isOpen) setAddress(customer?.address ?? '');
  }, [isOpen, customer?.address]);

  // 8.7-M9: búsqueda de clientes con debounce (250 ms) + AbortController. El input solo cambia
  // estado; el efecto dispara un único fetch por consulta. Se refresca cuando el modal abre.
  const debouncedQuery = useDebounce(query, 250);

  useEffect(() => {
    if (!isOpen) return;
    const controller = new AbortController();
    setLoading(true);
    getCustomers(debouncedQuery, controller.signal)
      .then((data) => {
        setCustomers(data || []);
      })
      .catch((err) => {
        if (err?.name !== 'AbortError') {
          setError('Error al cargar la lista de clientes.');
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
    return () => controller.abort();
  }, [isOpen, debouncedQuery]);

  const handleSearchChange = (e) => {
    setQuery(e.target.value);
  };

  // ── Controlled Input 1: Cédula / RIF (V or E + 7-8 digits) ──
  const handleCedulaChange = (e) => {
    let input = e.target.value.toUpperCase();
    if (!input) {
      setCedulaOrRif('');
      return;
    }
    input = input.trim();
    if (/^\d/.test(input)) {
      input = 'V-' + input;
    }
    const firstChar = input.charAt(0);
    if (!VALID_RIF_PREFIXES.includes(firstChar)) {
      setCedulaOrRif('');
      return;
    }
    let digits = input.substring(1).replace(/\D/g, '');
    if (digits.length > 8) {
      digits = digits.substring(0, 8);
    }
    setCedulaOrRif(`${firstChar}-${digits}`);
  };

  const isCedulaValid = /^[VJEGPvjegp]-\d{7,8}$/.test(cedulaOrRif);

  // ── Controlled Input 2: Phone (11 digits + hyphen operator separator) ──
  const handlePhoneChange = (e) => {
    const val = e.target.value;
    let digits = val.replace(/\D/g, '');
    if (digits.length > 11) {
      digits = digits.substring(0, 11);
    }
    if (digits.length >= 4) {
      const prefix4 = digits.substring(0, 4);
      if (!VALID_PHONE_PREFIXES.includes(prefix4)) {
        digits = digits.substring(0, 3);
      }
    }
    let formatted = digits;
    if (digits.length > 4) {
      formatted = `${digits.substring(0, 4)}-${digits.substring(4)}`;
    }
    setPhone(formatted);
  };

  const phoneDigits = phone.replace(/\D/g, '');
  const isPhoneValid = phoneDigits.length === 11 && VALID_PHONE_PREFIXES.includes(phoneDigits.substring(0, 4));

  const handleCreateCustomer = async (e) => {
    e.preventDefault();
    setError(null);

    if (!cedulaOrRif) {
      setError('La Cédula o RIF es obligatoria.');
      return;
    }
    if (!isCedulaValid) {
      setError('La Cédula o RIF debe tener el formato oficial (ej. V-12345678 con 7 u 8 dígitos).');
      return;
    }
    if (!name.trim()) {
      setError('El Nombre o Razón Social es obligatorio.');
      return;
    }
    if (name.trim().length > 50) {
      setError('El Nombre o Razón Social no puede exceder los 50 caracteres.');
      return;
    }
    if (phone && !isPhoneValid) {
      setError('El teléfono debe tener 11 dígitos y una operadora válida (ej. 0412-1234567).');
      return;
    }

    try {
      const created = await createCustomer({
        cedulaOrRif: cedulaOrRif.trim(),
        name: name.trim(),
        phone: phone.trim(),
        address: normalizeCustomerAddress(address),
      });
      setSelectedCustomer(created);
      if (onSelectCustomer) onSelectCustomer(created.id);
    } catch (err) {
      setError(err.message || 'Error al crear cliente');
    }
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      hideHeader
      ariaLabel="Cambiar cliente"
      maxWidth="650px"
      className="cm-modal"
    >
      <div className="cm-header">
        <div className="cm-header-left">
          <span className="cm-icon-badge" aria-hidden="true">
            <Users size={18} />
          </span>
          <h3 className="cm-title">Cambiar cliente</h3>
        </div>
        <button
          type="button"
          className="modal-close-btn cm-close-btn"
          onClick={onClose}
          aria-label="Cerrar"
        >
          <X size={18} />
        </button>
      </div>

      <div className="cm-body">
        {error && (
          <div className="alert alert-danger cm-alert" role="alert">
            <AlertCircle size={18} />
            <span>{error}</span>
          </div>
        )}

        {/* Control segmentado */}
        <div className="cm-tabs" role="tablist" aria-label="Modo de selección de cliente">
          <button
            type="button"
            role="tab"
            aria-selected={tab === 'search'}
            className={`cm-tab${tab === 'search' ? ' is-active' : ''}`}
            onClick={() => { setError(null); setTab('search'); }}
          >
            <Search size={16} /> Buscar cliente
          </button>
          <button
            type="button"
            role="tab"
            aria-selected={tab === 'create'}
            className={`cm-tab${tab === 'create' ? ' is-active' : ''}`}
            onClick={() => { setError(null); setTab('create'); }}
          >
            <UserPlus size={16} /> Nuevo cliente
          </button>
        </div>

        <div className="checkout-section cm-section">
          {tab === 'search' ? (
            <div>
              <div className="cm-search-wrapper">
                <Search size={17} className="cm-search-icon" aria-hidden="true" />
                <input
                  id="customer-search-input"
                  name="customerSearch"
                  type="text"
                  className="cm-input cm-search-input"
                  placeholder="Buscar por Cédula/RIF o Nombre..."
                  maxLength={120}
                  value={query}
                  onChange={handleSearchChange}
                />
              </div>

              <div className="custom-scrollbar cm-customer-list">
                {loading ? (
                  <p className="cm-list-state">Cargando clientes...</p>
                ) : !Array.isArray(customers) || customers.length === 0 ? (
                  <p className="cm-list-state cm-list-empty">No se encontraron clientes registrados.</p>
                ) : (
                  customers.map((c) => {
                    const isSelected = selectedCustomer?.id === c.id;
                    return (
                      <div
                        key={c.id}
                        onClick={() => {
                          setSelectedCustomer(c);
                          if (onSelectCustomer) onSelectCustomer(c.id);
                        }}
                        className={`cm-customer-item${isSelected ? ' is-selected' : ''}`}
                      >
                        <div className="customer-modal-item-info">
                          <div className="cm-item-name">
                            {c.name}
                          </div>
                          <div className="cm-item-sub">
                            <span className="cm-tabular">Cédula/RIF: <strong>{c.cedulaOrRif}</strong></span>
                            {c.phone && <span className="cm-tabular">• Tel: {c.phone}</span>}
                            {c.address && <span>• Dir: {c.address}</span>}
                          </div>
                        </div>
                        {isSelected ? (
                          <span className="cm-selected-pill">
                            <Check size={14} /> Seleccionado
                          </span>
                        ) : (
                          <button
                            type="button"
                            className="btn cm-select-btn"
                            onClick={(e) => {
                              e.stopPropagation();
                              setSelectedCustomer(c);
                              if (onSelectCustomer) onSelectCustomer(c.id);
                            }}
                          >
                            <Check size={14} /> Seleccionar
                          </button>
                        )}
                      </div>
                    );
                  })
                )}
              </div>
            </div>
          ) : (
            <form onSubmit={handleCreateCustomer} className="customer-modal-create-form cm-create-form">
              <div className="customer-modal-form-grid">
                {/* Cédula / RIF Input Controlado */}
                <div className="cm-field customer-form-group">
                  <label htmlFor="customer-cedula-input" className="cm-field-label">Cédula o RIF *</label>
                  <div className="cm-input-wrap">
                    <input
                      id="customer-cedula-input"
                      name="cedulaOrRif"
                      type="text"
                      required
                      maxLength={20}
                      className={`cm-input cm-tabular${isCedulaValid ? ' has-valid-icon' : ''}`}
                      placeholder="V-12345678"
                      value={cedulaOrRif}
                      onChange={handleCedulaChange}
                    />
                    {isCedulaValid && (
                      <CheckCircle2
                        size={18}
                        className="cm-valid-icon"
                        title="Formato Cédula/RIF válido"
                      />
                    )}
                  </div>
                  <small className="cm-field-hint">Ej: V-12345678 (V/E + 7 u 8 dígitos)</small>
                </div>

                {/* Teléfono Input Controlado */}
                <div className="cm-field customer-form-group">
                  <label htmlFor="customer-phone-input" className="cm-field-label">Teléfono *</label>
                  <div className="cm-input-wrap">
                    <input
                      id="customer-phone-input"
                      name="phone"
                      type="text"
                      maxLength={20}
                      className={`cm-input cm-tabular${isPhoneValid ? ' has-valid-icon' : ''}`}
                      placeholder="0412-1234567"
                      value={phone}
                      onChange={handlePhoneChange}
                    />
                    {isPhoneValid && (
                      <CheckCircle2
                        size={18}
                        className="cm-valid-icon"
                        title="Teléfono de 11 dígitos válido"
                      />
                    )}
                  </div>
                  <small className="cm-field-hint">Ej: 0412-1234567 (11 dígitos)</small>
                </div>
              </div>

              {/* Nombre o Razón Social (Límite 50 caracteres) */}
              <div className="cm-field customer-form-group">
                <label htmlFor="customer-name-input" className="cm-field-label">Nombre completo o razón social *</label>
                <div className="cm-input-wrap">
                  <input
                    id="customer-name-input"
                    name="name"
                    type="text"
                    required
                    maxLength={50}
                    className="cm-input"
                    placeholder="Juan Pérez"
                    value={name}
                    onChange={(e) => setName(e.target.value)}
                  />
                </div>
                <div className="cm-name-footer customer-name-counter-wrapper">
                  <small className="cm-field-hint">Máximo 50 caracteres para facturas impresas</small>
                  <span
                    className={`cm-name-counter cm-tabular${name.length >= 42 ? ' is-near-limit' : ''}`}
                  >
                    {name.length} / 50
                  </span>
                </div>
              </div>

              {/* Dirección (opcional): texto libre, máximo 300 caracteres */}
              <div className="cm-field customer-form-group">
                <label htmlFor="customer-address-input" className="cm-field-label">Dirección (opcional)</label>
                <div className="cm-input-wrap">
                  <input
                    id="customer-address-input"
                    name="address"
                    type="text"
                    maxLength={300}
                    className="cm-input"
                    placeholder="Ej. Urb. El Centro, Calle 5, Casa #12 (opcional)"
                    value={address}
                    onChange={(e) => setAddress(e.target.value)}
                  />
                </div>
              </div>

              {/* Botón Principal Único de la Pestaña Crear */}
              <div className="cm-footer">
                <button type="button" className="btn btn-outline cm-btn-cancel" onClick={onClose}>
                  Cancelar
                </button>
                <button type="submit" className="btn cm-btn-primary">
                  <UserPlus size={17} /> Guardar cliente y seleccionar
                </button>
              </div>
            </form>
          )}
        </div>

        {/* T5 (S1): perfil crediticio del cliente seleccionado (lectura para caja, edición Admin/Manager). */}
        {tab === 'search' && selectedCustomer && (
          <CreditProfilePanel
            key={selectedCustomer.id}
            customer={selectedCustomer}
            canEdit={canEditCreditProfile}
          />
        )}

        {/* Footer simplificado para Búsqueda (pulsar Seleccionar ya asigna directamente) */}
        {tab === 'search' && (
          <div className="cm-footer">
            <button type="button" className="btn btn-outline cm-btn-cancel" onClick={onClose}>
              Cancelar
            </button>
          </div>
        )}
      </div>
    </Modal>
  );
}
