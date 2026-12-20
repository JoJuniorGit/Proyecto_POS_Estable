import { useEffect, useMemo, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import { getCustomers } from '../../services/customerApi';
import { getActivePaymentMethods } from '../../services/paymentApi';
import {
  executeIdempotentAttempt,
  getCustomerBalances,
  registerCustomerAdvance,
} from '../../services/customerCreditApi';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { normalizeCurrencyCode } from '../../utils/monetaryProfile';
import { createIdempotentAttemptHolder, generateIdempotencyKey } from '../../utils/idempotency';
import { formatNumberEs } from '../../utils/formatters';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import {
  normalizePaymentReference,
  sanitizePaymentReferenceInput,
  validatePaymentReference,
} from '../../utils/paymentReference';
import { roundUsd } from '../../utils/money';
import { hasGenericCustomerMarker } from '../../utils/customer';
import { parseCreditAmount, resolveCreditPocketProfile } from './creditLogic';
import { AlertCircle, Loader2, Search, Wallet } from 'lucide-react';
import '../register/RegisterModals.css';
import './credit-advances.css';

export function resolveRegisterAdvanceMethodCurrency(method, fallbackLocalCode) {
  const raw = typeof method?.currency === 'string' ? method.currency.trim() : '';
  if (raw === '$') return 'USD';
  return normalizeCurrencyCode(raw) || normalizeCurrencyCode(fallbackLocalCode) || 'USD';
}

export function filterRegisterAdvanceMethods(methods, creditPocket) {
  const list = Array.isArray(methods) ? methods : [];
  const allowed = new Set();
  if (creditPocket?.showsUsdPocket) allowed.add('USD');
  if (creditPocket?.showsLocalPocket && creditPocket?.localCurrencyCode) {
    allowed.add(creditPocket.localCurrencyCode);
  }
  if (!creditPocket?.isDual && creditPocket?.primaryCurrencyCode) {
    allowed.add(creditPocket.primaryCurrencyCode);
  }

  return list.filter((method) => {
    const iso = resolveRegisterAdvanceMethodCurrency(method, creditPocket?.localCurrencyCode);
    return allowed.has(iso);
  });
}

export function buildRegisterAdvanceSignature(payload = {}, currencyCode = null) {
  return JSON.stringify({
    kind: 'register-advance',
    customerId: Number(payload.customerId) || 0,
    paymentMethodId: Number(payload.paymentMethodId) || 0,
    currency: normalizeCurrencyCode(currencyCode) || null,
    amount: roundUsd(Number(payload.amount) || 0),
    paymentReference: typeof payload.paymentReference === 'string' && payload.paymentReference.trim()
      ? payload.paymentReference.trim()
      : null,
    notes: typeof payload.notes === 'string' && payload.notes.trim() ? payload.notes.trim() : null,
  });
}

export async function submitRegisterAdvanceAttempt({
  holder,
  payload,
  currencyCode = null,
  submitFn = registerCustomerAdvance,
}) {
  return await executeIdempotentAttempt({
    holder,
    signature: buildRegisterAdvanceSignature(payload, currencyCode),
    submit: (idempotencyKey) => submitFn(payload, { idempotencyKey }),
  });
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
  const { profile: monetaryProfile } = useMonetaryProfile();
  const initialCustomer = preselectedCustomer && isEligibleCustomer(preselectedCustomer)
    ? preselectedCustomer
    : null;

  const searchInputRef = useRef(null);
  const amountInputRef = useRef(null);
  const attemptHolderRef = useRef(null);
  const submitLockRef = useRef(false);
  if (!attemptHolderRef.current) {
    attemptHolderRef.current = createIdempotentAttemptHolder(() => generateIdempotencyKey('adv-reg'));
  }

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
    if (!isOpen) {
      attemptHolderRef.current.reset();
      return undefined;
    }
    const controller = new AbortController();
    attemptHolderRef.current.reset();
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

  const creditPocket = useMemo(
    () => resolveCreditPocketProfile(balances, monetaryProfile),
    [balances, monetaryProfile]
  );

  const filteredMethods = useMemo(
    () => filterRegisterAdvanceMethods(allMethods, creditPocket),
    [allMethods, creditPocket]
  );

  useEffect(() => {
    if (filteredMethods.length === 0) {
      setMethodId('');
      return;
    }
    if (!filteredMethods.some((m) => String(m.id) === String(methodId))) {
      setMethodId(String(filteredMethods[0].id));
      setPaymentReference('');
    }
  }, [filteredMethods, methodId]);

  const selectedMethod = useMemo(
    () => filteredMethods.find((m) => String(m.id) === String(methodId)) || null,
    [filteredMethods, methodId]
  );

  const methodIso = resolveRegisterAdvanceMethodCurrency(selectedMethod, creditPocket.localCurrencyCode);
  const isUsdPocket = methodIso === 'USD' && creditPocket.showsUsdPocket;
  const methodSymbol = isUsdPocket
    ? creditPocket.primaryCurrencySymbol
    : creditPocket.localCurrencySymbol;
  const pocketLabel = isUsdPocket
    ? creditPocket.primaryCurrencyCode
    : creditPocket.localCurrencyLabel;

  const parsedAmount = Math.max(0, parseCreditAmount(amountText, methodIso));
  const balanceBefore = !balances
    ? 0
    : isUsdPocket
      ? Number(balances.balanceUsd || 0)
      : Number(balances.balanceLocal || 0);
  const balanceAfter = balanceBefore + parsedAmount;
  const expirationDays = Number(balances?.advanceExpirationDays || 0);
  const requiresReference = Boolean(selectedMethod?.requiresReference);

  const referenceValidationError = useMemo(
    () => validatePaymentReference(selectedMethod, paymentReference),
    [selectedMethod, paymentReference]
  );

  const validationError = useMemo(() => {
    if (!selectedCustomer || !isEligibleCustomer(selectedCustomer)) {
      return 'Seleccione un cliente registrado (no se permite Cliente General).';
    }
    if (!selectedMethod) return 'Seleccione el método de pago recibido.';
    if (parsedAmount <= 0) return 'Ingrese un monto mayor a cero.';
    if (referenceValidationError) return referenceValidationError;
    return null;
  }, [selectedCustomer, selectedMethod, parsedAmount, referenceValidationError]);

  const footerHint = parsedAmount <= 0
    ? 'Ingrese un monto mayor a cero'
    : (validationError || '');

  const handleClose = () => {
    attemptHolderRef.current.reset();
    onClose?.();
  };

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
    attemptHolderRef.current.reset();
    setSelectedCustomer(null);
    setSearchQuery('');
    setBalances(null);
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    if (submitLockRef.current || isSubmitting) return;
    submitLockRef.current = true;
    try {
      setSubmitAttempted(true);
      if (validationError) return;

      setIsSubmitting(true);
      setError(null);
      try {
        const payload = {
          customerId: selectedCustomer.id,
          paymentMethodId: selectedMethod.id,
          amount: roundUsd(parsedAmount),
          paymentReference: normalizePaymentReference(paymentReference) || null,
          notes: notes.trim() || null,
        };
        const result = await submitRegisterAdvanceAttempt({
          holder: attemptHolderRef.current,
          payload,
          currencyCode: methodIso,
        });
        onSuccess?.(result);
      } catch (err) {
        setError(err?.message || 'No se pudo registrar el anticipo.');
      } finally {
        setIsSubmitting(false);
      }
    } finally {
      submitLockRef.current = false;
    }
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={handleClose}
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
              onClick={handleClose}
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
                  maxLength={120}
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
              <span>{`Bolsillo ${pocketLabel}:`}</span>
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
              onChange={(e) => {
                setMethodId(e.target.value);
                setPaymentReference('');
                setError(null);
                setSubmitAttempted(false);
              }}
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
                maxLength={methodIso === 'USD' ? 15 : 18}
                className="regmod-currency-input"
                placeholder="0,00"
                value={amountText}
                onChange={(e) => setAmountText(methodIso === 'USD'
                  ? sanitizeDecimalInput(e.target.value)
                  : sanitizeDecimalInput(e.target.value, { allowLocalThousands: true }))}
                onPaste={(e) => {
                  e.preventDefault();
                  const pasted = e.clipboardData?.getData('text') ?? '';
                  setAmountText(methodIso === 'USD'
                    ? sanitizeDecimalInput(pasted)
                    : sanitizeDecimalInput(pasted, { allowLocalThousands: true }));
                }}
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
              maxLength={100}
              className="adv-input"
              placeholder={requiresReference ? 'N° de referencia requerido (mín. 5)' : 'N° comprobante (opcional)'}
              value={paymentReference}
              onChange={(e) => {
                setPaymentReference(sanitizePaymentReferenceInput(e.target.value));
                if (error) setError(null);
              }}
              disabled={isSubmitting}
              aria-required={requiresReference ? 'true' : undefined}
            />
            {requiresReference && referenceValidationError && (paymentReference.length > 0 || submitAttempted) && (
              <small className="regmod-help" role="alert">
                {referenceValidationError}
              </small>
            )}
          </div>
          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="register-advance-notes">
              Nota / Observación (opcional)
            </label>
            <input
              id="register-advance-notes"
              type="text"
              maxLength={500}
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
