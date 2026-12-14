export function filterHistorySales(sales, { cashierFilter = '' } = {}) {
  const term = (cashierFilter || '').trim().toLowerCase();
  const visibleSales = sales.filter((sale) => {
    const cashierName = (sale.cashierName || '').trim();
    return !term || cashierName.toLowerCase().includes(term);
  });
  return { visibleSales, hiddenCount: sales.length - visibleSales.length };
}

export function accumulateCashierNames(cashiers, sales) {
  const map = new Map(cashiers.map((c) => [c.toLowerCase(), c]));
  for (const sale of sales) {
    const name = (sale.cashierName || '').trim();
    if (name && !map.has(name.toLowerCase())) map.set(name.toLowerCase(), name);
  }
  return [...map.values()].sort((a, b) => a.localeCompare(b));
}

export function areSecondaryFiltersActive({ cashierFilter = '' } = {}) {
  return Boolean((cashierFilter || '').trim());
}

export function applySecondaryFilterDrafts(active, draft) {
  return {
    cashierFilter: typeof draft.cashierFilter === 'string' ? draft.cashierFilter : active.cashierFilter,
  };
}

export function filterCashierSuggestions(options, query) {
  const term = (query || '').trim().toLowerCase();
  if (!term) return options;
  return options.filter((name) => name.toLowerCase().includes(term));
}
