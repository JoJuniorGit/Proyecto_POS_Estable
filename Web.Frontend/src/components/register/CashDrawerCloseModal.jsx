import { useEffect, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import { Lock, Loader2, AlertCircle, ShieldAlert } from 'lucide-react';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../../utils/monetaryProfile';
import { amountToCents, formatAmount } from '../../utils/formatters';
import { createIdempotentAttemptHolder } from '../../utils/idempotency.js';
import { closeCashDrawerSession } from '../../services/pettyCashApi';
import {
  formatPhysicalMethodAmount,
  formatPhysicalMethodLabel,
  resolvePhysicalMethodBalance,
} from '../../services/cashDrawerApi';
import {
  buildCashDrawerClosePayload,
  canCloseCashDrawerSession,
  resolveLocalCurrencyProfile,
  validateCashDrawerCloseDraft,
} from './registerFormLogic';
import { normalizeRole } from '../../navigation/roleViews';
import './RegisterModals.css';
import './PettyCashModals.css';

export const CASH_DRAWER_CLOSE_TITLE = 'Cierre de caja';

function sanitizeAmountText(rawValue) {
  return String(rawValue ?? '').replace(/[^\d.,]/g, '');
}

function formatInitialCount(value) {
  const numeric = Number(value) || 0;
  return numeric > 0 ? formatAmount(numeric, undefined, 2) : '';
}

/**
 * T5 (Paso 13 / 8.188, S2): arqueo y cierre de la sesión de caja con conteo USD opcional.
 * Paridad WPF: el conteo Bs.S es obligatorio, el USD es opcional y su ausencia conserva el
 * contrato previo del cierre (actualClosingBalanceUsd null). El cierre diario (Reporte Z) se
 * procesa por su propio flujo; acá solo se cierra la sesión/gaveta.
 */
export default function CashDrawerCloseModal({
  isOpen,
  onClose,
  sessionId = null,
  exchangeRate,
  expectedCashBsS = 0,
  expectedCashUsd = null,
  physicalMethodBalances = [],
  role,
  user = null,
  onSuccess,
}) {
  const {
    profile,
    primaryCurrencyCode,
    formatPrimary,
    formatSecondary,
    symbolFor,
  } = useMonetaryProfile();
  const { isDual, label: localCurrencyLabel, symbol: localCurrencySymbol } = resolveLocalCurrencyProfile(profile);
  const primaryCurrencyLabel = displayCurrencyCode(primaryCurrencyCode);
  const usdCurrencyLabel = displayCurrencyCode('USD');
  const usdCurrencySymbol = symbolFor('USD') || usdCurrencyLabel;

  const [localText, setLocalText] = useState('');
  const [usdText, setUsdText] = useState('');
  const [nextOpeningFundLocalText, setNextOpeningFundLocalText] = useState('');
  const [nextOpeningFundUsdText, setNextOpeningFundUsdText] = useState('');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const idempotencyHolderRef = useRef(null);
  const submitLockRef = useRef(false);
  const wasOpenRef = useRef(false);
  if (!idempotencyHolderRef.current) {
    idempotencyHolderRef.current = createIdempotentAttemptHolder();
  }

  // S1: manual drawer close is Admin/Manager only. Cashier is denied defensively here even
  // when a stale profile carries canCloseCashDrawer; Cashier closes via Daily Closure.
  const closeUser = user ?? (role ? { role } : null);
  const closeRole = normalizeRole(closeUser?.role);
  const isAllowed = closeRole !== 'Cashier' && canCloseCashDrawerSession(closeUser);
  // Model A (S1): theoretical balances stay Admin-only even for a flagged closer.
  const isAdmin = normalizeRole(closeUser?.role) === 'Admin';
  const hasTheoreticalUsd = expectedCashUsd !== null && expectedCashUsd !== undefined;
  const methodRows = Array.isArray(physicalMethodBalances) ? physicalMethodBalances : [];

  useEffect(() => {
    // S13: reiniciar clave y monto SOLO al abrir el modal. Un update de expectedCashBsS por
    // SignalR mientras el cajero escribe o reintenta jamás debe borrar el conteo ni la clave.
    if (isOpen && !wasOpenRef.current) {
      setLocalText(formatInitialCount(expectedCashBsS));
      setUsdText('');
      setNextOpeningFundLocalText('');
      setNextOpeningFundUsdText('');
      setLoading(false);
      setError('');
      idempotencyHolderRef.current.reset();
    }
    wasOpenRef.current = isOpen;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isOpen]);

  function blurFormat(text, setter, parseOptions = { mode: 'local' }) {
    const trimmed = text.trim();
    if (!trimmed) {
      setter('');
      return;
    }
    setter(formatAmount(amountToCents(trimmed, parseOptions) / 100, undefined, 2));
  }

  async function handleSubmit(event) {
    event.preventDefault();
    if (submitLockRef.current) return;
    submitLockRef.current = true;
    try {
      setError('');

      if (!isAllowed) {
        setError('No tienes permiso para cerrar la sesión de caja. Solicita autorización a un Administrador.');
        return;
      }

      const localAmount = localText.trim() === '' ? '' : amountToCents(localText) / 100;
      const validation = validateCashDrawerCloseDraft({
        actualClosingBalanceLocal: localAmount,
        actualClosingBalanceUsd: usdText,
        nextOpeningFundLocal: nextOpeningFundLocalText,
        nextOpeningFundUsd: nextOpeningFundUsdText,
        localCurrencyLabel,
        usdCurrencyLabel,
      });
      if (validation) {
        setError(validation);
        return;
      }

      setLoading(true);
      try {
        const payload = buildCashDrawerClosePayload({
          actualClosingBalanceLocal: localAmount,
          actualClosingBalanceUsd: usdText,
          nextOpeningFundLocal: nextOpeningFundLocalText.trim() === ''
            ? ''
            : amountToCents(nextOpeningFundLocalText) / 100,
          nextOpeningFundUsd: nextOpeningFundUsdText.trim() === ''
            ? ''
            : amountToCents(nextOpeningFundUsdText, { mode: 'decimal' }) / 100,
          currentExchangeRate: exchangeRate,
          expectedSessionId: sessionId,
        });
        const result = await closeCashDrawerSession(payload, {
          idempotencyKey: idempotencyHolderRef.current.getKey(JSON.stringify(payload)),
        });
        idempotencyHolderRef.current.reset();
        onSuccess?.(result);
        onClose?.();
      } catch (err) {
        console.error('Error cerrando la sesión de caja:', err);
        setError(err?.message || 'No se pudo cerrar la sesión de caja.');
      } finally {
        setLoading(false);
      }
    } finally {
      submitLockRef.current = false;
    }
  }

  const ratePill = isDual && Number(exchangeRate) > 0 ? (
    <span className="modal-header-pill">
      Tasa: {formatSecondary(exchangeRate)} / {primaryCurrencyLabel}
    </span>
  ) : null;

  const footer = (
    <>
      <button
        type="button"
        className="regmod-btn regmod-btn--secondary"
        onClick={onClose}
        disabled={loading}
      >
        Cancelar
      </button>
      {isAllowed && (
        <button
          type="submit"
          form="cash-drawer-close-form"
          className="regmod-btn regmod-btn--primary"
          disabled={loading}
        >
          {loading && <Loader2 size={16} className="animate-spin" />}
          Confirmar cierre
        </button>
      )}
    </>
  );

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      title={CASH_DRAWER_CLOSE_TITLE}
      icon={<Lock size={17} />}
      headerExtra={ratePill}
      footer={footer}
      maxWidth="560px"
    >
      <form id="cash-drawer-close-form" onSubmit={handleSubmit} className="regmod-form">
        {error && (
          <div className="regmod-alert regmod-alert--danger" role="alert">
            <AlertCircle size={16} />
            <span>{error}</span>
          </div>
        )}

        {!isAllowed ? (
          <div className="regmod-alert regmod-alert--warning" role="alert">
            <ShieldAlert size={16} />
            <span>No tienes permiso para cerrar la sesión de caja. Solicita autorización a un Administrador.</span>
          </div>
        ) : (
          <>
            {isAdmin && (
            <div className="regmod-expected-strip">
              <div className="regmod-expected-card">
                <span className="regmod-expected-label">EFECTIVO ESPERADO {localCurrencyLabel}</span>
                <span className="regmod-expected-value">{formatSecondary(expectedCashBsS || 0)}</span>
              </div>
              {isDual && (
                <div className="regmod-expected-card">
                  <span className="regmod-expected-label">EFECTIVO ESPERADO {primaryCurrencyLabel}</span>
                  <span className="regmod-expected-value">
                    {hasTheoreticalUsd ? formatPrimary(expectedCashUsd) : 'No disponible'}
                  </span>
                </div>
              )}
            </div>
            )}

            {isAdmin && methodRows.length > 0 && (
              <div className="regmod-method-list">
                {methodRows.map((method) => (
                  <div
                    key={method.paymentMethodId ?? method.name}
                    className="regmod-method-row"
                  >
                    <span>{formatPhysicalMethodLabel(method)}</span>
                    <span className="regmod-method-amount">
                      {formatPhysicalMethodAmount(method, resolvePhysicalMethodBalance(method))}
                    </span>
                  </div>
                ))}
              </div>
            )}

            <div className={isDual ? 'regmod-fields-grid' : undefined}>
              <div className="regmod-field">
                <label className="regmod-field-label" htmlFor="cash-drawer-local-count">
                  Efectivo {localCurrencyLabel} contado *
                </label>
                <div className="regmod-currency-field">
                  <span className="regmod-currency-prefix" aria-hidden="true">{localCurrencySymbol}</span>
                  <input
                    id="cash-drawer-local-count"
                    className="regmod-currency-input"
                    type="text"
                    inputMode="decimal"
                    maxLength={18}
                    placeholder="0,00"
                    value={localText}
                    onChange={(e) => {
                      setLocalText(sanitizeAmountText(e.target.value));
                      if (error) setError('');
                    }}
                    onBlur={() => blurFormat(localText, setLocalText)}
                    onFocus={(e) => e.target.select()}
                    disabled={loading}
                    data-autofocus
                  />
                </div>
              </div>

              {isDual && (
                <div className="regmod-field">
                  <label className="regmod-field-label" htmlFor="cash-drawer-usd-count">
                    Efectivo {usdCurrencyLabel} contado (opcional)
                  </label>
                  <div className="regmod-currency-field">
                    <span className="regmod-currency-prefix" aria-hidden="true">{usdCurrencySymbol}</span>
                    <input
                      id="cash-drawer-usd-count"
                      className="regmod-currency-input"
                      type="text"
                      inputMode="decimal"
                      maxLength={15}
                      placeholder="0,00"
                      value={usdText}
                      onChange={(e) => {
                        setUsdText(sanitizeAmountText(e.target.value));
                        if (error) setError('');
                      }}
                      onBlur={() => blurFormat(usdText, setUsdText, { mode: 'decimal' })}
                      disabled={loading}
                    />
                  </div>
                </div>
              )}
            </div>

            <div className={isDual ? 'regmod-fields-grid' : undefined}>
              <div className="regmod-field">
                <label className="regmod-field-label" htmlFor="cash-drawer-next-local-fund">
                  Fondo inicial siguiente turno ({localCurrencyLabel}) (opcional)
                </label>
                <div className="regmod-currency-field">
                  <span className="regmod-currency-prefix" aria-hidden="true">{localCurrencySymbol}</span>
                  <input
                    id="cash-drawer-next-local-fund"
                    className="regmod-currency-input"
                    type="text"
                    inputMode="decimal"
                    maxLength={18}
                    placeholder="0,00"
                    value={nextOpeningFundLocalText}
                    onChange={(e) => {
                      setNextOpeningFundLocalText(sanitizeAmountText(e.target.value));
                      if (error) setError('');
                    }}
                    onBlur={() => blurFormat(nextOpeningFundLocalText, setNextOpeningFundLocalText)}
                    disabled={loading}
                  />
                </div>
              </div>

              {isDual && (
                <div className="regmod-field">
                  <label className="regmod-field-label" htmlFor="cash-drawer-next-usd-fund">
                    Fondo inicial siguiente turno ({usdCurrencyLabel}) (opcional)
                  </label>
                  <div className="regmod-currency-field">
                    <span className="regmod-currency-prefix" aria-hidden="true">{usdCurrencySymbol}</span>
                    <input
                      id="cash-drawer-next-usd-fund"
                      className="regmod-currency-input"
                      type="text"
                      inputMode="decimal"
                      maxLength={15}
                      placeholder="0,00"
                      value={nextOpeningFundUsdText}
                      onChange={(e) => {
                        setNextOpeningFundUsdText(sanitizeAmountText(e.target.value));
                        if (error) setError('');
                      }}
                      onBlur={() => blurFormat(nextOpeningFundUsdText, setNextOpeningFundUsdText, { mode: 'decimal' })}
                      disabled={loading}
                    />
                  </div>
                </div>
              )}
            </div>

            <p className="regmod-note">
              Opcional: si el fondo inicial siguiente turno se deja vacío, la siguiente sesión conserva el comportamiento anterior; 0 la abre sin fondo inicial.
            </p>

            <p className="regmod-note">
              {isDual
                ? `El conteo en ${primaryCurrencyLabel} es opcional; si se deja vacío, el cierre se registra solo con moneda local. El Reporte Z se procesa desde Cierre Diario.`
                : 'El cierre se registra solo con moneda local. El Reporte Z se procesa desde Cierre Diario.'}
            </p>
          </>
        )}
      </form>
    </Modal>
  );
}
