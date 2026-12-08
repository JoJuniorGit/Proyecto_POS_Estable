import { createContext, useContext, useState, useEffect, useCallback, useMemo } from 'react';
import { useAuth } from './AuthContext';
import { api } from '../services/api';
import { connectRateHub, disconnectRateHub } from '../services/signalr';
import { registerShutdownCleanup } from '../utils/shutdownRegistry';

const ExchangeRateContext = createContext();

export function ExchangeRateProvider({ children }) {
  const { isAuthenticated } = useAuth();
  const [exchangeRate, setExchangeRate] = useState(0);
  const [lastUpdated, setLastUpdated] = useState(null);
  const [loading, setLoading] = useState(true);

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

  const isRateOutdated = useMemo(
    () => !lastUpdated || (Date.now() - new Date(lastUpdated).getTime() > 24 * 60 * 60 * 1000),
    [lastUpdated]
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
