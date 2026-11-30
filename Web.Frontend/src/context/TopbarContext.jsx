import { createContext, useContext, useEffect, useState } from 'react';

const TopbarContext = createContext(null);

export function TopbarProvider({ children }) {
  const [config, setConfig] = useState(null);

  return (
    <TopbarContext.Provider value={{ config, setConfig }}>
      {children}
    </TopbarContext.Provider>
  );
}

export function useTopbarState() {
  const ctx = useContext(TopbarContext);
  return ctx?.config ?? null;
}

/**
 * Registers page-specific Topbar slots (icon, title, help tooltip, tabs, actions)
 * and automatically clears them when the page unmounts.
 */
export function useTopbarConfig(configOrFactory, deps = []) {
  const ctx = useContext(TopbarContext);
  const setConfig = ctx?.setConfig;

  useEffect(() => {
    if (!setConfig) return undefined;
    const next = typeof configOrFactory === 'function' ? configOrFactory() : configOrFactory;
    setConfig(next || null);
    return undefined;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [setConfig, ...deps]);

  useEffect(() => {
    if (!setConfig) return undefined;
    return () => setConfig(null);
  }, [setConfig]);
}
