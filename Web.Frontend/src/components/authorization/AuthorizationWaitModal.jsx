import { useEffect, useId, useRef, useState } from 'react';
import { Lock, ShieldAlert, Timer, User } from 'lucide-react';
import { registerOpenModal } from '../../utils/modalRegistry';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import {
  AUTHORIZATION_PHASES,
  AUTHORIZATION_STRINGS,
  deriveManualPriceAuthorizationPrices,
} from '../../services/authorizationFlow.js';
import {
  ManualPriceComparisonCard,
  buildManualPriceComparisonModel,
} from './AuthorizationNotifications.jsx';
import { getPettyCashCategoryLabel } from '../../services/pettyCashApi.js';
import { formatNumberEs } from '../../utils/formatters';
import './AuthorizationWaitModal.css';

function formatCountdown(totalSeconds) {
  const safe = Math.max(0, Math.floor(Number(totalSeconds) || 0));
  const minutes = String(Math.floor(safe / 60)).padStart(2, '0');
  const seconds = String(safe % 60).padStart(2, '0');
  return `${minutes}:${seconds}`;
}

/**
 * 8.150 (T7, design D7): modal bloqueante del flujo de espera. Recibe todo por props desde
 * AuthorizationProvider para poder validarse estructuralmente sin DOM (renderToString).
 */
export default function AuthorizationWaitModal({
  isOpen,
  phase = AUTHORIZATION_PHASES.WAITING,
  context = null,
  remainingSeconds = 0,
  reason = null,
  retryError = null,
  isLocalFormOpen = false,
  localError = null,
  isSubmitting = false,
  onOpenLocalForm,
  onCloseLocalForm,
  onLocalSubmit,
  onCancel,
  onRetry,
  onRetryExecution,
}) {
  const modalRef = useRef(null);
  const titleId = useId();
  const { profile: monetaryProfile, primaryCurrencySymbol } = useMonetaryProfile();
  const local = resolveLocalCurrencyProfile(monetaryProfile);
  const primaryLabel = displayCurrencyCode(monetaryProfile.primaryCurrencyCode) || 'USD';
  const localLabel = local.label || 'Bs.S';
  const localSymbol = local.symbol || localLabel;
  // Superficie bimonetaria ya derivada (base/nuevo) para la tarjeta comparativa. Aquí solo se
  // evita renderizar NaN/undefined cuando el contexto llega incompleto o con datos inválidos.
  const manualPrice = deriveManualPriceAuthorizationPrices(context ?? {});
  const comparison = buildManualPriceComparisonModel(context ?? {}, {
    isDual: local.isDual,
    primarySymbol: primaryCurrencySymbol,
    localSymbol,
  });
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');

  useEffect(() => {
    if (!isOpen) return undefined;
    return registerOpenModal();
  }, [isOpen]);

  useEffect(() => {
    if (!isOpen) return undefined;

    function handleKeyDown(e) {
      if (e.key !== 'Tab' || !modalRef.current) return;

      const focusable = modalRef.current.querySelectorAll(
        'button, [href], input, select, textarea, [tabindex]:not([tabindex="-1"])'
      );
      if (focusable.length === 0) return;

      const first = focusable[0];
      const last = focusable[focusable.length - 1];

      if (e.shiftKey && document.activeElement === first) {
        e.preventDefault();
        last.focus();
      } else if (!e.shiftKey && document.activeElement === last) {
        e.preventDefault();
        first.focus();
      }
    }

    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [isOpen]);

  if (!isOpen) return null;

  const isExecuting = phase === AUTHORIZATION_PHASES.GRANTED || phase === AUTHORIZATION_PHASES.LOCAL;
  const title = phase === AUTHORIZATION_PHASES.REJECTED
    ? AUTHORIZATION_STRINGS.rejected
    : phase === AUTHORIZATION_PHASES.EXPIRED
      ? AUTHORIZATION_STRINGS.expired
      : AUTHORIZATION_STRINGS.waiting;

  const safeSeconds = Math.max(0, Math.floor(Number(remainingSeconds) || 0));
  const countdownToneClass = safeSeconds <= 10
    ? ' is-critical'
    : safeSeconds <= 30
      ? ' is-warning'
      : '';

  const handleLocalSubmit = (e) => {
    e.preventDefault();
    if (!username.trim() || !password) return;
    onLocalSubmit?.({ username: username.trim(), password });
  };

  return (
    <div className="modal-overlay awm-overlay" onClick={onCancel}>
      <div
        ref={modalRef}
        className="modal-container card awm-container"
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        onClick={(e) => e.stopPropagation()}
      >
        <div className="awm-icon-row">
          <div className={`awm-icon-badge${phase === AUTHORIZATION_PHASES.REJECTED ? ' awm-icon-danger' : ''}`}>
            <ShieldAlert size={22} />
          </div>
        </div>

        <h3 id={titleId} className="awm-title">{title}</h3>

        {phase === AUTHORIZATION_PHASES.WAITING && (
          <div className={`awm-countdown${countdownToneClass}`}>
            <Timer size={15} aria-hidden="true" />
            <span className="awm-countdown-value">{formatCountdown(remainingSeconds)}</span>
          </div>
        )}

        {context && (
          <div className="awm-context">
            {context.saleId != null && (
              <div className="awm-context-row">
                <span className="awm-context-label">Factura</span>
                <span className="awm-context-value">{`#${context.saleId}`}</span>
              </div>
            )}
            {comparison ? (
              <ManualPriceComparisonCard comparison={comparison} />
            ) : (
              <>
                {context.productName && (
                  <div className="awm-context-row">
                    <span className="awm-context-label">Producto</span>
                    <span className="awm-context-value">
                      {context.quantity != null ? `${context.productName} × ${context.quantity}` : context.productName}
                    </span>
                  </div>
                )}
                {manualPrice.newPriceUsd != null && (
                  <div className="awm-context-row">
                    <span className="awm-context-label">Precio {primaryLabel}</span>
                    <span className="awm-context-value">{`${primaryCurrencySymbol} ${formatNumberEs(manualPrice.newPriceUsd, 2, 'Venezuelan')}`}</span>
                  </div>
                )}
                {local.isDual && manualPrice.newPriceLocal != null && (
                  <div className="awm-context-row">
                    <span className="awm-context-label">Precio {localLabel}</span>
                    <span className="awm-context-value">{`${localSymbol} ${manualPrice.newPriceLocal.toFixed(2)}`}</span>
                  </div>
                )}
              </>
            )}
            {context.pettyCashSessionId != null && (
              <div className="awm-context-row">
                <span className="awm-context-label">Sesión</span>
                <span className="awm-context-value">{`#${context.pettyCashSessionId}`}</span>
              </div>
            )}
            {context.pettyCashCategory != null && (
              <div className="awm-context-row">
                <span className="awm-context-label">Categoría</span>
                <span className="awm-context-value">{getPettyCashCategoryLabel(context.pettyCashCategory)}</span>
              </div>
            )}
            {local.isDual && context.pettyCashAmountBsS != null && (
              <div className="awm-context-row">
                <span className="awm-context-label">Monto {localLabel}</span>
                <span className="awm-context-value">{`${localSymbol} ${Number(context.pettyCashAmountBsS).toFixed(2)}`}</span>
              </div>
            )}
            {local.isDual && context.pettyCashAmountUsd != null && (
              <div className="awm-context-row">
                <span className="awm-context-label">Monto {primaryLabel}</span>
                <span className="awm-context-value">{`${primaryCurrencySymbol} ${Number(context.pettyCashAmountUsd).toFixed(2)}`}</span>
              </div>
            )}
            {!local.isDual && (context.pettyCashAmountBsS != null || context.pettyCashAmountUsd != null) && (
              <div className="awm-context-row">
                <span className="awm-context-label">Monto {localLabel}</span>
                <span className="awm-context-value">
                  {`${primaryCurrencySymbol} ${Number(
                    Number(context.pettyCashAmountBsS) !== 0
                      ? context.pettyCashAmountBsS
                      : (context.pettyCashAmountUsd ?? context.pettyCashAmountBsS)
                  ).toFixed(2)}`}
                </span>
              </div>
            )}
            {context.financedUSD != null && (
              <>
                {context.customerName && (
                  <div className="awm-context-row">
                    <span className="awm-context-label">Cliente</span>
                    <span className="awm-context-value">{context.customerName}</span>
                  </div>
                )}
                <div className="awm-context-row">
                  <span className="awm-context-label">Monto a financiar</span>
                  <span className="awm-context-value">{`${primaryCurrencySymbol} ${Number(context.financedUSD).toFixed(2)}`}</span>
                </div>
                {context.availableCreditUSD != null && (
                  <div className="awm-context-row">
                    <span className="awm-context-label">Crédito disponible</span>
                    <span className="awm-context-value">{`${primaryCurrencySymbol} ${Number(context.availableCreditUSD).toFixed(2)}`}</span>
                  </div>
                )}
              </>
            )}
            {context.customerCreditCurrency && context.customerCreditAmount != null && (
              <>
                {context.customerName && (
                  <div className="awm-context-row">
                    <span className="awm-context-label">Cliente</span>
                    <span className="awm-context-value">{context.customerName}</span>
                  </div>
                )}
                <div className="awm-context-row">
                  <span className="awm-context-label">Retiro ({context.customerCreditCurrency})</span>
                  <span className="awm-context-value">
                    {`${context.customerCreditCurrency === 'USD' ? primaryCurrencySymbol : localSymbol} ${Number(context.customerCreditAmount).toFixed(2)}`}
                  </span>
                </div>
              </>
            )}
          </div>
        )}

        {phase === AUTHORIZATION_PHASES.WAITING && (
          <p className="awm-auto-note">La operación continúa automáticamente al aprobarse.</p>
        )}

        {phase === AUTHORIZATION_PHASES.REJECTED && reason && (
          <p className="awm-reason">{reason}</p>
        )}

        {phase === AUTHORIZATION_PHASES.WAITING && !isLocalFormOpen && (
          <div className="awm-actions">
            <button type="button" className="btn btn-outline awm-btn awm-btn-cancel" onClick={onCancel}>
              {AUTHORIZATION_STRINGS.cancel}
            </button>
            <button type="button" className="btn awm-btn awm-btn-local" onClick={onOpenLocalForm}>
              {AUTHORIZATION_STRINGS.localAuthorization}
            </button>
          </div>
        )}

        {phase === AUTHORIZATION_PHASES.WAITING && isLocalFormOpen && (
          <form className="awm-local-form" onSubmit={handleLocalSubmit}>
            {localError && <div className="awm-error" role="alert">{localError}</div>}

            <label className="awm-field">
              <span className="awm-field-label">
                <User size={16} /> {AUTHORIZATION_STRINGS.username}
              </span>
              <input
                type="text"
                className="awm-input"
                placeholder={AUTHORIZATION_STRINGS.username}
                maxLength={50}
                value={username}
                onChange={(e) => setUsername(e.target.value)}
                disabled={isSubmitting}
                autoFocus
              />
            </label>

            <label className="awm-field">
              <span className="awm-field-label">
                <Lock size={16} /> {AUTHORIZATION_STRINGS.password}
              </span>
              <input
                type="password"
                className="awm-input"
                placeholder={AUTHORIZATION_STRINGS.password}
                maxLength={128}
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                disabled={isSubmitting}
              />
            </label>

            <div className="awm-actions">
              <button type="button" className="btn btn-outline awm-btn awm-btn-cancel" onClick={onCloseLocalForm}>
                {AUTHORIZATION_STRINGS.cancel}
              </button>
              <button
                type="submit"
                className="btn awm-btn awm-btn-local"
                disabled={isSubmitting || !username.trim() || !password}
              >
                {AUTHORIZATION_STRINGS.authorize}
              </button>
            </div>
          </form>
        )}

        {phase === AUTHORIZATION_PHASES.EXPIRED && (
          <div className="awm-actions-group">
            {retryError && <div className="awm-error" role="alert">{retryError}</div>}
            <div className="awm-actions">
              <button type="button" className="btn btn-outline awm-btn awm-btn-cancel" onClick={onCancel}>
                {AUTHORIZATION_STRINGS.cancel}
              </button>
              <button type="button" className="btn awm-btn awm-btn-local" onClick={onRetry}>
                {AUTHORIZATION_STRINGS.retry}
              </button>
            </div>
          </div>
        )}

        {phase === AUTHORIZATION_PHASES.REJECTED && (
          <div className="awm-actions">
            <button type="button" className="btn btn-outline awm-btn awm-btn-cancel" onClick={onCancel}>
              {AUTHORIZATION_STRINGS.cancel}
            </button>
          </div>
        )}

        {isExecuting && !retryError && (
          <div className="awm-spinner" role="status" aria-live="polite" />
        )}

        {isExecuting && retryError && (
          <div className="awm-actions-group">
            <div className="awm-error" role="alert">{retryError}</div>
            <div className="awm-actions">
              <button type="button" className="btn btn-outline awm-btn awm-btn-cancel" onClick={onCancel}>
                {AUTHORIZATION_STRINGS.cancel}
              </button>
              <button type="button" className="btn awm-btn awm-btn-local" onClick={onRetryExecution}>
                {AUTHORIZATION_STRINGS.retry}
              </button>
            </div>
          </div>
        )}
      </div>
    </div>
  );
}