import { createContext, useCallback, useContext, useState } from 'react';

const ExchangeReturnContext = createContext(null);

export function ExchangeReturnProvider({ children }) {
  const [pendingExchange, setPendingExchange] = useState(null);
  const [exchangeSeq, setExchangeSeq] = useState(0);

  const startExchange = useCallback((exchangeContext) => {
    setPendingExchange(exchangeContext || null);
    if (exchangeContext) {
      setExchangeSeq((s) => s + 1);
    }
  }, []);

  const clearExchange = useCallback(() => {
    setPendingExchange(null);
  }, []);

  return (
    <ExchangeReturnContext.Provider value={{ pendingExchange, exchangeSeq, startExchange, clearExchange }}>
      {children}
    </ExchangeReturnContext.Provider>
  );
}

export function useExchangeReturn() {
  return useContext(ExchangeReturnContext);
}
