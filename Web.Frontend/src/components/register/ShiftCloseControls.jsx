import { useEffect, useState } from 'react';
import { Lock, LockOpen, Loader2, ShieldAlert } from 'lucide-react';
import Modal from '../ui/Modal';
import {
  normalizeShiftOperationalLocks,
  setCurrentShiftOperationalLock,
} from '../../services/shiftApi';
import { SHIFT_LOCK_MESSAGES } from '../../hooks/useShiftOperationalLocks';
import { normalizeRole } from '../../navigation/roleViews';
import './ShiftCloseControls.css';

export const ADMIN_ONLY_UNLOCK_NOTICE = SHIFT_LOCK_MESSAGES.unlockAdminOnly;
export const UNLOCK_REASON_REQUIRED_MESSAGE = SHIFT_LOCK_MESSAGES.unlockReasonRequired;
export const AUTO_UNLOCK_HELP = SHIFT_LOCK_MESSAGES.autoUnlockHelp;

/**
 * Lock-capable roles mirror the backend contract: Admin/Manager/Supervisor by role claim,
 * Cashier only with the daily-sales close grant. Driver and unknown roles cannot lock.
 */
export function resolveShiftLockRole(user) {
  if (!user || typeof user !== 'object') return null;
  const normalized = normalizeRole(user.role);
  if (normalized) return normalized;
  const raw = String(user.role ?? '').trim().toLowerCase();
  if (raw === 'supervisor') return 'Supervisor';
  return null;
}

export function canLockShiftOperationalLocks(user) {
  const role = resolveShiftLockRole(user);
  if (role === 'Admin' || role === 'Manager' || role === 'Supervisor') return true;
  if (role === 'Cashier') return Boolean(user?.canCloseDailySales);
  return false;
}

export function canUnlockShiftOperationalLocks(user) {
  return resolveShiftLockRole(user) === 'Admin';
}

export function validateUnlockReason(reason) {
  const trimmed = typeof reason === 'string' ? reason.trim() : '';
  if (!trimmed) {
    return { valid: false, error: UNLOCK_REASON_REQUIRED_MESSAGE };
  }
  return { valid: true, error: null, reason: trimmed };
}

export function formatShiftLockTimestamp(value) {
  if (!value) return '';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return '';
  return date.toLocaleString('es-VE');
}

const LOCK_CONTROLS = Object.freeze([
  {
    key: 'sales',
    lockType: 'Sales',
    title: 'Bloquear ventas del sistema',
    description: 'Impide iniciar, cobrar, editar o retener ventas en este turno.',
    badgeOpen: 'Ventas abiertas',
    badgeLocked: 'Ventas cerradas',
    lockedByNameKey: 'salesLockedByName',
    lockedAtKey: 'salesLockedAtUtc',
    lockedFlagKey: 'isSalesLocked',
  },
  {
    key: 'cash',
    lockType: 'Cash',
    title: 'Bloquear operaciones en efectivo',
    description: 'Impide ingresos, retiros, adelantos, caja chica y cobros o vueltos en efectivo.',
    badgeOpen: 'Efectivo operativo',
    badgeLocked: 'Efectivo bloqueado',
    lockedByNameKey: 'cashLockedByName',
    lockedAtKey: 'cashLockedAtUtc',
    lockedFlagKey: 'isCashOperationsLocked',
  },
]);

export default function ShiftCloseControls({ locks, user = null, onLocksUpdated = null }) {
  const [currentLocks, setCurrentLocks] = useState(() => normalizeShiftOperationalLocks(locks));
  const [pendingAction, setPendingAction] = useState(null);
  const [error, setError] = useState(null);
  const [statusMessage, setStatusMessage] = useState(null);
  const [unlockTarget, setUnlockTarget] = useState(null);
  const [unlockReason, setUnlockReason] = useState('');
  const [unlockError, setUnlockError] = useState(null);
  const [unlockSubmitting, setUnlockSubmitting] = useState(false);

  useEffect(() => {
    setCurrentLocks(normalizeShiftOperationalLocks(locks));
  }, [locks]);

  const canLock = canLockShiftOperationalLocks(user);
  const isAdmin = canUnlockShiftOperationalLocks(user);
  const isBusy = Boolean(pendingAction) || unlockSubmitting;

  const commitLocks = (updated) => {
    const normalized = normalizeShiftOperationalLocks(updated);
    setCurrentLocks(normalized);
    if (typeof onLocksUpdated === 'function') onLocksUpdated(normalized);
  };

  const handleLock = async (lockType) => {
    if (isBusy) return;
    if (!canLock) {
      setError(SHIFT_LOCK_MESSAGES.lockForbidden);
      return;
    }
    setError(null);
    setStatusMessage(null);
    setPendingAction({ lockType, locked: true });
    try {
      const updated = await setCurrentShiftOperationalLock({ lockType, locked: true, reason: null });
      commitLocks(updated);
      setStatusMessage(lockType === 'Sales'
        ? 'Ventas bloqueadas correctamente.'
        : 'Operaciones en efectivo bloqueadas correctamente.');
    } catch (err) {
      setError(err?.message || 'No se pudo actualizar el bloqueo del turno.');
    } finally {
      setPendingAction(null);
    }
  };

  const openUnlock = (lockType) => {
    if (isBusy || !isAdmin) return;
    setError(null);
    setUnlockTarget(lockType);
    setUnlockReason('');
    setUnlockError(null);
  };

  const closeUnlock = () => {
    if (unlockSubmitting) return;
    setUnlockTarget(null);
    setUnlockReason('');
    setUnlockError(null);
  };

  const handleConfirmUnlock = async () => {
    if (!unlockTarget || unlockSubmitting) return;
    const validation = validateUnlockReason(unlockReason);
    if (!validation.valid) {
      setUnlockError(validation.error);
      return;
    }
    setUnlockSubmitting(true);
    setUnlockError(null);
    const lockType = unlockTarget;
    try {
      const updated = await setCurrentShiftOperationalLock({
        lockType,
        locked: false,
        reason: validation.reason,
      });
      commitLocks(updated);
      setUnlockTarget(null);
      setUnlockReason('');
      setError(null);
      setStatusMessage(lockType === 'Sales'
        ? 'Ventas desbloqueadas correctamente.'
        : 'Operaciones en efectivo desbloqueadas correctamente.');
    } catch (err) {
      setUnlockError(err?.message || 'No se pudo desbloquear la operación.');
    } finally {
      setUnlockSubmitting(false);
    }
  };

  const unlockTitle = unlockTarget === 'Sales'
    ? 'Desbloquear ventas'
    : 'Desbloquear operaciones en efectivo';

  return (
    <section className="scc-panel" aria-labelledby="shift-close-controls-title" data-testid="shift-close-controls">
      <div className="scc-header">
        <div>
          <h3 id="shift-close-controls-title" className="scc-title">Cerrar ventas</h3>
          <p className="scc-subtitle">
            Controles operativos del turno actual. El cierre diario siempre está disponible.
          </p>
        </div>
      </div>

      {error && (
        <div className="alert alert-danger scc-feedback" role="alert" aria-live="assertive" data-testid="shift-close-error">
          {error}
        </div>
      )}
      {statusMessage && !error && (
        <div className="alert alert-success scc-feedback" role="status" aria-live="polite" data-testid="shift-close-status">
          {statusMessage}
        </div>
      )}

      <div className="scc-grid">
        {LOCK_CONTROLS.map((control) => {
          const locked = currentLocks[control.lockedFlagKey] === true;
          const lockedByName = currentLocks[control.lockedByNameKey];
          const lockedAt = formatShiftLockTimestamp(currentLocks[control.lockedAtKey]);
          const pendingThis = pendingAction?.lockType === control.lockType && pendingAction?.locked === true;

          return (
            <div
              key={control.key}
              className={`scc-control${locked ? ' is-locked' : ''}`}
              data-testid={`shift-close-${control.key}-control`}
            >
              <div className="scc-control-head">
                <div className="scc-control-info">
                  <div className="scc-control-name">{control.title}</div>
                  <div className="scc-control-desc">{control.description}</div>
                </div>
                <span
                  className={`ent-pill scc-badge ${locked ? 'is-danger' : 'is-success'}`}
                  data-testid={`shift-close-${control.key}-badge`}
                >
                  <span className="scc-badge-dot" aria-hidden="true">•</span>
                  {' '}
                  {locked ? control.badgeLocked : control.badgeOpen}
                </span>
              </div>

              {locked && (lockedByName || lockedAt) && (
                <div className="scc-lock-meta" data-testid={`shift-close-${control.key}-meta`}>
                  {`Bloqueado${lockedByName ? ` por ${lockedByName}` : ''}${lockedAt ? ` · ${lockedAt}` : ''}`}
                </div>
              )}

              <div className="scc-control-actions">
                {!locked && (
                  <button
                    type="button"
                    className={`btn ${control.key === 'sales' ? 'btn-primary' : 'btn-outline'} btn-sm scc-action-btn`}
                    data-testid={`shift-close-${control.key}-lock-btn`}
                    disabled={isBusy || !canLock}
                    title={!canLock ? SHIFT_LOCK_MESSAGES.lockForbidden : undefined}
                    onClick={() => handleLock(control.lockType)}
                  >
                    {pendingThis ? (
                      <>
                        <Loader2 className="animate-spin" size={15} aria-hidden="true" /> Procesando...
                      </>
                    ) : (
                      <>
                        <Lock size={15} aria-hidden="true" /> {control.title}
                      </>
                    )}
                  </button>
                )}

                {!locked && !canLock && (
                  <span className="scc-permission-note" role="note">
                    {SHIFT_LOCK_MESSAGES.lockForbidden}
                  </span>
                )}

                {locked && isAdmin && (
                  <button
                    type="button"
                    className="btn btn-outline btn-sm scc-action-btn"
                    data-testid={`shift-close-${control.key}-unlock-btn`}
                    disabled={isBusy}
                    onClick={() => openUnlock(control.lockType)}
                  >
                    <LockOpen size={15} aria-hidden="true" /> Desbloquear
                  </button>
                )}

                {locked && !isAdmin && (
                  <p className="scc-readonly-notice" role="status" data-testid={`shift-close-${control.key}-readonly`}>
                    <ShieldAlert size={15} aria-hidden="true" />
                    <span>{ADMIN_ONLY_UNLOCK_NOTICE}</span>
                  </p>
                )}
              </div>
            </div>
          );
        })}
      </div>

      <p className="scc-help" data-testid="shift-close-auto-unlock-help">{AUTO_UNLOCK_HELP}</p>

      <Modal
        isOpen={Boolean(unlockTarget)}
        onClose={closeUnlock}
        title={unlockTitle}
        maxWidth="480px"
      >
        <div className="scc-unlock-modal">
          <p className="scc-unlock-help">
            El desbloqueo manual antes del cierre requiere un motivo y queda registrado en la auditoría del turno.
          </p>
          <label htmlFor="shift-unlock-reason" className="scc-unlock-label">Motivo del desbloqueo *</label>
          <textarea
            id="shift-unlock-reason"
            className="scc-unlock-textarea"
            data-testid="shift-close-unlock-reason"
            data-autofocus
            value={unlockReason}
            onChange={(event) => {
              setUnlockReason(event.target.value);
              if (unlockError) setUnlockError(null);
            }}
            rows={3}
            maxLength={500}
            aria-label="Motivo del desbloqueo"
            placeholder="Explique por qué se reabre la operación antes del cierre"
            disabled={unlockSubmitting}
          />
          {unlockError && (
            <p className="scc-unlock-error" role="alert" aria-live="assertive" data-testid="shift-close-unlock-error">
              {unlockError}
            </p>
          )}
          <div className="scc-unlock-actions">
            <button
              type="button"
              className="btn btn-outline"
              onClick={closeUnlock}
              disabled={unlockSubmitting}
            >
              Cancelar
            </button>
            <button
              type="button"
              className="btn btn-primary scc-action-btn"
              data-testid="shift-close-unlock-confirm"
              onClick={handleConfirmUnlock}
              disabled={unlockSubmitting}
            >
              {unlockSubmitting ? (
                <>
                  <Loader2 className="animate-spin" size={16} aria-hidden="true" /> Desbloqueando...
                </>
              ) : (
                <>
                  <LockOpen size={16} aria-hidden="true" /> Confirmar desbloqueo
                </>
              )}
            </button>
          </div>
        </div>
      </Modal>
    </section>
  );
}
