import { useEffect, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import AtmAmountInput from '../ui/AtmAmountInput';
import { ReceiptText, Loader2, AlertCircle, ShieldAlert } from 'lucide-react';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../../utils/monetaryProfile';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { normalizePaymentReference, sanitizePaymentReferenceInput, validatePaymentReference } from '../../utils/paymentReference';
import { useAuthorization } from '../authorization/AuthorizationProvider';
import { createCheckoutKeyHolder } from '../../utils/idempotency';
import {
  PETTY_CASH_CATEGORY_OPTIONS,
  PettyCashCurrency,
  registerPettyCashExpense,
} from '../../services/pettyCashApi';
import {
  getWebTerminalLabel,
  submitPettyCashWithAuthorization,
} from '../../services/pettyCashAuthorization';
import {
  computePettyCashEquivalent,
  isPettyCashExpenseDraftComplete,
  profileIncludesCurrency,
  resolveDefaultPhysicalPaymentMethod,
  resolveLocalCurrencyProfile,
  validatePettyCashDraft,
} from './registerFormLogic';
import './RegisterModals.css';
import './PettyCashModals.css';

/**
 * T5 (Paso 13 / 8.188, S1/S4) + residual 3: registro de un egreso de caja chica. El operador elige
 * la divisa física, captura el nominal y ve la equivalencia dual a la tasa vigente; el servidor
 * resuelve la tasa BCV, el snapshot bimonetario y la liquidez. Ante el 403 de autorización se abre
 * el diálogo de espera con el contexto exacto del servidor y, al aprobarse, se reintenta UNA vez
 * con X-Authorization-Token y la MISMA Idempotency-Key del intento original (sin reintentos ciegos).
 */
export default function PettyCashExpenseModal({
  isOpen,
  onClose,
  sessionId,
  exchangeRate,
  role,
  onSuccess,
}) {
  const {
    profile,
    primaryCurrencyCode,
    formatPrimary,
    formatSecondary,
    symbolFor,
  } = useMonetaryProfile();
  const { isDual, code: localCurrencyCode, label: localCurrencyLabel } = resolveLocalCurrencyProfile(profile);
  const localCurrencySymbol = symbolFor(localCurrencyCode) || localCurrencyLabel;
  const primaryCurrencyLabel = displayCurrencyCode(primaryCurrencyCode);
  const usdCurrencyLabel = displayCurrencyCode('USD');
  const usdCurrencySymbol = symbolFor('USD') || usdCurrencyLabel;
  const showUsdOption = isDual && profileIncludesCurrency(profile, 'USD');
  const currencyOptions = [
    { value: PettyCashCurrency.BsS, label: `${localCurrencySymbol} (moneda local)` },
    ...(showUsdOption
      ? [{ value: PettyCashCurrency.Usd, label: `${usdCurrencySymbol} (${usdCurrencyLabel})` }]
      : []),
  ];

  const { startWait } = useAuthorization();
  const [currency, setCurrency] = useState(PettyCashCurrency.BsS);
  const [amount, setAmount] = useState(0);
  const [category, setCategory] = useState('');
  const [concept, setConcept] = useState('');
  const [beneficiary, setBeneficiary] = useState('');
  const [referenceNumber, setReferenceNumber] = useState('');
  const [activeMethods, setActiveMethods] = useState([]);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [authorizationMessage, setAuthorizationMessage] = useState('');

  // La clave es estable mientras dura el intento (reintento de red, reintento autorizado con el
  // token y reenvío del operador comparten la misma clave) y se resetea al abrir/cerrar el modal
  // y al registrar con éxito para la próxima operación.
  const cashKeyHolderRef = useRef(null);
  if (!cashKeyHolderRef.current) {
    cashKeyHolderRef.current = createCheckoutKeyHolder();
  }

  useEffect(() => {
    if (!isOpen) return;
    cashKeyHolderRef.current.reset();
    setCurrency(PettyCashCurrency.BsS);
    setAmount(0);
    setCategory('');
    setConcept('');
    setBeneficiary('');
    setReferenceNumber('');
    setLoading(false);
    setError('');
    setAuthorizationMessage('');
  }, [isOpen]);

  // Un cambio de perfil a Single mientras el modal está abierto no puede dejar seleccionada una
  // divisa que ya no pertenece al régimen activo.
  useEffect(() => {
    if (!showUsdOption && currency === PettyCashCurrency.Usd) {
      setCurrency(PettyCashCurrency.BsS);
    }
  }, [showUsdOption, currency]);

  useEffect(() => {
    if (!isOpen) return undefined;
    let cancelled = false;
    getActivePaymentMethods()
      .then((methods) => {
        if (!cancelled) setActiveMethods(methods || []);
      })
      .catch(() => {
        if (!cancelled) setActiveMethods([]);
      });
    return () => { cancelled = true; };
  }, [isOpen]);

  const isUsd = currency === PettyCashCurrency.Usd;
  const hasRate = Number(exchangeRate) > 0;
  const equivalent = computePettyCashEquivalent({ currency, amount, exchangeRate });
  const referenceMethod = resolveDefaultPhysicalPaymentMethod(
    activeMethods,
    isUsd ? 'USD' : localCurrencyCode
  );
  const referenceRequired = Boolean(referenceMethod?.requiresReference);
  const paymentReferenceError = validatePaymentReference(referenceMethod, referenceNumber);

  const equivalentDisplay = !hasRate
    ? 'Configure la tasa de cambio vigente.'
    : (isUsd ? `≈ ${formatSecondary(equivalent.bsS)}` : `≈ ${formatPrimary(equivalent.usd)}`);
  const equivalentIsZero = !hasRate || !(isUsd ? equivalent.bsS : equivalent.usd);
  const canSubmit = isPettyCashExpenseDraftComplete({
    amount,
    category,
    concept,
    beneficiary,
    referenceNumber,
    referenceRequired,
  }) && !paymentReferenceError;

  const ratePill = isDual && hasRate ? (
    <span className="modal-header-pill">
      Tasa: {formatSecondary(exchangeRate)} / {primaryCurrencyLabel}
    </span>
  ) : null;

  function handleClose() {
    cashKeyHolderRef.current.reset();
    onClose?.();
  }

  async function handleSubmit(event) {
    event.preventDefault();
    setError('');
    setAuthorizationMessage('');

    if (!sessionId) {
      setError('No se detectó una sesión de caja activa. Por favor actualice la página.');
      return;
    }

    const validation = validatePettyCashDraft({
      exchangeRate,
      amount,
      category,
      concept,
      beneficiary,
      referenceNumber,
      referenceRequired,
    });
    if (validation) {
      const referenceValidation = validation === 'Ingrese la referencia del comprobante.';
      setError(referenceValidation && referenceRequired && paymentReferenceError
        ? paymentReferenceError
        : validation);
      return;
    }
    if (paymentReferenceError) {
      setError(paymentReferenceError);
      return;
    }

    setLoading(true);
    try {
      // Intento inicial sin token; el 403 del contrato abre la espera y el reintento autorizado
      // (una única vez) lo compone el servicio de caja chica.
      const outcome = await submitPettyCashWithAuthorization({
        submit: (options) => registerPettyCashExpense({
          currency,
          amount,
          category: Number(category),
          concept,
          beneficiary,
          referenceNumber: normalizePaymentReference(referenceNumber),
        }, options),
        startWait,
        getIdempotencyKey: () => cashKeyHolderRef.current.getOrCreateKey(),
        terminal: getWebTerminalLabel(),
        formatBsS: formatSecondary,
        formatUSD: formatPrimary,
      });

      if (!outcome.ok) {
        setAuthorizationMessage(outcome.message);
        return;
      }

      cashKeyHolderRef.current.reset();
      onSuccess?.(outcome.result);
      handleClose();
    } catch (err) {
      console.error('Error registrando el gasto de caja chica:', err);
      setError(err?.message || 'No se pudo registrar el gasto de caja chica.');
    } finally {
      setLoading(false);
    }
  }

  const footer = (
    <div className="pcm-footer-content">
      <span className="regmod-help">Los campos con * son obligatorios.</span>
      <div className="pcm-footer-actions">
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
          form="petty-cash-expense-form"
          className="regmod-btn regmod-btn--primary"
          disabled={loading || !canSubmit}
          data-testid="petty-cash-expense-submit"
        >
          {loading && <Loader2 size={16} className="animate-spin" />}
          Confirmar gasto
        </button>
      </div>
    </div>
  );

  return (
    <Modal
      isOpen={isOpen}
      onClose={handleClose}
      title="Registrar gasto de caja chica"
      maxWidth="560px"
      icon={<ReceiptText size={17} />}
      headerExtra={ratePill}
      footer={footer}
    >
      <form id="petty-cash-expense-form" onSubmit={handleSubmit} className="pcm-form">
        {error && (
          <div className="regmod-alert regmod-alert--danger" role="alert">
            <AlertCircle size={16} />
            <span>{error}</span>
          </div>
        )}

        {authorizationMessage && (
          <div className="regmod-alert regmod-alert--warning" role="alert">
            <ShieldAlert size={16} />
            <span>{authorizationMessage}</span>
          </div>
        )}

        {role === 'Cashier' && (
          <div className="regmod-alert regmod-alert--warning">
            <ShieldAlert size={16} />
            <span>
              El registro de caja chica iniciado por un cajero requiere autorización de un Administrador
              o Supervisor. Al confirmar se abrirá la espera de autorización y el gasto se completará
              cuando la solicitud sea aprobada.
            </span>
          </div>
        )}

        <div className="pcm-grid">
          <div className="pcm-field">
            <label className="regmod-field-label" htmlFor="petty-cash-currency">Moneda de extracción física *</label>
            <select
              id="petty-cash-currency"
              className="pcm-select"
              value={currency}
              onChange={(e) => setCurrency(Number(e.target.value))}
              disabled={loading}
            >
              {currencyOptions.map((option) => (
                <option key={option.value} value={option.value}>{option.label}</option>
              ))}
            </select>
          </div>

          <div className="pcm-field">
            <label className="regmod-field-label" htmlFor="petty-cash-amount">
              Monto ({isUsd ? usdCurrencyLabel : localCurrencyLabel}) *
            </label>
            <div className="pcm-currency-field">
              <AtmAmountInput
                id="petty-cash-amount"
                value={amount}
                onChange={(numeric) => setAmount(numeric)}
                currency={isUsd ? 'USD' : localCurrencyCode}
                prefix={isUsd ? usdCurrencySymbol : localCurrencySymbol}
                disabled={loading}
                data-autofocus
              />
            </div>
          </div>
        </div>

        <div className="pcm-field">
          <label className="regmod-field-label" htmlFor="petty-cash-category">Categoría operativa *</label>
          <select
            id="petty-cash-category"
            className="pcm-select"
            value={category}
            onChange={(e) => setCategory(e.target.value === '' ? '' : Number(e.target.value))}
            disabled={loading}
          >
            <option value="">Seleccione la categoría...</option>
            {PETTY_CASH_CATEGORY_OPTIONS.map((option) => (
              <option key={option.value} value={option.value}>{option.label}</option>
            ))}
          </select>
        </div>

        <div className="pcm-field">
          <div className="pcm-label-row">
            <label className="regmod-field-label" htmlFor="petty-cash-concept">Concepto del gasto *</label>
            <span className="pcm-counter">{concept.length} / 500</span>
          </div>
          <input
            id="petty-cash-concept"
            type="text"
            className="pcm-input"
            placeholder="Ej. Compra de jabón y desinfectante para el área de caja"
            maxLength={500}
            value={concept}
            onChange={(e) => setConcept(e.target.value)}
            disabled={loading}
          />
        </div>

        <div className="pcm-grid">
          <div className="pcm-field">
            <div className="pcm-label-row">
              <label className="regmod-field-label" htmlFor="petty-cash-beneficiary">Beneficiario o proveedor *</label>
              <span className="pcm-counter">{beneficiary.length} / 150</span>
            </div>
            <input
              id="petty-cash-beneficiary"
              type="text"
              className="pcm-input"
              placeholder="Ej. Limpieza Total C.A."
              maxLength={150}
              value={beneficiary}
              onChange={(e) => setBeneficiary(e.target.value)}
              disabled={loading}
            />
          </div>

          <div className="pcm-field">
            <div className="pcm-label-row">
              <label className="regmod-field-label" htmlFor="petty-cash-reference">
                Referencia del comprobante {referenceRequired ? '*' : '(opcional)'}
              </label>
              <span className="pcm-counter">{referenceNumber.length} / 100</span>
            </div>
            <input
              id="petty-cash-reference"
              type="text"
              className="pcm-input"
              placeholder={referenceRequired ? 'N° de referencia requerido (mín. 5)' : 'Ej. FAC-00123 (opcional)'}
              maxLength={100}
              value={referenceNumber}
              onChange={(e) => {
                setReferenceNumber(sanitizePaymentReferenceInput(e.target.value));
                if (error) setError('');
              }}
              disabled={loading}
              aria-required={referenceRequired ? 'true' : undefined}
            />
            {referenceRequired && paymentReferenceError && (
              <small className="regmod-help regmod-help--error" role="alert">
                {paymentReferenceError}
              </small>
            )}
          </div>
        </div>

        {isDual ? (
          <div className="pcm-summary-bar">
            <span className="pcm-summary-main">
              <span className="pcm-summary-label">Equivalente estimado</span>
              <span className={`pcm-summary-value${equivalentIsZero ? '' : ' pcm-summary-value--active'}`}>
                {equivalentDisplay}
              </span>
            </span>
            <span className="pcm-summary-note">El servidor valida la liquidez de la gaveta al confirmar.</span>
          </div>
        ) : (
          <p className="text-muted text-xs">
            El servidor fija el snapshot monetario definitivo y valida la liquidez de la gaveta {localCurrencyLabel} al confirmar.
          </p>
        )}
      </form>
    </Modal>
  );
}
