import { useEffect, useMemo, useState } from 'react';
import Modal from '../ui/Modal';
import { getCustomers } from '../../services/customerApi';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { getCustomerBalances, registerCustomerAdvance } from '../../services/customerCreditApi';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { MONETARY_MODE_DUAL } from '../../utils/monetaryProfile';
import { formatNumberEs } from '../../utils/formatters';
import { AlertCircle, CheckCircle2, Loader2, Search, Wallet } from 'lucide-react';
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

function isEligibleCustomer(customer) {
  if (!customer || customer.isDefault) return false;
  if (String(customer.cedulaOrRif || '').trim().toUpperCase() === 'V-00000000') return false;
  if (String(customer.name || '').toLowerCase().includes('cliente general')) return false;
  return customer.isActive !== false;
}

export default function RegisterAdvanceModal({
  isOpen,
  onClose,
  preselectedCustomer = null,
  onSuccess,
}) {
  const { mode, primaryCurrencyCode, primaryCurrencySymbol, secondaryCurrencySymbol } = useMonetaryProfile();
  const isDual = mode === MONETARY_MODE_DUAL;

  const [searchQuery, setSearchQuery] = useState('');
  const [customers, setCustomers] = useState([]);
  const [selectedCustomer, setSelectedCustomer] = useState(null);
  const [balances, setBalances] = useState(null);
  const [allMethods, setAllMethods] = useState([]);
  const [methodId, setMethodId] = useState('');
  const [amountText, setAmountText] = useState('');
  const [paymentReference, setPaymentReference] = useState('');
  const [notes, setNotes] = useState('');
  const [isLoading, setIsLoading] = useState(false);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [error, setError] = useState(null);

  useEffect(() => {
    if (!isOpen) return undefined;
    const controller = new AbortController();
    setError(null);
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

  const handleSearch = async () => {
    setError(null);
    try {
      const list = await getCustomers(searchQuery.trim());
      setCustomers((list || []).filter(isEligibleCustomer));
    } catch (err) {
      setError(err?.message || 'Error buscando clientes.');
    }
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    if (isSubmitting || validationError) return;

    setIsSubmitting(true);
    setError(null);
    try {
      const result = await registerCustomerAdvance({
        customerId: selectedCustomer.id,
        paymentMethodId: selectedMethod.id,
        amount: Math.round(parsedAmount * 100) / 100,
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
    <Modal isOpen={isOpen} onClose={onClose} title="Registrar Anticipo de Cliente" maxWidth="620px">
      <form onSubmit={handleSubmit}>
        <div className="form-group">
          <label className="form-label">1. Cliente registrado (sin Cliente General)</label>
          <div style={{ display: 'flex', gap: '8px', marginBottom: '8px' }}>
            <div className="ent-search" style={{ flex: 1 }}>
              <Search size={15} className="ent-search-icon" />
              <input
                type="text"
                placeholder="Buscar cliente por nombre o cédula/RIF..."
                value={searchQuery}
                onChange={(e) => setSearchQuery(e.target.value)}
                onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); handleSearch(); } }}
              />
            </div>
            <button type="button" className="btn btn-outline" onClick={handleSearch}>Buscar</button>
          </div>

          <div className="adv-customer-list">
            {isLoading && customers.length === 0 ? (
              <div style={{ padding: '12px', fontSize: '0.85rem', color: 'var(--text-muted)' }}>Cargando...</div>
            ) : customers.length === 0 ? (
              <div style={{ padding: '12px', fontSize: '0.85rem', color: 'var(--text-muted)' }}>Sin clientes elegibles</div>
            ) : (
              customers.map((c) => (
                <button
                  key={c.id}
                  type="button"
                  className={`adv-customer-item${selectedCustomer?.id === c.id ? ' is-selected' : ''}`}
                  onClick={() => setSelectedCustomer(c)}
                >
                  <span>{c.name}</span>
                  <small style={{ color: 'var(--text-muted)' }}>{c.cedulaOrRif}</small>
                </button>
              ))
            )}
          </div>
        </div>

        {selectedCustomer && (
          <div className="adv-banner adv-banner--credit">
            <div className="adv-banner-head">
              <span className="adv-banner-title">
                <Wallet size={15} /> {selectedCustomer.name}
              </span>
              <small style={{ color: 'var(--text-muted)' }}>
                {expirationDays <= 0 ? 'Vigencia: Ilimitada' : `Vence en ${expirationDays} días`}
              </small>
            </div>
            <div className="adv-pocket-grid">
              {effectiveDual && (
                <div className="adv-pocket-box">
                  <div className="adv-pocket-meta">
                    <span className="adv-pocket-label">Bolsillo Bs.S</span>
                    <span className="adv-pocket-val">
                      {balances?.localCurrencySymbol || 'Bs.S'} {formatNumberEs(balances?.balanceLocal || 0)}
                    </span>
                  </div>
                </div>
              )}
              <div className="adv-pocket-box">
                <div className="adv-pocket-meta">
                  <span className="adv-pocket-label">Bolsillo USD</span>
                  <span className="adv-pocket-val">
                    {balances?.primaryCurrencySymbol || '$'} {formatNumberEs(balances?.balanceUsd || 0)}
                  </span>
                </div>
              </div>
            </div>
          </div>
        )}

        <div className="form-row">
          <div className="form-group flex-1">
            <label className="form-label">2. Método de Pago Recibido</label>
            <select
              className="form-select"
              value={methodId}
              onChange={(e) => setMethodId(e.target.value)}
              disabled={isSubmitting}
            >
              {filteredMethods.map((m) => (
                <option key={m.id} value={m.id}>{m.name}</option>
              ))}
            </select>
          </div>
          <div className="form-group flex-1">
            <label className="form-label">Monto ({methodSymbol})</label>
            <input
              type="text"
              inputMode="decimal"
              className="form-input font-bold"
              placeholder="0.00"
              value={amountText}
              onChange={(e) => setAmountText(e.target.value)}
              disabled={isSubmitting}
            />
          </div>
        </div>

        <div className="form-row">
          <div className="form-group flex-1">
            <label className="form-label">
              Referencia {selectedMethod?.requiresReference ? '*' : '(opcional)'}
            </label>
            <input
              type="text"
              className="form-input"
              placeholder="N° comprobante o transferencia"
              value={paymentReference}
              onChange={(e) => setPaymentReference(e.target.value)}
              disabled={isSubmitting}
            />
          </div>
          <div className="form-group flex-1">
            <label className="form-label">Nota / Observación (opcional)</label>
            <input
              type="text"
              className="form-input"
              placeholder="Ej: abono adelantado pedido"
              value={notes}
              onChange={(e) => setNotes(e.target.value)}
              disabled={isSubmitting}
            />
          </div>
        </div>

        <div className="adv-proj-grid">
          <div>
            <div className="adv-pocket-label">Saldo anterior</div>
            <div className="adv-pocket-val">{methodSymbol} {formatNumberEs(balanceBefore)}</div>
          </div>
          <div>
            <div className="adv-pocket-label">Nuevo saldo en bolsillo</div>
            <div className="adv-pocket-val" style={{ color: '#059669' }}>{methodSymbol} {formatNumberEs(balanceAfter)}</div>
          </div>
        </div>

        {(error || validationError) && (
          <div className="alert alert-danger mt-3" style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
            <AlertCircle size={16} /> <span>{error || validationError}</span>
          </div>
        )}

        <div className="credit-modal-actions mt-3">
          <button type="button" className="btn btn-outline" onClick={onClose} disabled={isSubmitting}>Cancelar</button>
          <button type="submit" className="btn btn-primary" disabled={isSubmitting || Boolean(validationError)}>
            {isSubmitting ? <><Loader2 size={16} className="animate-spin" /> Registrando...</> : <><CheckCircle2 size={16} /> Registrar Anticipo</>}
          </button>
        </div>
      </form>
    </Modal>
  );
}
