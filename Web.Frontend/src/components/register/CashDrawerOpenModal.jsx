import { useEffect, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import AtmAmountInput from '../ui/AtmAmountInput';
import { Vault, Loader2, AlertCircle, Info } from 'lucide-react';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode, normalizeCurrencyCode } from '../../utils/monetaryProfile';
import { createIdempotentAttemptHolder } from '../../utils/idempotency.js';
import { openCashDrawerSession } from '../../services/pettyCashApi';
import { getActivePaymentMethods } from '../../services/paymentApi';
import {
  buildCashDrawerOpenMethodBreakdown,
  buildCashDrawerOpenPayload,
  profileIncludesCurrency,
  resolveLocalCurrencyProfile,
  validateCashDrawerOpenDraft,
} from './registerFormLogic';
import './RegisterModals.css';
import './PettyCashModals.css';
import './CashFlowModals.css';

export const CASH_DRAWER_OPEN_TITLE = 'Apertura de caja';

/**
 * 8.201 (S1): apertura manual de la sesión con fondo inicial segregado por moneda. El backend
 * persiste `openingBalanceUsd` y el rollover lo transfiere al turno siguiente. El auto-alta
 * existente (al primer cobro) no cambia: este modal es solo para la apertura explícita.
 */
export default function CashDrawerOpenModal({
  isOpen,
  onClose,
  exchangeRate,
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

  const [localAmount, setLocalAmount] = useState(0);
  const [usdAmount, setUsdAmount] = useState(0);
  const [physicalMethods, setPhysicalMethods] = useState([]);
  const [methodAmounts, setMethodAmounts] = useState({});
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const idempotencyHolderRef = useRef(null);
  if (!idempotencyHolderRef.current) {
    idempotencyHolderRef.current = createIdempotentAttemptHolder();
  }

  useEffect(() => {
    if (!isOpen) {
      idempotencyHolderRef.current.reset();
      return undefined;
    }
    setLocalAmount(0);
    setUsdAmount(0);
    setLoading(false);
    setError('');

    let cancelled = false;
    getActivePaymentMethods()
      .then((methods) => {
        if (cancelled) return;
        const rows = (methods || []).filter((method) =>
          method.isCash
          && method.isActive !== false
          && method.isDeleted !== true
          && (!method.currency || profileIncludesCurrency(profile, method.currency)));
        setPhysicalMethods(rows);
        setMethodAmounts(Object.fromEntries(rows.map((method) => [method.id, 0])));
      })
      .catch((err) => {
        if (!cancelled) console.warn('[CashDrawerOpen] No se pudieron cargar los métodos físicos:', err);
      });

    return () => {
      cancelled = true;
    };
  }, [isOpen, profile]);

  const hasPhysicalMethods = physicalMethods.length > 0;
  const hasRate = Number(exchangeRate) > 0;
  const displayedLocalAmount = hasPhysicalMethods
    ? physicalMethods.reduce((sum, method) => (
      methodCurrencyCode(method) === localCurrencyCode
        ? sum + (Number(methodAmounts[method.id]) || 0)
        : sum
    ), 0)
    : Number(localAmount) || 0;

  function methodCurrencyCode(method) {
    return normalizeCurrencyCode(method?.currency) || localCurrencyCode;
  }

  function methodLabel(method) {
    return displayCurrencyCode(methodCurrencyCode(method));
  }

  async function handleSubmit(event) {
    event.preventDefault();
    setError('');

    let openingLocal = Number(localAmount) || 0;
    let openingUsd = Number(usdAmount) || 0;
    let methodBalances = null;

    if (hasPhysicalMethods) {
      const breakdown = buildCashDrawerOpenMethodBreakdown({
        methods: physicalMethods,
        amounts: methodAmounts,
        localCurrencyCode,
      });
      if (breakdown.error) {
        setError(breakdown.error);
        return;
      }

      openingLocal = breakdown.openingBalanceLocal;
      openingUsd = breakdown.openingBalanceUsd;
      methodBalances = breakdown.methodBalances;
    }

    const validation = validateCashDrawerOpenDraft({
      openingBalanceLocal: openingLocal,
      openingBalanceUsd: openingUsd,
      currentExchangeRate: exchangeRate,
      localCurrencyLabel,
      usdCurrencyLabel,
    });
    if (validation) {
      setError(validation);
      return;
    }

    setLoading(true);
    try {
      const payload = buildCashDrawerOpenPayload({
        openingBalanceLocal: openingLocal,
        openingBalanceUsd: openingUsd,
        currentExchangeRate: exchangeRate,
      });
      if (methodBalances?.length) {
        payload.methodBalances = methodBalances;
      }
      const signature = JSON.stringify(payload);
      const result = await openCashDrawerSession(payload, {
        idempotencyKey: idempotencyHolderRef.current.getKey(signature),
      });
      idempotencyHolderRef.current.reset();
      onSuccess?.(result);
      onClose?.();
    } catch (err) {
      console.error('Error abriendo la sesión de caja:', err);
      setError(err?.message || 'No se pudo abrir la sesión de caja.');
    } finally {
      setLoading(false);
    }
  }

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      title={CASH_DRAWER_OPEN_TITLE}
      maxWidth="520px"
      icon={<Vault size={17} />}
      iconTone="primary"
      headerExtra={isDual && hasRate ? (
        <span className="modal-header-pill cf-header-pill">
          Tasa: {formatSecondary(exchangeRate)} / {primaryCurrencyLabel}
        </span>
      ) : null}
      footer={(
        <>
          <button type="button" className="cf-btn cf-btn--secondary" onClick={onClose} disabled={loading}>
            Cancelar
          </button>
          <button
            type="submit"
            form="cash-drawer-open-form"
            className="cf-btn cf-btn--primary"
            disabled={loading || !hasRate}
            data-testid="cash-drawer-open-submit"
          >
            {loading && <Loader2 size={15} className="animate-spin" />}
            Abrir caja
          </button>
        </>
      )}
    >
      <form id="cash-drawer-open-form" onSubmit={handleSubmit} className="cf-form">
        {error && (
          <div className="cf-error" role="alert">
            <AlertCircle size={16} />
            <span>{error}</span>
          </div>
        )}

        <div className="cf-info-strip">
          <Info size={14} aria-hidden="true" />
          <span>
            {isDual
              ? `Declare el fondo físico de cada gaveta (${localCurrencyLabel} y ${usdCurrencyLabel}). El fondo ${usdCurrencyLabel} queda segregado y se transfiere automáticamente al siguiente turno.`
              : `Declare el fondo físico de la gaveta ${localCurrencyLabel}. El fondo se transfiere automáticamente al siguiente turno.`}
          </span>
        </div>

        {hasPhysicalMethods ? (
          <div className="cf-grid-1">
            {physicalMethods.map((method, index) => (
              <div className="cf-field" key={method.id}>
                <label className="cf-label" htmlFor={`cash-drawer-open-method-${method.id}`}>
                  Fondo inicial {methodLabel(method)} — {method.name} *
                </label>
                <div className="cf-currency-field cf-currency-field--split">
                  <AtmAmountInput
                    id={`cash-drawer-open-method-${method.id}`}
                    value={methodAmounts[method.id] ?? 0}
                    onChange={(numeric) => setMethodAmounts((current) => ({ ...current, [method.id]: numeric }))}
                    currency={methodCurrencyCode(method)}
                    prefix={symbolFor(methodCurrencyCode(method)) || methodLabel(method)}
                    placeholder="0,00"
                    disabled={loading}
                    data-autofocus={index === 0 ? '' : undefined}
                  />
                </div>
              </div>
            ))}
          </div>
        ) : (
          <div className={isDual ? 'cf-grid-2' : undefined}>
            <div className="cf-field">
              <label className="cf-label" htmlFor="cash-drawer-open-local">
                Fondo inicial {localCurrencyLabel} *
              </label>
              <div className="cf-currency-field cf-currency-field--split">
                <AtmAmountInput
                  id="cash-drawer-open-local"
                  value={localAmount}
                  onChange={(numeric) => setLocalAmount(numeric)}
                  currency={localCurrencyCode}
                  prefix={localCurrencySymbol}
                  placeholder="0,00"
                  disabled={loading}
                  data-autofocus=""
                />
              </div>
            </div>

            {isDual && (
              <div className="cf-field">
                <label className="cf-label" htmlFor="cash-drawer-open-usd">
                  Fondo inicial {usdCurrencyLabel} *
                </label>
                <div className="cf-currency-field cf-currency-field--split">
                  <AtmAmountInput
                    id="cash-drawer-open-usd"
                    value={usdAmount}
                    onChange={(numeric) => setUsdAmount(numeric)}
                    currency="USD"
                    prefix={usdCurrencySymbol}
                    placeholder="0,00"
                    disabled={loading}
                  />
                </div>
              </div>
            )}
          </div>
        )}

        {isDual && (
          <div className="cf-summary" data-testid="cash-drawer-open-equivalence">
            <span>Equivalente {usdCurrencyLabel} del fondo local</span>
            <span className="cf-summary-value">
              {hasRate ? formatPrimary(displayedLocalAmount / Number(exchangeRate)) : '—'}
            </span>
          </div>
        )}
      </form>
    </Modal>
  );
}
