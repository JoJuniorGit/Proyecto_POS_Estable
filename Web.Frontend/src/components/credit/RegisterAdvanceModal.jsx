import { useEffect, useMemo, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import { getCustomers } from '../../services/customerApi';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { getCustomerBalances, registerCustomerAdvance } from '../../services/customerCreditApi';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { MONETARY_MODE_DUAL } from '../../utils/monetaryProfile';
import { formatNumberEs } from '../../utils/formatters';
import { roundUsd } from '../../utils/money';
import { hasGenericCustomerMarker } from '../../utils/customer';
import { AlertCircle, Loader2, Search, Wallet } from 'lucide-react';
import '../register/RegisterModals.css';
import './credit-advances.css';

function parseAmountValue(raw) {
  if (typeof raw !== 'string') return Number(raw) || 0;
  let clean = raw.trim();
  if (!clean) return 0;
  if (clean.includes(',') && !clean.includes('.')) clean = clean.replace(',', '.');
  else if (clean.includes(',') && clean.includes('.')) {
    clean = clean.lastIndexOf(',') > clean.lastIndexOf('.')
      ? clean.replace(/\./g, '').replace(',', '.')
      : clean.replace(/,/g, '');
  }
  const num = Number(clean);
  return Number.isFinite(num) ? num : 0;
}

function resolveMethodIso(method) {
  if (!method) return 'VES';
  const raw = String(method.currency || '').trim().toUpperCase();
  if (raw === 'USD' || raw === '$') return 'USD';
  if (raw === 'VES' || raw === 'BS.S' || raw === 'BSS') return 'VES';
  const name = String(method.name || '').toUpperCase();
  return name.includes('USD') || name.includes('ZELLE') || name.includes('BINANCE') || name.includes('EFECTIVO $')
    ? 'USD'
    : 'VES';
}

function getInitials(name) {
  const parts = String(name || '').trim().split(/\s+/).filter(Boolean);
  if (parts.length === 0) return '?';
  if (parts.length === 1) return parts[0].slice(0, 2).toUpperCase();
  return `${parts[0][0]}${parts[1][0]}`.toUpperCase();
}

export function isEligibleCustomer(customer) {
  if (!customer || customer.isActive === false) return false;
  return !hasGenericCustomerMarker(customer);
}

export default function RegisterAdvanceModal({
  isOpen,
  onClose,
  preselectedCustomer = null,
  onSuccess,
}) {
  const { mode, primaryCurrencyCode, primaryCurrencySymbol, secondaryCurrencySymbol } = useMonetaryProfile();
  const isDual = mode === MONETARY_MODE_DUAL;
  const initialCustomer = preselectedCustomer && isEligibleCustomer(preselectedCustomer)
    ? preselectedCustomer
    : null;

  const searchInputRef = useRef(null);
  const amountInputRef = useRef(null);

  const [searchQuery, setSearchQuery] = useState(initialCustomer?.name || '');
  const [customers, setCustomers] = useState(initialCustomer ? [initialCustomer] : []);
  const [selectedCustomer, setSelectedCustomer] = useState(initialCustomer);
  const [balances, setBalances] = useState(null);
  const [allMethods, setAllMethods] = useState([]);
  const [methodId, setMethodId] = useState('');
  const [amountText, setAmountText] = useState('');
  const [paymentReference, setPaymentReference] = useState('');
  const [notes, setNotes] = useState('');
  const [isLoading, setIsLoading] = useState(false);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [error, setError] = useState(null);
  const [submitAttempted, setSubmitAttempted] = useState(false);

  useEffect(() => {
    if (!isOpen) return undefined;
    const controller = new AbortController();
    setError(null);
    setSubmitAttempted(false);
    setAmountText('');
    setPaymentReference('');
    setNotes('');
    setBalances(null);

    if (preselectedCustomer && isEligibleCustomer(preselectedCustomer)) {
      setSelectedCustomer(preselectedCustomer);
      setCustomers([preselectedCustomer]);
      setSearchQuery(preselectedCustomer.name || '');
    } else {
      setSelectedCustomer(null);
      setSearchQuery('');
    }

    setIsLoading(true);
    Promise.all([
      getActivePaymentMethods(),
      getCustomers(preselectedCustomer?.name || '', controller.signal),
    ])
      .then(([methodsRes, custRes]) => {
        if (controller.signal.aborted) return;
        const activeMethods = (methodsRes || []).filter((m) => m.isActive !== false);
        setAllMethods(activeMethods);
        if (!preselectedCustomer) {
          setCustomers((custRes || []).filter(isEligibleCustomer));
        }
      })
      .catch((err) => {
        if (!controller.signal.aborted) {
          setError(err?.message || 'Error al cargar clientes y métodos de pago.');
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setIsLoading(false);
      });

    return () => controller.abort();
  }, [isOpen, preselectedCustomer]);

  useEffect(() => {
    if (!isOpen || !selectedCustomer?.id) {
      setBalances(null);
      return undefined;
    }
    const controller = new AbortController();
    getCustomerBalances(selectedCustomer.id, controller.signal)
      .then((res) => {
        if (!controller.signal.aborted) setBalances(res || null);
      })
      .catch(() => {});
    return () => controller.abort();
  }, [isOpen, selectedCustomer?.id]);

  // Búsqueda primero sin cliente; monto cuando ya hay cliente preseleccionado o recién elegido.
  useEffect(() => {
    if (!isOpen) return;
    const target = selectedCustomer?.id ? amountInputRef.current : searchInputRef.current;
    target?.focus();
  }, [isOpen, selectedCustomer?.id]);

  const effectiveDual = balances ? Boolean(balances.isDual) : isDual;
  const filteredMethods = useMemo(() => {
    const primaryIso = (balances?.primaryCurrencyCode || primaryCurrencyCode || 'USD').toUpperCase();
    return allMethods.filter((m) => effectiveDual || resolveMethodIso(m) === primaryIso);
  }, [allMethods, effectiveDual, balances?.primaryCurrencyCode, primaryCurrencyCode]);

  useEffect(() => {
    if (filteredMethods.length === 0) {
      setMethodId('');
      return;
    }
    if (!filteredMethods.some((m) => String(m.id) === String(methodId))) {
      setMethodId(String(filteredMethods[0].id));
    }
  }, [filteredMethods, methodId]);

  const selectedMethod = useMemo(
    () => filteredMethods.find((m) => String(m.id) === String(methodId)) || null,
    [filteredMethods, methodId]
  );

  const methodIso = resolveMethodIso(selectedMethod);
  const methodSymbol = methodIso === 'USD'
    ? (balances?.primaryCurrencySymbol || primaryCurrencySymbol || '$')
    : (balances?.localCurrencySymbol || secondaryCurrencySymbol || 'Bs.S');

  const parsedAmount = Math.max(0, parseAmountValue(amountText));
  const balanceBefore = !balances
    ? 0
    : methodIso === 'USD'
      ? Number(balances.balanceUsd || 0)
      : Number(balances.balanceLocal || 0);
  const balanceAfter = balanceBefore + parsedAmount;
  const expirationDays = Number(balances?.advanceExpirationDays || 0);
  const requiresReference = Boolean(selectedMethod?.requiresReference);

  const validationError = useMemo(() => {
    if (!selectedCustomer || !isEligibleCustomer(selectedCustomer)) {
      return 'Seleccione un cliente registrado (no se permite Cliente General).';
    }
    if (!selectedMethod) return 'Seleccione el método de pago recibido.';
    if (parsedAmount <= 0) return 'Ingrese un monto mayor a cero.';
    if (selectedMethod.requiresReference && !paymentReference.trim()) {
      return `El método '${selectedMethod.name}' exige número de referencia.`;
    }
    return null;
  }, [selectedCustomer, selectedMethod, parsedAmount, paymentReference]);

  const footerHint = parsedAmount <= 0
    ? 'Ingrese un monto mayor a cero'
    : (validationError || '');

  const handleSearch = async () => {
    setError(null);
    try {
      const list = await getCustomers(searchQuery.trim());
      setCustomers((list || []).filter(isEligibleCustomer));
    } catch (err) {
      setError(err?.message || 'Error buscando clientes.');
    }
  };

  const handleClearCustomer = () => {
    setSelectedCustomer(null);
    setSearchQuery('');
    setBalances(null);
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    if (isSubmitting) return;
    setSubmitAttempted(true);
    if (validationError) return;

    setIsSubmitting(true);
    setError(null);
    try {
      const result = await registerCustomerAdvance({
        customerId: selectedCustomer.id,
        paymentMethodId: selectedMethod.id,
        amount: roundUsd(parsedAmount),
        paymentReference: paymentReference.trim() || null,
        notes: notes.trim() || null,
      });
      onSuccess?.(result);
    } catch (err) {
      setError(err?.message || 'No se pudo registrar el anticipo.');
    } finally {
      setIsSubmitting(false);
    }
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      maxWidth="620px"
      icon={<Wallet size={17} />}
      iconTone="primary"
      title={(
        <span className="regmod-title-stack">
          <span className="regmod-title-main">Registrar anticipo de cliente</span>
          <span className="regmod-title-sub">Abona saldo a favor al bolsillo del cliente</span>
        </span>
      )}
      footer={(
        <div className="adv-footer-content">
          <span className="adv-footer-hint">{footerHint}</span>
          <div className="adv-footer-actions">
            <button
              type="button"
              className="regmod-btn regmod-btn--secondary"
              onClick={onClose}
              disabled={isSubmitting}
            >
              Cancelar
            </button>
            <button
              type="submit"
              form="register-advance-form"
              className="regmod-btn regmod-btn--primary"
              disabled={isSubmitting || Boolean(validationError)}
            >
              {isSubmitting && <Loader2 size={15} className="animate-spin" />}
              {isSubmitting ? 'Registrando...' : 'Registrar anticipo'}
            </button>
          </div>
        </div>
      )}
    >
      <form id="register-advance-form" className="regmod-form" onSubmit={handleSubmit}>
        {!selectedCustomer ? (
          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="register-advance-search">
              Cliente registrado (sin Cliente General)
            </label>
            <div className="adv-search-row">
              <div className="ent-search">
                <Search size={15} className="ent-search-icon" />
                <input
                  id="register-advance-search"
                  ref={searchInputRef}
                  type="text"
                  placeholder="Buscar por nombre o cédula/RIF..."
                  value={searchQuery}
                  onChange={(e) => setSearchQuery(e.target.value)}
                  onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); handleSearch(); } }}
                />
              </div>
              <button type="button" className="regmod-btn regmod-btn--secondary" onClick={handleSearch}>
                Buscar
              </button>
            </div>

            <div className="adv-customer-list">
              {isLoading && customers.length === 0 ? (
                <div className="adv-customer-empty">Cargando...</div>
              ) : customers.length === 0 ? (
                <div className="adv-customer-empty">Sin clientes elegibles</div>
              ) : (
                customers.map((c) => (
                  <button
                    key={c.id}
                    type="button"
                    className="adv-customer-item"
                    onClick={() => setSelectedCustomer(c)}
                  >
                    <span>{c.name}</span>
                    <small>{c.cedulaOrRif}</small>
                  </button>
                ))
              )}
            </div>
          </div>
        ) : (
          <div className="adv-customer-card">
            <div className="adv-customer-card-top">
              <div className="adv-customer-main">
                <span className="adv-customer-avatar" aria-hidden="true">
                  {getInitials(selectedCustomer.name)}
                </span>
                <span className="adv-customer-name">{selectedCustomer.name}</span>
                {selectedCustomer.cedulaOrRif && (
                  <span className="adv-doc-pill">{selectedCustomer.cedulaOrRif}</span>
                )}
              </div>
              <div className="adv-customer-meta">
                <span className="adv-expiry-tag">
                  {expirationDays <= 0 ? 'Vigencia ilimitada' : `Vence en ${expirationDays} días`}
                </span>
                <button
                  type="button"
                  className="adv-change-btn"
                  onClick={handleClearCustomer}
                  disabled={isSubmitting}
                >
                  Cambiar
                </button>
              </div>
            </div>
            <div className="adv-customer-pocket">
              <span>{`Bolsillo ${methodIso === 'USD' ? 'USD' : 'Bs.S'}:`}</span>
              <strong>{`${methodSymbol} ${formatNumberEs(balanceBefore)}`}</strong>
            </div>
          </div>
        )}

        <div className="adv-form-grid">
          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="register-advance-method">
              Método de pago recibido *
            </label>
            <select
              id="register-advance-method"
              className="regmod-select"
              value={methodId}
              onChange={(e) => setMethodId(e.target.value)}
              disabled={isSubmitting}
            >
              {filteredMethods.map((m) => (
                <option key={m.id} value={m.id}>{m.name}</option>
              ))}
            </select>
          </div>
          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="register-advance-amount">
              Monto *
            </label>
            <div className="regmod-currency-field">
              <span className="regmod-currency-prefix">{methodSymbol}</span>
              <input
                id="register-advance-amount"
                ref={amountInputRef}
                type="text"
                inputMode="decimal"
                className="regmod-currency-input"
                placeholder="0,00"
                value={amountText}
                onChange={(e) => setAmountText(e.target.value)}
                disabled={isSubmitting}
                data-autofocus={selectedCustomer ? '' : undefined}
              />
            </div>
          </div>
          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="register-advance-reference">
              Referencia {requiresReference ? '*' : '(opcional)'}
            </label>
            <input
              id="register-advance-reference"
              type="text"
              className="adv-input"
              placeholder="N° comprobante o transferencia"
              value={paymentReference}
              onChange={(e) => setPaymentReference(e.target.value)}
              disabled={isSubmitting}
            />
          </div>
          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="register-advance-notes">
              Nota / Observación (opcional)
            </label>
            <input
              id="register-advance-notes"
              type="text"
              className="adv-input"
              placeholder="Ej: abono adelantado pedido"
              value={notes}
              onChange={(e) => setNotes(e.target.value)}
              disabled={isSubmitting}
            />
          </div>
        </div>

        <div className="adv-kpi-card">
          <div className="adv-kpi-cell">
            <span className="adv-kpi-label">SALDO ANTERIOR</span>
            <span className="adv-kpi-value">{`${methodSymbol} ${formatNumberEs(balanceBefore)}`}</span>
          </div>
          <span className={`adv-delta-pill${parsedAmount > 0 ? ' is-positive' : ''}`}>
            {`+ ${parsedAmount > 0 ? `${methodSymbol} ` : ''}${formatNumberEs(parsedAmount)} \u2192`}
          </span>
          <div className="adv-kpi-cell adv-kpi-cell--end">
            <span className="adv-kpi-label">NUEVO SALDO</span>
            <span className={`adv-kpi-value${parsedAmount > 0 ? ' is-positive' : ''}`}>
              {`${methodSymbol} ${formatNumberEs(balanceAfter)}`}
            </span>
          </div>
        </div>

        {error && (
          <div className="regmod-alert regmod-alert--danger" role="alert">
            <AlertCircle size={16} />
            <span>{error}</span>
          </div>
        )}
        {!error && submitAttempted && validationError && (
          <div className="regmod-alert regmod-alert--danger" role="alert">
            <AlertCircle size={16} />
            <span>{validationError}</span>
          </div>
        )}
      </form>
    </Modal>
  );
}
