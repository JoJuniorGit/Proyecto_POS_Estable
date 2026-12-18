import { useCallback, useEffect, useRef, useState } from 'react';
import {
  getCurrentShiftOperationalLocks,
  normalizeShiftOperationalLocks,
} from '../services/shiftApi';

export const SHIFT_OPERATIONAL_LOCKS_EVENT = 'onShiftOperationalLocksChanged';

export const SHIFT_LOCK_MESSAGES = Object.freeze({
  cashLocked: 'Las operaciones en efectivo están bloqueadas en este turno desde la sección de Cierre.',
  salesLocked: 'Las ventas están cerradas temporalmente en este turno desde la sección de Cierre.',
  salesBanner: 'Ventas cerradas desde Cierre',
  cashBanner: 'Operaciones en efectivo bloqueadas desde Cierre — solo pagos electrónicos',
  unlockAdminOnly: 'Solo un Administrador puede desbloquear antes del cierre',
  unlockReasonRequired: 'Debe indicar un motivo para desbloquear manualmente antes del cierre.',
  autoUnlockHelp: 'Ambos bloqueos se desbloquean automáticamente al completar el Cierre Diario y abrir el siguiente turno.',
  lockForbidden: 'No tienes permiso para bloquear operaciones en este turno.',
});

export const EMPTY_SHIFT_OPERATIONAL_LOCKS = Object.freeze({
  sessionId: null,
  isCashOperationsLocked: false,
  cashLockedAtUtc: null,
  cashLockedByUserId: null,
  cashLockedByName: null,
  isSalesLocked: false,
  salesLockedAtUtc: null,
  salesLockedByUserId: null,
  salesLockedByName: null,
});

/**
 * Pure capability flags derived from the lock DTO. Cash and sales locks are independent;
 * physical cash requires both to be open while electronic payments only require sales open.
 */
export function resolveShiftOperationalLockFlags(locks) {
  const normalized = normalizeShiftOperationalLocks(locks);
  const isSalesLocked = normalized.isSalesLocked;
  const isCashOperationsLocked = normalized.isCashOperationsLocked;
  return {
    sessionId: normalized.sessionId,
    isSalesLocked,
    isCashOperationsLocked,
    salesLockedMessage: isSalesLocked ? SHIFT_LOCK_MESSAGES.salesLocked : null,
    cashLockedMessage: isCashOperationsLocked ? SHIFT_LOCK_MESSAGES.cashLocked : null,
    canAcceptElectronicPayments: !isSalesLocked,
    canAcceptCashPayments: !isSalesLocked && !isCashOperationsLocked,
  };
}

/**
 * Applies the lightweight SignalR broadcast payload over the last known canonical DTO,
 * preserving metadata (names/timestamps) until the follow-up GET refreshes it.
 */
export function mergeShiftOperationalLocksEvent(previous, detail) {
  const base = normalizeShiftOperationalLocks(previous);
  if (!detail || typeof detail !== 'object') return base;
  return {
    ...base,
    sessionId: detail.sessionId ?? base.sessionId,
    isCashOperationsLocked: detail.isCashOperationsLocked === undefined
      ? base.isCashOperationsLocked
      : detail.isCashOperationsLocked === true,
    isSalesLocked: detail.isSalesLocked === undefined
      ? base.isSalesLocked
      : detail.isSalesLocked === true,
  };
}

/**
 * Subscribes to the window CustomEvent dispatched by signalr.js. Exported so tests can
 * verify registration and cleanup without mounting a page.
 */
export function subscribeToShiftOperationalLocks(handler, target = (typeof window !== 'undefined' ? window : null)) {
  if (!target || typeof target.addEventListener !== 'function' || typeof handler !== 'function') {
    return () => {};
  }
  const listener = (event) => {
    handler(event?.detail ?? null);
  };
  target.addEventListener(SHIFT_OPERATIONAL_LOCKS_EVENT, listener);
  let active = true;
  return () => {
    if (!active) return;
    active = false;
    if (typeof target.removeEventListener === 'function') {
      target.removeEventListener(SHIFT_OPERATIONAL_LOCKS_EVENT, listener);
    }
  };
}

/**
 * Loads and keeps the active shift operational locks in sync. Mount performs the canonical
 * GET; SignalR events update state immediately and trigger an authoritative refresh. The
 * listener is always removed on unmount.
 */
export function useShiftOperationalLocks({ initialLocks = null, loadOnMount = true } = {}) {
  const [locks, setLocks] = useState(() => normalizeShiftOperationalLocks(initialLocks));
  const [loading, setLoading] = useState(Boolean(loadOnMount));
  const [error, setError] = useState(null);
  const requestSeqRef = useRef(0);
  const mountedRef = useRef(true);

  const applyLocks = useCallback((next) => {
    const normalized = normalizeShiftOperationalLocks(next);
    setLocks(normalized);
    return normalized;
  }, []);

  const refresh = useCallback(async () => {
    const seq = ++requestSeqRef.current;
    if (mountedRef.current) setLoading(true);
    try {
      const data = await getCurrentShiftOperationalLocks();
      if (!mountedRef.current || seq !== requestSeqRef.current) return null;
      const normalized = normalizeShiftOperationalLocks(data);
      setLocks(normalized);
      setError(null);
      return normalized;
    } catch (err) {
      if (mountedRef.current && seq === requestSeqRef.current) {
        setError(err?.message || 'No se pudo cargar el estado de bloqueo del turno.');
      }
      return null;
    } finally {
      if (mountedRef.current && seq === requestSeqRef.current) setLoading(false);
    }
  }, []);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  useEffect(() => {
    if (!loadOnMount) return undefined;
    void refresh();
    const unsubscribe = subscribeToShiftOperationalLocks((detail) => {
      if (!mountedRef.current) return;
      if (detail && typeof detail === 'object') {
        setLocks((prev) => mergeShiftOperationalLocksEvent(prev, detail));
      }
      void refresh();
    });
    return () => {
      unsubscribe();
    };
  }, [loadOnMount, refresh]);

  return { locks, loading, error, refresh, applyLocks };
}
