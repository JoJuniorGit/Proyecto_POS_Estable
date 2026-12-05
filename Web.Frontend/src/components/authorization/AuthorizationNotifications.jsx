import { useCallback, useEffect, useId, useRef, useState } from 'react';
import { Check, ShieldAlert, Timer, X } from 'lucide-react';
import { registerOpenModal } from '../../utils/modalRegistry';
import { getCachedMonetaryProfile } from '../../utils/formatters';
import {
  DEFAULT_MONETARY_PROFILE,
  displayCurrencyCode,
  normalizeMonetaryProfile,
  symbolForCode,
} from '../../utils/monetaryProfile';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import { AUTHORIZATION_EVENT_NAMES, authorizationHub } from '../../services/authorizationHub.js';
import { getRemainingSeconds } from '../../services/authorizationFlow.js';
import { getPettyCashCategoryLabel } from '../../services/pettyCashApi.js';
import './AuthorizationNotifications.css';

// 8.150 (T8, design D7): textos de la notificacion admin. El mensaje de carrera es el formato
// exacto de la spec "Esta solicitud ya fue resuelta por {resolverName}."; el backend puede
// enviarlo ya formado y el cliente lo prefiere (ver applyResolveAuthorizationOutcome).
export const AUTHORIZATION_NOTIFICATION_STRINGS = Object.freeze({
  title: 'Solicitud de autorización',
  approve: 'Aprobar',
  reject: 'Rechazar',
  reasonLabel: 'Motivo (opcional)',
  reasonPlaceholder: 'Motivo (opcional)',
  terminal: 'Terminal',
  remaining: 'Tiempo restante',
  expired: 'Solicitud expirada.',
  cancelled: 'Solicitud cancelada por el cajero.',
  pendingCount: 'solicitudes pendientes',
  dismiss: 'Cerrar',
  resolveFailed: 'No se pudo resolver la solicitud de autorización.',
  fallbackCashier: 'otro usuario',
});

// 8.151 (W2, R7/design D4d): los ids resueltos por esta terminal solo tapan el eco de la
// resolucion propia hasta que el push llega; se consumen con el push y se acotan para que el
// ref no crezca sin limite durante sesiones largas.
export const MAX_OWN_RESOLVED_IDS = 50;

export function pruneOwnResolvedIds(ids, maxSize = MAX_OWN_RESOLVED_IDS) {
  const entries = [...ids];
  if (entries.length <= maxSize) return new Set(entries);
  return new Set(entries.slice(entries.length - maxSize));
}

export const AUTHORIZATION_ACTION_LABELS = Object.freeze({
  ManualPriceOverride: 'modificar el precio manual',
  // Quick win 8.188 (Paso 13): paridad con el label WPF de la caja chica.
  PettyCashExpense: 'un gasto de caja chica',
  CustomerAdvanceRefund: 'devolución en efectivo de anticipo',
  SalesReturn: 'procesar una devolución de venta',
  CreditOverLimit: 'exceder el crédito disponible del cliente',
});

// Lote 10 (S8): etiquetas del enum SalesReturnResolutionType emitido por el backend.
const RETURN_RESOLUTION_LABELS = Object.freeze({
  0: 'Saldo a Favor',
  1: 'Cambio por Mercancía',
  2: 'Reducción de deuda CxC',
});

function formatCountdown(totalSeconds) {
  const safe = Math.max(0, Math.floor(Number(totalSeconds) || 0));
  const minutes = String(Math.floor(safe / 60)).padStart(2, '0');
  const seconds = String(safe % 60).padStart(2, '0');
  return `${minutes}:${seconds}`;
}

function buildAuthorizationActionLabel(actionType) {
  if (!actionType) return 'una acción protegida';
  return AUTHORIZATION_ACTION_LABELS[actionType] ?? actionType;
}

/**
 * 8.211-T4b2b2b (S9): etiquetas/códigos del perfil activo para el contexto de autorización.
 * Los valores del contexto (`customUnitPriceUsd`, `amountBsS`, etc.) no se reinterpretan: sólo
 * cambia su presentación. Sin perfil se conserva el default Dual USD/VES.
 * @param {object} [profile]
 */
export function resolveAuthorizationCurrencyLabels(profile) {
  const normalized = normalizeMonetaryProfile(
    profile ?? getCachedMonetaryProfile() ?? DEFAULT_MONETARY_PROFILE
  );
  const local = resolveLocalCurrencyProfile(normalized);
  const primaryLabel = displayCurrencyCode(normalized.primaryCurrencyCode) || 'USD';

  return {
    isDual: local.isDual,
    primaryLabel,
    primarySymbol: symbolForCode(normalized, normalized.primaryCurrencyCode) || '$',
    localLabel: local.label || 'Bs.S',
    localSymbol: local.symbol || local.label || 'Bs.S',
  };
}

export function buildAuthorizationDetail(context, profile) {
  if (!context || typeof context !== 'object') return '';

  const labels = resolveAuthorizationCurrencyLabels(profile);
  const parts = [];

  if (context.productName) {
    parts.push(context.quantity != null
      ? `Producto: ${context.productName} × ${context.quantity}`
      : `Producto: ${context.productName}`);
  }
  // En `Single` la primaria es la única moneda: la línea local duplicada no se muestra.
  if (context.customUnitPriceUsd != null) {
    parts.push(`Precio ${labels.primaryLabel}: ${labels.primarySymbol} ${Number(context.customUnitPriceUsd).toFixed(2)}`);
  }
  if (labels.isDual && context.customUnitPriceLocal != null) {
    parts.push(`Precio ${labels.localLabel}: ${labels.localSymbol} ${Number(context.customUnitPriceLocal).toFixed(2)}`);
  }

  // Lote 10 (S8): caja chica con las claves exactas del backend (sesión, categoría, montos,
  // beneficiario/concepto normalizados y bandera de anulación).
  if (context.sessionId != null && (context.amountBsS != null || context.amountUsd != null)) {
    parts.push(`Sesión #${context.sessionId}`);
    if (context.category != null) {
      parts.push(getPettyCashCategoryLabel(context.category));
    }
    if (context.beneficiary) parts.push(`Beneficiario: ${context.beneficiary}`);
    if (context.concept) parts.push(`Concepto: ${context.concept}`);
    if (context.isCancellation === true) parts.push('Anulación de gasto');
    const amounts = [];
    if (labels.isDual) {
      if (context.amountBsS != null) amounts.push(`${labels.localSymbol} ${Number(context.amountBsS).toFixed(2)}`);
      if (context.amountUsd != null) amounts.push(`${labels.primarySymbol} ${Number(context.amountUsd).toFixed(2)}`);
    } else {
      // Single: ambos campos representan el mismo monto local/primario; se muestra una sola
      // línea, prefiriendo el valor no nulo/no cero por si el payload legacy trae solo uno.
      const candidates = [context.amountBsS, context.amountUsd];
      const primaryAmount = candidates.find((value) => value != null && Number(value) !== 0)
        ?? candidates.find((value) => value != null);
      if (primaryAmount != null) {
        amounts.push(`${labels.primarySymbol} ${Number(primaryAmount).toFixed(2)}`);
      }
    }
    if (amounts.length > 0) parts.push(amounts.join(' / '));
  }

  // Lote 10 (S8): devolución de anticipo usa `currency` + `amount` (contrato real del backend).
  const refundCurrency = context.currency ?? context.customerCreditCurrency;
  const refundAmount = context.amount ?? context.customerCreditAmount;
  if (refundCurrency && refundAmount != null && context.sessionId == null) {
    if (context.customerName) parts.push(`Cliente: ${context.customerName}`);
    const symbol = refundCurrency === 'USD' ? labels.primarySymbol : labels.localSymbol;
    parts.push(`Retiro: ${symbol} ${Number(refundAmount).toFixed(2)}`);
  }

  // Lote 10 (S8): sobregiro de crédito con monto financiado y cupo disponible.
  if (context.financedUSD != null || context.availableCreditUSD != null) {
    if (context.customerName) parts.push(`Cliente: ${context.customerName}`);
    if (context.financedUSD != null) {
      parts.push(`Financiado: ${labels.primarySymbol} ${Number(context.financedUSD).toFixed(2)}`);
    }
    if (context.availableCreditUSD != null) {
      parts.push(`Disponible: ${labels.primarySymbol} ${Number(context.availableCreditUSD).toFixed(2)}`);
    }
  }

  // Lote 10 (S8): devolución de venta con resolución, líneas (buena/merma/custodia) y precios
  // manuales del cambio; el total ya no es el único dato visible. El backend canónico emite
  // `totalReturnedBsS`; `returnTotalBsS` queda como fallback del contrato de solicitud.
  const returnTotalBsS = context.totalReturnedBsS ?? context.returnTotalBsS;
  if (returnTotalBsS != null) {
    if (context.customerName) parts.push(`Cliente: ${context.customerName}`);
    const resolution = RETURN_RESOLUTION_LABELS[Number(context.resolutionType)];
    parts.push(`Devolución${resolution ? ` (${resolution})` : ''}: ${labels.localSymbol} ${Number(returnTotalBsS).toFixed(2)}`);
    if (context.exchangePriceListType) {
      parts.push(`Lista: ${context.exchangePriceListType === 'Wholesale' ? 'Mayorista' : 'Detal'}`);
    }
    if (Array.isArray(context.returnLines)) {
      const lineParts = context.returnLines
        .filter((line) => Number(line.goodConditionQty) !== 0 || Number(line.damagedMermaQty) !== 0 || Number(line.custodyReleasedQty) !== 0)
        .map((line) => {
          const detail = [];
          if (Number(line.goodConditionQty) !== 0) detail.push(`${line.goodConditionQty} buena(s)`);
          if (Number(line.damagedMermaQty) !== 0) detail.push(`${line.damagedMermaQty} merma`);
          if (Number(line.custodyReleasedQty) !== 0) detail.push(`${line.custodyReleasedQty} custodia`);
          return `Línea #${line.originalOrderItemId}: ${detail.join(', ')}`;
        });
      if (lineParts.length > 0) parts.push(lineParts.join('; '));
    }
    if (Array.isArray(context.exchangeCustomPrices) && context.exchangeCustomPrices.length > 0) {
      parts.push(`Precios manuales del cambio: ${context.exchangeCustomPrices.length}`);
    }
  }

  return parts.join('. ');
}

export function buildAuthorizationNotificationMessage(request, profile) {
  const cashier = request?.requestedByName;
  const subject = cashier ? `El cajero ${cashier}` : 'Un cajero';
  const action = buildAuthorizationActionLabel(request?.actionType);
  const saleClause = request?.saleId != null ? ` en la Factura #${request.saleId}` : '';
  const base = `${subject} solicita autorización para ${action}${saleClause}.`;
  const detail = buildAuthorizationDetail(request?.context, profile);
  return detail ? `${base} ${detail}` : base;
}

export function buildAlreadyResolvedMessage(resolverName) {
  return `Esta solicitud ya fue resuelta por ${resolverName || AUTHORIZATION_NOTIFICATION_STRINGS.fallbackCashier}.`;
}

// 8.150 (T8): reducer puro de la cola; cada evento del hub conserva las solicitudes restantes.
export function enqueueAuthorizationNotification(queue, payload, profile) {
  if (!payload || payload.requestId == null) return queue;
  if (queue.some((item) => item.requestId === payload.requestId)) return queue;

  return [...queue, {
    requestId: payload.requestId,
    actionType: payload.actionType ?? null,
    saleId: payload.saleId ?? null,
    requestedByName: payload.requestedByName ?? null,
    terminal: payload.terminal ?? null,
    context: payload.context ?? null,
    createdAt: payload.createdAt ?? null,
    expiresAt: payload.expiresAt ?? null,
    message: buildAuthorizationNotificationMessage(payload, profile),
  }];
}

export function removeAuthorizationNotification(queue, requestId) {
  return queue.filter((item) => item.requestId !== requestId);
}

export function applyAuthorizationResolvedEvent(queue, payload, { isOwnResolution = false } = {}) {
  const requestId = payload?.requestId;
  const wasQueued = queue.some((item) => item.requestId === requestId);
  const nextQueue = removeAuthorizationNotification(queue, requestId);

  if (!wasQueued || isOwnResolution) return { queue: nextQueue, notice: null };

  // 8.151 (W2, R4/design D4): la cancelacion del solicitante cierra con su nota exacta y
  // jamas con el mensaje de carrera, aunque el payload traiga un resolvedByName.
  if (payload?.status === 'Cancelled') {
    return { queue: nextQueue, notice: AUTHORIZATION_NOTIFICATION_STRINGS.cancelled };
  }

  return { queue: nextQueue, notice: buildAlreadyResolvedMessage(payload?.resolvedByName) };
}

export function applyAuthorizationExpiredEvent(queue, payload) {
  const nextQueue = removeAuthorizationNotification(queue, payload?.requestId);
  const wasQueued = nextQueue.length !== queue.length;
  return {
    queue: nextQueue,
    notice: wasQueued ? AUTHORIZATION_NOTIFICATION_STRINGS.expired : null,
  };
}

export function applyResolveAuthorizationOutcome(queue, { requestId, success, message = null, resolvedByName = null } = {}) {
  const nextQueue = removeAuthorizationNotification(queue, requestId);
  if (success) return { queue: nextQueue, notice: null };

  const notice = message || (resolvedByName ? buildAlreadyResolvedMessage(resolvedByName) : null);
  return { queue: nextQueue, notice };
}

export function AuthorizationNotificationNotice({ notice = null, onDismiss = null }) {
  if (!notice) return null;

  return (
    <div className="an-notice" role="alert">
      <ShieldAlert size={18} />
      <span className="an-notice-message">{notice}</span>
      {onDismiss && (
        <button
          type="button"
          className="an-notice-dismiss"
          onClick={onDismiss}
          aria-label={AUTHORIZATION_NOTIFICATION_STRINGS.dismiss}
        >
          <X size={16} />
        </button>
      )}
    </div>
  );
}

export function AuthorizationNotificationModal({
  notification = null,
  queuedCount = 0,
  remainingSeconds = 0,
  isSubmitting = false,
  error = null,
  onApprove,
  onReject,
}) {
  const modalRef = useRef(null);
  const titleId = useId();
  const [reason, setReason] = useState('');
  const requestId = notification?.requestId ?? null;

  useEffect(() => {
    setReason('');
  }, [requestId]);

  useEffect(() => {
    if (!notification) return undefined;
    return registerOpenModal();
  }, [notification]);

  useEffect(() => {
    if (!notification) return undefined;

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
  }, [notification]);

  if (!notification) return null;

  const handleReject = () => {
    const trimmed = reason.trim();
    onReject?.(trimmed || null);
  };

  return (
    <div className="modal-overlay an-overlay">
      <div
        ref={modalRef}
        className="modal-container card an-container"
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
      >
        <div className="an-icon-row">
          <div className="an-icon-circle">
            <ShieldAlert size={26} />
          </div>
        </div>

        <h3 id={titleId} className="an-title">{AUTHORIZATION_NOTIFICATION_STRINGS.title}</h3>

        {queuedCount > 1 && (
          <div className="an-queue-badge">
            {`${queuedCount} ${AUTHORIZATION_NOTIFICATION_STRINGS.pendingCount}`}
          </div>
        )}

        <p className="an-message">{notification.message}</p>

        <div className="an-meta">
          {notification.terminal && (
            <div className="an-meta-row">
              <span className="an-meta-label">{AUTHORIZATION_NOTIFICATION_STRINGS.terminal}</span>
              <span className="an-meta-value">{notification.terminal}</span>
            </div>
          )}
          {notification.expiresAt && (
            <div className="an-meta-row">
              <span className="an-meta-label">
                <Timer size={16} /> {AUTHORIZATION_NOTIFICATION_STRINGS.remaining}
              </span>
              <span className="an-countdown">{formatCountdown(remainingSeconds)}</span>
            </div>
          )}
        </div>

        {error && <div className="an-error" role="alert">{error}</div>}

        <label className="an-field">
          <span className="an-field-label">{AUTHORIZATION_NOTIFICATION_STRINGS.reasonLabel}</span>
          <input
            type="text"
            className="an-input"
            placeholder={AUTHORIZATION_NOTIFICATION_STRINGS.reasonPlaceholder}
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            disabled={isSubmitting}
          />
        </label>

        <div className="an-actions">
          <button
            type="button"
            className="btn an-btn an-btn-approve"
            onClick={() => onApprove?.()}
            disabled={isSubmitting}
          >
            <Check size={18} /> {AUTHORIZATION_NOTIFICATION_STRINGS.approve}
          </button>
          <button
            type="button"
            className="btn an-btn an-btn-reject"
            onClick={handleReject}
            disabled={isSubmitting}
          >
            <X size={18} /> {AUTHORIZATION_NOTIFICATION_STRINGS.reject}
          </button>
        </div>

        {isSubmitting && <div className="an-spinner" role="status" aria-live="polite" />}
      </div>
    </div>
  );
}

/**
 * 8.150 (T8, design D7): cola de notificaciones admin. Interrumpe con la solicitud mas antigua,
 * resuelve por hub con fallback REST y cierra el modal en cuanto llega la resolucion remota.
 * `onOpenChange` expone el gating de hotkeys al contenedor App (precedente del modal de espera).
 */
export default function AuthorizationNotifications({ onOpenChange = null }) {
  const { profile: monetaryProfile } = useMonetaryProfile();
  const [queue, setQueue] = useState([]);
  const [notice, setNotice] = useState(null);
  const [resolveError, setResolveError] = useState(null);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [now, setNow] = useState(() => Date.now());

  const queueRef = useRef([]);
  const pendingResolutionRef = useRef(null);
  const ownResolvedRef = useRef(new Set());

  const commitQueue = useCallback((updater) => {
    const next = typeof updater === 'function' ? updater(queueRef.current) : updater;
    queueRef.current = next;
    setQueue(next);
  }, []);

  const handleRequested = useCallback((payload) => {
    commitQueue((current) => enqueueAuthorizationNotification(current, payload, monetaryProfile));
  }, [commitQueue, monetaryProfile]);

  const handleResolved = useCallback((payload) => {
    const requestId = payload?.requestId;
    const isOwnResolution = pendingResolutionRef.current === requestId
      || ownResolvedRef.current.has(requestId);
    const result = applyAuthorizationResolvedEvent(queueRef.current, payload, { isOwnResolution });
    commitQueue(result.queue);
    // 8.151 (W2, R7/D4d): el eco consumio el id propio; la entrada no se acumula.
    if (requestId != null) ownResolvedRef.current.delete(requestId);
    if (result.notice) setNotice(result.notice);
  }, [commitQueue]);

  const handleExpired = useCallback((payload) => {
    const result = applyAuthorizationExpiredEvent(queueRef.current, payload);
    commitQueue(result.queue);
    if (result.notice) setNotice(result.notice);
  }, [commitQueue]);

  const reconcileQueue = useCallback(async () => {
    for (const item of [...queueRef.current]) {
      let status;
      try {
        status = await authorizationHub.getStatus(item.requestId);
      } catch (err) {
        if (err?.status === 404) handleExpired({ requestId: item.requestId });
        continue;
      }

      if (status?.status === 'Approved' || status?.status === 'Rejected' || status?.status === 'Cancelled') {
        handleResolved({
          requestId: item.requestId,
          status: status.status,
          resolvedByName: status.resolvedByName ?? null,
        });
      } else if (status?.status === 'Expired'
        || (status?.expiresAt && getRemainingSeconds(status.expiresAt) <= 0)) {
        handleExpired({ requestId: item.requestId });
      }
    }
  }, [handleExpired, handleResolved]);

  useEffect(() => {
    const offRequested = authorizationHub.on(AUTHORIZATION_EVENT_NAMES.requested, handleRequested);
    const offResolved = authorizationHub.on(AUTHORIZATION_EVENT_NAMES.resolved, handleResolved);
    const offExpired = authorizationHub.on(AUTHORIZATION_EVENT_NAMES.expired, handleExpired);
    const offReconnected = authorizationHub.onReconnected(reconcileQueue);
    authorizationHub.connect();
    return () => {
      offRequested();
      offResolved();
      offExpired();
      offReconnected();
    };
  }, [handleRequested, handleResolved, handleExpired, reconcileQueue]);

  useEffect(() => {
    if (queue.length === 0) return undefined;

    const interval = setInterval(() => {
      const timestamp = Date.now();
      const survivors = queueRef.current.filter(
        (item) => !item.expiresAt || getRemainingSeconds(item.expiresAt, timestamp) > 0
      );
      if (survivors.length !== queueRef.current.length) {
        commitQueue(survivors);
        setNotice(AUTHORIZATION_NOTIFICATION_STRINGS.expired);
      }
      setNow(timestamp);
    }, 500);

    return () => clearInterval(interval);
  }, [queue.length, commitQueue]);

  useEffect(() => {
    onOpenChange?.(queue.length > 0);
  }, [queue.length, onOpenChange]);

  useEffect(() => () => {
    onOpenChange?.(false);
  }, [onOpenChange]);

  useEffect(() => {
    if (!notice) return undefined;
    const timer = setTimeout(() => setNotice(null), 8000);
    return () => clearTimeout(timer);
  }, [notice]);

  const submitResolution = useCallback(async (approved, reason = null) => {
    const head = queueRef.current[0];
    if (!head || pendingResolutionRef.current !== null) return;

    const requestId = head.requestId;
    pendingResolutionRef.current = requestId;
    setIsSubmitting(true);
    setResolveError(null);

    try {
      await authorizationHub.resolveAuthorization(requestId, approved, reason);
      ownResolvedRef.current.add(requestId);
      ownResolvedRef.current = pruneOwnResolvedIds(ownResolvedRef.current);
      commitQueue((current) => removeAuthorizationNotification(current, requestId));
    } catch (err) {
      if (err?.status === 409 || err?.status === 404) {
        const outcome = applyResolveAuthorizationOutcome(queueRef.current, {
          requestId,
          success: false,
          message: err?.message ?? null,
          resolvedByName: err?.body?.resolvedByName ?? null,
        });
        commitQueue(outcome.queue);
        setNotice(outcome.notice || AUTHORIZATION_NOTIFICATION_STRINGS.resolveFailed);
      } else {
        setResolveError(err?.message || AUTHORIZATION_NOTIFICATION_STRINGS.resolveFailed);
      }
    } finally {
      pendingResolutionRef.current = null;
      setIsSubmitting(false);
    }
  }, [commitQueue]);

  const approveHead = useCallback(() => submitResolution(true, null), [submitResolution]);
  const rejectHead = useCallback((reason) => submitResolution(false, reason), [submitResolution]);

  const head = queue.length > 0 ? queue[0] : null;
  const remainingSeconds = head ? getRemainingSeconds(head.expiresAt, now) : 0;
  // El mensaje se deriva del perfil activo para que un cambio de símbolos/modo se refleje sin
  // reconstruir la cola ni alterar el payload original.
  const headForDisplay = head
    ? { ...head, message: buildAuthorizationNotificationMessage(head, monetaryProfile) }
    : null;

  return (
    <>
      <AuthorizationNotificationNotice notice={notice} onDismiss={() => setNotice(null)} />
      <AuthorizationNotificationModal
        notification={headForDisplay}
        queuedCount={queue.length}
        remainingSeconds={remainingSeconds}
        isSubmitting={isSubmitting}
        error={resolveError}
        onApprove={approveHead}
        onReject={rejectHead}
      />
    </>
  );
}
