import { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react';
import { api } from '../services/api';
import { useAuth } from './AuthContext';

const InvoicingContext = createContext({
  enabled: false,
  loading: false,
  refresh: () => Promise.resolve(),
  setEnabled: () => Promise.resolve(false),
});

/**
 * Estado compartido del switch de facturación. Default apagado mientras carga o si la lectura
 * falla; el backend es la fuente de verdad y el PUT solo lo permite un Admin.
 */
export function InvoicingProvider({ children }) {
  const { isAuthenticated } = useAuth();
  const [enabled, setEnabledState] = useState(false);
  const [loading, setLoading] = useState(false);

  const refresh = useCallback(async () => {
    if (!isAuthenticated) {
      setEnabledState(false);
      setLoading(false);
      return;
    }

    setLoading(true);
    try {
      const response = await api.get('/api/settings/invoicing');
      setEnabledState(Boolean(response?.enabled ?? response?.Enabled));
    } catch (err) {
      console.warn('[InvoicingContext] No se pudo leer el switch de facturación; se asume apagado.', err);
      setEnabledState(false);
    } finally {
      setLoading(false);
    }
  }, [isAuthenticated]);

  useEffect(() => {
    refresh();
  }, [refresh]);

  const setEnabled = useCallback(async (value) => {
    const response = await api.put('/api/settings/invoicing', { enabled: value });
    const saved = Boolean(response?.enabled ?? response?.Enabled ?? value);
    setEnabledState(saved);
    return saved;
  }, []);

  const value = useMemo(
    () => ({ enabled, loading, refresh, setEnabled }),
    [enabled, loading, refresh, setEnabled],
  );

  return <InvoicingContext.Provider value={value}>{children}</InvoicingContext.Provider>;
}

export function useInvoicingEnabled() {
  return useContext(InvoicingContext);
}
