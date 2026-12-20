import { useEffect, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import { ArrowDownLeft, Loader2, AlertCircle, AlertTriangle } from 'lucide-react';
import { api } from '../../services/api';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { createCheckoutKeyHolder } from '../../utils/idempotency';
import { normalizePaymentReference, sanitizePaymentReferenceInput, validatePaymentReference } from '../../utils/paymentReference';
import { MONETARY_MODE_SINGLE } from '../../utils/monetaryProfile';
import {
  isCashTransactionDraftValid,
  resolveDefaultPhysicalPaymentMethod,
  resolveLocalCurrencyProfile,
} from './registerFormLogic';
import { resolveCashAmountRules } from '../checkout/PaymentForm';
import { sanitizeDecimalInput, sanitizeIntegerInput } from '../../utils/inputSanitizers';
import './RegisterModals.css';
import './CashFlowModals.css';

export default function CashInModal({ isOpen, onClose, sessionId, exchangeRate, user, onSuccess }) {
  const { profile, mode, secondaryCurrencyCode } = useMonetaryProfile();
  const { code: localCurrencyCode, label: localCurrencyLabel, symbol: localCurrencySymbol } = resolveLocalCurrencyProfile(profile);
  const { requiresIntegerCash } = resolveCashAmountRules({ mode, secondaryCurrencyCode });
  const [amountBsS, setAmountBsS] = useState('');
  const [reason, setReason] = useState('');
  const [reference, setReference] = useState('');
  const [defaultMethod, setDefaultMethod] = useState(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  // 8.149 (SRE-02): clave estable mientras dura el intento de transaccion; se resetea al
  // cerrar el modal para que la proxima transaccion genere una clave nueva.
  const cashKeyHolderRef = useRef(null);
  if (!cashKeyHolderRef.current) {
    cashKeyHolderRef.current = createCheckoutKeyHolder();
  }
  const isSingleMode = mode === MONETARY_MODE_SINGLE;
  const effectiveExchangeRate = isSingleMode ? 1 : Number(exchangeRate);
  const hasRate = effectiveExchangeRate > 0;
  const referenceRequired = Boolean(defaultMethod?.requiresReference);
  const referenceError = validatePaymentReference(defaultMethod, reference);

  useEffect(() => {
    if (!isOpen) return undefined;
    let cancelled = false;
    getActivePaymentMethods()
      .then((methods) => {
        if (!cancelled) setDefaultMethod(resolveDefaultPhysicalPaymentMethod(methods, localCurrencyCode));
      })
      .catch(() => {
        if (!cancelled) setDefaultMethod(null);
      });
    return () => { cancelled = true; };
  }, [isOpen, localCurrencyCode]);

  const handleClose = () => {
    cashKeyHolderRef.current.reset();
    setAmountBsS('');
    setReason('');
    setReference('');
    setError('');
    onClose();
  };

  const handleKeyDown = (e) => {
    const blocked = requiresIntegerCash ? ['.', ',', 'e', 'E', '+', '-'] : ['e', 'E', '+', '-'];
    if (blocked.includes(e.key)) {
      e.preventDefault();
    }
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    setError('');

    if (!sessionId) {
      setError('No se detectó una sesión de caja activa. Por favor actualice la página.');
      return;
    }

    if (!hasRate) {
      setError('No hay una tasa de cambio vigente. Sincronice o configure la tasa antes de continuar.');
      return;
    }

    const numAmount = parseFloat(amountBsS);
    if (isNaN(numAmount) || numAmount <= 0) {
      setError('Ingrese un monto válido mayor a cero.');
      return;
    }

    if (requiresIntegerCash && (!Number.isInteger(numAmount) || numAmount % 1 !== 0)) {
      setError(`El monto de efectivo en ${localCurrencyLabel} debe ser un número entero estrictamente sin decimales.`);
      return;
    }

    const normalizedReference = normalizePaymentReference(reference);
    const referenceValidationError = validatePaymentReference(defaultMethod, normalizedReference);
    if (referenceValidationError) {
      setError(referenceValidationError);
      return;
    }

    const cleanReason = (reason.trim() || 'Ingreso de Caja').slice(0, 40).trim();
    const userName = user?.name || user?.fullName || 'Admin';
    const formattedDescription = `${cleanReason} - ${userName}`;

    setLoading(true);
    try {
      await api.post('/api/cashdrawer/transaction', {
        sessionId,
        amountLocal: numAmount,
        type: 0, // Income
        source: 5, // CashIn
        description: formattedDescription,
        exchangeRate: effectiveExchangeRate,
        ...(normalizedReference ? { referenceNumber: normalizedReference } : {}),
      }, {
        headers: {
          'Idempotency-Key': cashKeyHolderRef.current.getOrCreateKey(),
        },
      });

      handleClose();
      if (onSuccess) onSuccess();
    } catch (err) {
      console.error('Error en CASH IN:', err);
      setError(typeof err === 'string' ? err : err.message || 'Error al procesar el ingreso de efectivo.');
    } finally {
      setLoading(false);
    }
  };

  const charCount = reason.length;
  const auditUserName = user?.name || user?.fullName || 'Admin';
  const auditReason = (reason.trim() || 'Ingreso de Caja').slice(0, 40);
  const canSubmit = isCashTransactionDraftValid({ amountText: amountBsS, reason, requiresIntegerCash })
    && hasRate
    && !referenceError;

  return (
    <Modal
      isOpen={isOpen}
      onClose={handleClose}
      title="Ingreso de efectivo a caja"
      maxWidth="480px"
      icon={<ArrowDownLeft size={17} />}
      iconTone="emerald"
      headerExtra={<span className="modal-header-pill cf-header-pill">Cash In</span>}
      footer={(
        <>
          <button type="button" className="cf-btn cf-btn--secondary" onClick={handleClose} disabled={loading}>
            Cancelar
          </button>
          <button
            type="submit"
            form="cash-in-form"
            className="cf-btn cf-btn--income"
            disabled={loading || !canSubmit}
            data-testid="cash-in-submit"
          >
            {loading && <Loader2 size={15} className="animate-spin" />}
            Confirmar ingreso
          </button>
        </>
      )}
    >
      <form id="cash-in-form" onSubmit={handleSubmit} className="cf-form">
        {isOpen && !hasRate && (
          <div className="regmod-alert regmod-alert--warning" role="alert" data-testid="cash-in-missing-rate">
            <AlertTriangle size={16} />
            <span>No hay una tasa de cambio vigente cargada. Sincronice o configure la tasa antes de registrar un ingreso.</span>
          </div>
        )}

        {error && (
          <div className="cf-error" role="alert">
            <AlertCircle size={16} />
            <span>{error}</span>
          </div>
        )}

        <div className="cf-field">
          <label className="cf-label" htmlFor="cash-in-amount">
            Monto a ingresar *
          </label>
          <div className="cf-amount-wrap">
            <span className="cf-amount-prefix" aria-hidden="true">{localCurrencySymbol}</span>
            <input
              id="cash-in-amount"
              type="text"
              inputMode={requiresIntegerCash ? 'numeric' : 'decimal'}
              maxLength={requiresIntegerCash ? 12 : 15}
              className="cf-amount-input"
              placeholder="0"
              value={amountBsS}
              onChange={(e) => setAmountBsS(requiresIntegerCash
                ? sanitizeIntegerInput(e.target.value)
                : sanitizeDecimalInput(e.target.value))}
              onPaste={(e) => {
                e.preventDefault();
                const pasted = e.clipboardData?.getData('text') ?? '';
                setAmountBsS(requiresIntegerCash
                  ? sanitizeIntegerInput(pasted)
                  : sanitizeDecimalInput(pasted));
              }}
              onKeyDown={handleKeyDown}
              required
              data-autofocus=""
            />
          </div>
          <p className="cf-hint">
            {requiresIntegerCash
              ? 'Solo números enteros sin decimales (ej. 10, 50, 100)'
              : 'Puede incluir centavos cuando la moneda local los admite (ej. 10,50)'}
          </p>
        </div>

        <div className="cf-field">
          <label className="cf-label" htmlFor="cash-in-reference">
            Referencia {referenceRequired ? '*' : '(opcional)'}
          </label>
          <input
            id="cash-in-reference"
            type="text"
            className="cf-text-input"
            placeholder={referenceRequired ? 'N° de referencia requerido (mín. 5)' : 'N° de comprobante (opcional)'}
            maxLength={100}
            value={reference}
            onChange={(e) => {
              setReference(sanitizePaymentReferenceInput(e.target.value));
              if (error) setError('');
            }}
            aria-required={referenceRequired ? 'true' : undefined}
          />
          {referenceRequired && referenceError && (
            <small className="regmod-help regmod-help--error" role="alert">
              {referenceError}
            </small>
          )}
        </div>

        <div className="cf-field">
          <div className="cf-label-row">
            <label className="cf-label" htmlFor="cash-in-reason">
              Concepto / Descripción *
            </label>
            <span className={`cf-counter${charCount >= 40 ? ' cf-counter--limit' : ''}`}>
              {charCount} / 40
            </span>
          </div>
          <input
            id="cash-in-reason"
            type="text"
            className="cf-text-input"
            placeholder="Ej. Reposición de cambio"
            maxLength={40}
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            required
          />
          <div className="cf-audit-strip" data-testid="cash-in-audit">
            Se registrará como: "{auditReason} - {auditUserName}"
          </div>
        </div>
      </form>
    </Modal>
  );
}
