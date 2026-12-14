import { createContext, useContext, useState, useEffect, useCallback, useMemo } from 'react';
import { useAuth } from './AuthContext';
import { api } from '../services/api';
import { connectRateHub, disconnectRateHub } from '../services/signalr';
import { registerShutdownCleanup } from '../utils/shutdownRegistry';

const ExchangeRateContext = createContext();

export const RATE_OUTDATED_MS = 24 * 60 * 60 * 1000;
export const RATE_TICK_INTERVAL_MS = 60_000;

/** #16: frontera pura de expiración; `nowMs` permite verificar el cruce de las 24h. */
export function isRateOutdatedAt(lastUpdated, nowMs) {
  if (!lastUpdated) return true;
  return nowMs - new Date(lastUpdated).getTime() > RATE_OUTDATED_MS;
}

/**
 * #16: ticker de 1 minuto que reevalúa la expiración en pestañas abiertas sin
 * broadcast nuevo. Los temporizadores son inyectables (mismo patrón que
 * createInactivityWatcher) para verificar el flip y el cleanup con fake timers.
 */
export function createRateOutdatedTicker({
  onTick,
  intervalMs = RATE_TICK_INTERVAL_MS,
  setIntervalFn = setInterval,
  clearIntervalFn = clearInterval,
  now = () => Date.now(),
} = {}) {
  const intervalId = setIntervalFn(() => onTick(now()), intervalMs);
  let stopped = false;
  return {
    stop() {
      if (stopped) return;
      stopped = true;
      clearIntervalFn(intervalId);
    },
  };
}

export function ExchangeRateProvider({ children }) {
  const { isAuthenticated } = useAuth();
  const [exchangeRate, setExchangeRate] = useState(0);
  const [lastUpdated, setLastUpdated] = useState(null);
  const [loading, setLoading] = useState(true);
  const [nowTick, setNowTick] = useState(() => Date.now());

  useEffect(() => {
    // Both the REST read and the hub negotiate require a session cookie: querying them on the
    // login screen returns 401 and logs avoidable console noise. Mirrors MonetaryProfileProvider.
    if (!isAuthenticated) {
      setExchangeRate(0);
      setLastUpdated(null);
      setLoading(false);
      return undefined;
    }

    let isMounted = true;
    setLoading(true);

    async function initRate() {
      try {
        const data = await api.get('/api/exchange-rate/today');
        if (isMounted && data?.value) {
          setExchangeRate(data.value);
          if (data?.updatedAt || data?.UpdatedAt) {
            setLastUpdated(data.updatedAt || data.UpdatedAt);
          }
        }
      } catch (err) {
        console.warn('[ExchangeRate] Error al cargar la tasa inicial:', err.message);
      } finally {
        if (isMounted) setLoading(false);
      }
    }

    initRate();

    const unregisterShutdownCleanup = registerShutdownCleanup(() => {
      void disconnectRateHub();
    });

    // Conectar SignalR
    connectRateHub(
      (newRate) => {
        if (isMounted) {
          setExchangeRate(newRate);
          setLastUpdated(new Date().toISOString());
        }
      },
      () => {
        if (isMounted) {
          window.dispatchEvent(new CustomEvent('onHoldSalesUpdated'));
        }
      },
      () => {
        if (isMounted) {
          window.dispatchEvent(new CustomEvent('onPaymentMethodsUpdated'));
        }
      }
    );

    return () => {
      unregisterShutdownCleanup();
      isMounted = false;
      disconnectRateHub();
    };
  }, [isAuthenticated]);

  // #16: sin este tick, una pestaña abierta al cruzar las 24h nunca refrescaba el aviso.
  useEffect(() => {
    const ticker = createRateOutdatedTicker({ onTick: (tickNow) => setNowTick(tickNow) });
    return () => ticker.stop();
  }, []);

  const isRateOutdated = useMemo(
    () => isRateOutdatedAt(lastUpdated, nowTick),
    [lastUpdated, nowTick]
  );

  // 8.6-M1: F5 ahora expone syncBcvRate real. Llama al endpoint que raspa el portal BCV y
  // re-difunde la tasa vía SignalR a todos los clientes.
  const syncBcvRate = useCallback(async () => {
    const data = await api.post('/api/exchange-rate/sync-bcv');
    if (data?.Value || data?.value) {
      const newRate = data.Value || data.value;
      setExchangeRate(newRate);
      setLastUpdated(data.UpdatedAt || data.updatedAt || new Date().toISOString());
    }
    return data?.Value || data?.value || 0;
  }, []);

  return (
    <ExchangeRateContext.Provider value={{ exchangeRate, setExchangeRate, lastUpdated, setLastUpdated, isRateOutdated, loading, syncBcvRate }}>
      {children}
    </ExchangeRateContext.Provider>
  );
}

export function useExchangeRate() {
  const context = useContext(ExchangeRateContext);
  if (!context) {
    throw new Error('useExchangeRate debe ser usado dentro de ExchangeRateProvider');
  }
  return context;
}
