import { useState, useEffect } from 'react';
import Modal from '../ui/Modal';
import { Banknote, Loader2, AlertCircle, AlertTriangle, CheckCircle2 } from 'lucide-react';
import { api } from '../../services/api';
import { getActivePaymentMethods } from '../../services/paymentApi';
import {
  buildCashAdvancePayload,
  formatPhysicalMethodAmount,
  formatPhysicalMethodLabel,
  processCashAdvance,
  resolveDispensedMethod,
  resolvePhysicalMethodBalance,
  validateDispensedBalance,
} from '../../services/cashDrawerApi';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { resolveLocalCurrencyProfile } from './registerFormLogic';
import { resolveCashAmountRules } from '../checkout/PaymentForm';
import { bsToUsd, roundBs } from '../../utils/money';
import { MONETARY_MODE_SINGLE } from '../../utils/monetaryProfile';
import './RegisterModals.css';

const COMMISSION_UNAVAILABLE_MESSAGE = 'No se pudo obtener la comisión configurada del servidor. No se puede procesar el adelanto.';

export function resolveCommissionPercentage(response) {
  const percentage = response?.percentage;
  return typeof percentage === 'number' && Number.isFinite(percentage) && percentage > 0 ? percentage : null;
}

export function computeAdvanceSummary({ amountBsS, percentage, exchangeRate }) {
  const hasResolvedCommission = typeof percentage === 'number' && Number.isFinite(percentage) && percentage > 0;
  const numRequested = Number.isFinite(amountBsS) ? amountBsS : 0;

  if (!hasResolvedCommission) {
    return { hasResolvedCommission: false, commissionBsS: null, totalChargedBsS: null, totalChargedUsd: null };
  }

  const commissionBsS = roundBs(numRequested * (percentage / 100));
  const totalChargedBsS = roundBs(numRequested + commissionBsS);
  const totalChargedUsd = bsToUsd(totalChargedBsS, exchangeRate);

  return { hasResolvedCommission: true, commissionBsS, totalChargedBsS, totalChargedUsd };
}

export default function CashAdvanceModal({
  isOpen,
  onClose,
  sessionId,
  availableCashBsS,
  exchangeRate,
  user,
  physicalMethodBalances = [],
  onSuccess,
}) {
  const {
    profile,
    mode,
    secondaryCurrencyCode,
    formatPrimary,
    formatSecondary,
  } = useMonetaryProfile();
  const {
    isDual,
    code: localCurrencyCode,
    label: localCurrencyLabel,
    symbol: localCurrencySymbol,
  } = resolveLocalCurrencyProfile(profile);
  const { requiresIntegerCash } = resolveCashAmountRules({ mode, secondaryCurrencyCode });

  const [amountBsS, setAmountBsS] = useState('');
  const [paymentMethods, setPaymentMethods] = useState([]);
  const [selectedMethodId, setSelectedMethodId] = useState('');
  const [selectedDispensedMethodId, setSelectedDispensedMethodId] = useState('');
  const [commissionPercentage, setCommissionPercentage] = useState(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [successInfo, setSuccessInfo] = useState(null);
  const isSingleMode = mode === MONETARY_MODE_SINGLE;
  const effectiveExchangeRate = isSingleMode ? 1 : Number(exchangeRate);
  const hasRate = effectiveExchangeRate > 0;

  useEffect(() => {
    if (!isOpen) return undefined;
    let cancelled = false;
    getActivePaymentMethods()
      .then((methods) => {
        if (cancelled) return;
        // Filter out physical cash
        const electronic = (methods || []).filter(m => !m.isCash && m.name.toLowerCase() !== 'efectivo');
        setPaymentMethods(electronic);
        if (electronic.length > 0) {
          setSelectedMethodId((prev) => (prev && electronic.some(m => String(m.id) === String(prev)) ? prev : String(electronic[0].id)));
        }
      })
      .catch(err => {
        if (!cancelled) console.error('Error cargando métodos de pago:', err);
      });
    return () => {
      cancelled = true;
    };
  }, [isOpen]);

  useEffect(() => {
    if (!isOpen) return;
    const methods = Array.isArray(physicalMethodBalances) ? physicalMethodBalances : [];
    const preferred = resolveDispensedMethod(methods, '');
    setSelectedDispensedMethodId(preferred ? String(preferred.paymentMethodId) : '');
  }, [isOpen, physicalMethodBalances]);

  const handleClose = () => {
    setAmountBsS('');
    setError('');
    setSuccessInfo(null);
    onClose();
  };

  const selectedMethod = paymentMethods.find(m => String(m.id) === String(selectedMethodId));
  const methodName = selectedMethod?.name || '';
  const isTransfer = methodName.toLowerCase().includes('transfer')
                     || methodName.toLowerCase().includes('pago móvil')
                     || methodName.toLowerCase().includes('pago movil');

  const physicalMethods = Array.isArray(physicalMethodBalances) ? physicalMethodBalances : [];
  const hasPhysicalMethods = physicalMethods.length > 0;
  const selectedDispensedMethod = resolveDispensedMethod(physicalMethods, selectedDispensedMethodId);
  const dispensedCurrencyLabel = selectedDispensedMethod?.currencyCode
    || selectedDispensedMethod?.currency
    || localCurrencyLabel;
  const dispensedRequiresInteger = requiresIntegerCash
    && String(selectedDispensedMethod?.currencyCode || localCurrencyCode).toUpperCase()
      === String(localCurrencyCode).toUpperCase();
  const formatDispensed = (value) => selectedDispensedMethod
    ? formatPhysicalMethodAmount(selectedDispensedMethod, value)
    : formatSecondary(value);
  const availableDispensedBalance = selectedDispensedMethod
    ? resolvePhysicalMethodBalance(selectedDispensedMethod)
    : null;
  const availableDisplay = selectedDispensedMethod
    ? formatPhysicalMethodAmount(selectedDispensedMethod, availableDispensedBalance)
    : formatSecondary(availableCashBsS);
  const dispensedSymbol = selectedDispensedMethod?.currencySymbol
    || selectedDispensedMethod?.currencyCode
    || selectedDispensedMethod?.currency
    || localCurrencySymbol;
  const projectedDispensedBalance = availableDispensedBalance === null
    ? null
    : availableDispensedBalance - (parseFloat(amountBsS) || 0);
  const projectedDispensedDisplay = selectedDispensedMethod
    ? `Existencia actual: ${formatDispensed(availableDispensedBalance)} \u2192 Existencia tras el avance: ${formatDispensed(projectedDispensedBalance)}`
    : '';

  useEffect(() => {
    if (!isOpen || !selectedMethodId) return undefined;

    let cancelled = false;
    setCommissionPercentage(null);

    api.get(`/api/cashdrawer/advance-commission?isTransfer=${isTransfer}`)
      .then((response) => {
        if (cancelled) return;
        setCommissionPercentage(resolveCommissionPercentage(response));
      })
      .catch(() => {
        if (cancelled) return;
        setCommissionPercentage(null);
      });

    return () => { cancelled = true; };
  }, [isOpen, isTransfer, selectedMethodId]);

  const numRequested = parseFloat(amountBsS) || 0;
  const { hasResolvedCommission, commissionBsS, totalChargedBsS, totalChargedUsd } = computeAdvanceSummary({
    amountBsS: numRequested,
    percentage: commissionPercentage,
    exchangeRate: effectiveExchangeRate,
  });

  const commissionLabel = hasResolvedCommission
    ? `Comisión de ganancia (${commissionPercentage}%):`
    : 'Comisión de ganancia:';

  const handleKeyDown = (e) => {
    const blocked = dispensedRequiresInteger ? ['.', ',', 'e', 'E', '+', '-'] : ['e', 'E', '+', '-'];
    if (blocked.includes(e.key)) {
      e.preventDefault();
    }
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    setError('');
    setSuccessInfo(null);

    if (!sessionId) {
      setError('No se detectó una sesión de caja activa. Por favor actualice la página.');
      return;
    }

    if (!hasRate) {
      setError('No hay una tasa de cambio vigente. Sincronice o configure la tasa antes de continuar.');
      return;
    }

    if (numRequested <= 0) {
      setError('Ingrese un monto mayor a cero.');
      return;
    }

    if (dispensedRequiresInteger && (!Number.isInteger(numRequested) || numRequested % 1 !== 0)) {
      setError(`El monto de efectivo a entregar en ${dispensedCurrencyLabel} debe ser un número entero estrictamente sin decimales.`);
      return;
    }

    if (hasPhysicalMethods) {
      const dispensedError = validateDispensedBalance(selectedDispensedMethod, numRequested);
      if (dispensedError) {
        setError(dispensedError);
        return;
      }
    } else if (numRequested > availableCashBsS) {
      setError(`El monto solicitado (${formatSecondary(numRequested)}) supera el efectivo disponible en caja (${formatSecondary(availableCashBsS)}).`);
      return;
    }

    if (!selectedMethod) {
      setError('Seleccione un método de pago electrónico.');
      return;
    }

    if (!hasResolvedCommission) {
      setError(COMMISSION_UNAVAILABLE_MESSAGE);
      return;
    }

    setLoading(true);
    try {
      const res = await processCashAdvance(buildCashAdvancePayload({
        sessionId,
        requestedAmountLocal: numRequested,
        paymentMethodId: selectedMethod.id,
        paymentMethodName: selectedMethod.name,
        isTransfer,
        exchangeRate: effectiveExchangeRate,
        mode,
        cashierId: user?.id,
        userName: user?.name || user?.fullName || 'Usuario',
        dispensedCashPaymentMethodId: selectedDispensedMethod?.paymentMethodId ?? null,
        dispensedAmount: selectedDispensedMethod ? numRequested : null,
        receivedPaymentMethodId: selectedMethod.id,
      }));

      const invoiceMsg = res?.invoiceNumber ? ` (Factura N° ${res.invoiceNumber})` : '';
      setSuccessInfo(`Adelanto de ${formatDispensed(numRequested)} procesado con éxito${invoiceMsg}. Registrado en Historial de Ventas.`);
      
      setTimeout(() => {
        handleClose();
        if (onSuccess) onSuccess();
      }, 1800);
    } catch (err) {
      console.error('Error procesando adelanto:', err);
      setError(typeof err === 'string' ? err : err.message || 'Error al procesar el adelanto de efectivo.');
    } finally {
      setLoading(false);
    }
  };

  const footer = successInfo ? null : (
    <>
      <button
        type="button"
        className="regmod-btn regmod-btn--secondary"
        onClick={handleClose}
        disabled={loading}
      >
        Cancelar
      </button>
      <button
        type="submit"
        form="cash-advance-form"
        className="regmod-btn regmod-btn--primary"
        disabled={loading || numRequested <= 0 || !hasResolvedCommission || !hasRate || (hasPhysicalMethods && !selectedDispensedMethod)}
      >
        {loading && <Loader2 size={16} className="animate-spin" />}
        Procesar adelanto
      </button>
    </>
  );

  return (
    <Modal
      isOpen={isOpen}
      onClose={handleClose}
      title={(
        <span className="regmod-title-stack">
          <span className="regmod-title-main">Adelanto de efectivo</span>
          <span className="regmod-title-sub">Retiro físico con cobro electrónico</span>
        </span>
      )}
      icon={<Banknote size={17} />}
      footer={footer}
      maxWidth="560px"
    >
      {successInfo ? (
        <div className="p-4 text-center">
          <CheckCircle2 size={48} className="color-success mb-2 inline-block animate-bounce" />
          <h4 className="font-bold text-lg mb-2">¡Operación completada!</h4>
          <p className="text-muted text-sm">{successInfo}</p>
        </div>
      ) : (
        <form id="cash-advance-form" onSubmit={handleSubmit} className="regmod-form cash-advance-form">
          <div className="regmod-availability">
            <span className="regmod-availability-label">Disponible en método físico</span>
            <span className="regmod-availability-value">{availableDisplay}</span>
          </div>

          {isOpen && !hasRate && (
            <div className="regmod-alert regmod-alert--warning" role="alert" data-testid="cash-advance-missing-rate">
              <AlertTriangle size={16} />
              <span>No hay una tasa de cambio vigente cargada. Sincronice o configure la tasa antes de procesar un adelanto.</span>
            </div>
          )}

          {error && error !== COMMISSION_UNAVAILABLE_MESSAGE && (
            <div className="regmod-alert regmod-alert--danger" role="alert">
              <AlertCircle size={16} />
              <span>{error}</span>
            </div>
          )}

          {!hasResolvedCommission && (
            <div className="regmod-alert regmod-alert--danger" role="alert">
              <AlertTriangle size={16} />
              <span>{COMMISSION_UNAVAILABLE_MESSAGE}</span>
            </div>
          )}

          {hasPhysicalMethods && (
            <div className="regmod-field">
              <label className="regmod-field-label" htmlFor="cash-advance-dispensed-method">
                1. Método físico que entrega el efectivo *
              </label>
              <select
                id="cash-advance-dispensed-method"
                className="regmod-select"
                value={selectedDispensedMethodId}
                onChange={(e) => setSelectedDispensedMethodId(e.target.value)}
                required
              >
                {physicalMethods.map((method) => (
                  <option key={method.paymentMethodId} value={method.paymentMethodId}>
                    {formatPhysicalMethodLabel(method)} — Disponible: {formatPhysicalMethodAmount(method, resolvePhysicalMethodBalance(method))}
                  </option>
                ))}
              </select>
              {projectedDispensedDisplay && (
                <small className="regmod-help">{projectedDispensedDisplay}</small>
              )}
            </div>
          )}

          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="cash-advance-amount">
              {hasPhysicalMethods ? '2' : '1'}. Monto entregado al cliente *
            </label>
            <div className="regmod-currency-field">
              <span className="regmod-currency-prefix" aria-hidden="true">{dispensedSymbol}</span>
              <input
                id="cash-advance-amount"
                type="number"
                step={dispensedRequiresInteger ? '1' : '0.01'}
                inputMode={dispensedRequiresInteger ? 'numeric' : 'decimal'}
                min={dispensedRequiresInteger ? '1' : '0.01'}
                className="regmod-currency-input"
                placeholder="0"
                value={amountBsS}
                onChange={(e) => setAmountBsS(e.target.value)}
                onKeyDown={handleKeyDown}
                required
                aria-describedby="cash-advance-amount-help"
                data-autofocus=""
              />
            </div>
            <small id="cash-advance-amount-help" className="regmod-help">
              {dispensedRequiresInteger
                ? 'Solo números enteros sin decimales (ej. 10, 50, 100).'
                : 'Puede incluir centavos (ej. 10,50).'}
            </small>
          </div>

          <div className="regmod-field">
            <label className="regmod-field-label" htmlFor="cash-advance-charge-method">
              {hasPhysicalMethods ? '3' : '2'}. Método de cobro al cliente (Solo electrónico) *
            </label>
            <select
              id="cash-advance-charge-method"
              className="regmod-select"
              value={selectedMethodId}
              onChange={(e) => setSelectedMethodId(e.target.value)}
              required
            >
              {paymentMethods.map((m) => (
                <option key={m.id} value={m.id}>
                  {m.name}
                </option>
              ))}
            </select>
          </div>

          <div className="regmod-summary">
            <div className="regmod-summary-title">Resumen financiero</div>

            <div className="regmod-summary-row regmod-summary-row--negative">
              <span>Salida de efectivo de caja:</span>
              <span>-{formatDispensed(numRequested)}</span>
            </div>

            <div className="regmod-summary-row regmod-summary-row--positive">
              <span>{commissionLabel}</span>
              <span>{hasResolvedCommission ? `+${formatSecondary(commissionBsS)}` : '—'}</span>
            </div>

            <div className="regmod-summary-divider" />

            <div className="regmod-summary-total">
              <span>Total a cobrar al cliente</span>
              <span className="regmod-summary-total-value">
                {hasResolvedCommission ? formatSecondary(totalChargedBsS) : '—'}
                {isDual && hasResolvedCommission && (
                  <span className="regmod-summary-total-usd">{formatPrimary(totalChargedUsd)}</span>
                )}
              </span>
            </div>
          </div>
        </form>
      )}
    </Modal>
  );
}
