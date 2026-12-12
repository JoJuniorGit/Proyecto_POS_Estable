import { useCallback, useEffect, useRef, useState } from 'react';
import { HubForbiddenError, SessionExpiredError, VersionObsoleteError } from '../api/client';
import { backoffDelayMs, SyncEngine } from '../sync/engine';
import { processPendingDocuments } from '../sync/documents';
import { useApp } from './services';

export interface SyncController {
  syncing: boolean;
  message: string | null;
  error: string | null;
  syncNow: (silent?: boolean) => Promise<void>;
}

export function useSync(): SyncController {
  const { store, session, api, refreshData, reloadSession, auth } = useApp();
  const [syncing, setSyncing] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const failures = useRef(0);
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const running = useRef(false);
  const started = useRef(false);
  const engine = useRef(new SyncEngine(store)).current;

  const clearTimer = () => {
    if (timer.current) {
      clearTimeout(timer.current);
      timer.current = null;
    }
  };

  const scheduleRetry = useCallback((silent: boolean) => {
    clearTimer();
    const delay = backoffDelayMs(failures.current);
    timer.current = setTimeout(() => {
      void syncNowRef.current(silent);
    }, delay);
  }, []);

  const syncNow = useCallback(
    async (silent = false) => {
      if (running.current) return;
      if (!api || !session.deviceId) {
        if (!silent) setError('El dispositivo no tiene hub o deviceId. Vincule el equipo.');
        return;
      }
      running.current = true;
      setSyncing(true);
      if (!silent) setError(null);
      try {
        const result = await engine.sync(api, session.deviceId);
        let documents = { processed: 0, failed: 0 };
        try {
          documents = await processPendingDocuments(api, store);
        } catch {
          // El error por documento queda en document_uploads; la sincronización ya terminó.
        }
        failures.current = 0;
        clearTimer();
        setError(null);
        setMessage(
          `Sincronizado: ${result.pushed} enviados, ${result.pulled} recibidos` +
            (result.snapshotCompleted ? ' · snapshot inicial completo' : '') +
            (documents.processed ? ` · ${documents.processed} archivo(s) procesados` : '') +
            (documents.failed ? ` · ${documents.failed} archivo(s) con error` : ''),
        );
        refreshData();
      } catch (syncError) {
        failures.current += 1;
        if (syncError instanceof SessionExpiredError) {
          setError('La sesión venció. Inicie sesión online para renovar el token.');
        } else if (syncError instanceof HubForbiddenError) {
          setError('El hub rechazó el dispositivo. Puede estar revocado.');
          await auth.markRevoked();
          await reloadSession();
        } else if (syncError instanceof VersionObsoleteError) {
          setError(syncError.message);
        } else {
          setError(syncError instanceof Error ? syncError.message : 'Error de sincronización.');
          scheduleRetry(silent);
        }
      } finally {
        running.current = false;
        setSyncing(false);
      }
    },
    [api, auth, engine, refreshData, reloadSession, scheduleRetry, session.deviceId],
  );

  const syncNowRef = useRef(syncNow);
  syncNowRef.current = syncNow;

  useEffect(() => {
    if (started.current) return;
    started.current = true;
    void syncNow(true);
    return clearTimer;
  }, [syncNow]);

  return { syncing, message, error, syncNow };
}
