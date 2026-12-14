import {
  adminUser,
  monetaryProfile,
  paymentMethods,
  customer,
  product,
  parentProduct,
  variants,
  sale,
  returnableSale,
  receivable,
  paidReceivable,
  paidReceivablePayment,
  paidTimeline,
  creditStatement,
  creditDetail,
  pickup,
  pettyCashExpense,
  physicalMethods,
  returnTicket,
} from './modalGalleryFixtures';

const json = (data, status = 200, extraHeaders = {}) =>
  new Response(JSON.stringify(data), {
    status,
    headers: { 'Content-Type': 'application/json', ...extraHeaders },
  });

const categories = [
  { id: 1, name: 'Alimentos', parentCategoryId: null, depth: 0, path: 'Alimentos' },
  { id: 2, name: 'Lácteos', parentCategoryId: 1, depth: 1, path: 'Alimentos > Lácteos' },
  { id: 3, name: 'Bebidas', parentCategoryId: null, depth: 0, path: 'Bebidas' },
];

const activeSession = {
  id: 1,
  openedAt: new Date(Date.now() - 2 * 3600000).toISOString(),
  status: 0,
  openingBalanceLocal: 5000,
  openingExchangeRate: 50,
  transactions: [],
};

const paidSummary = {
  paidDebtsCount: 1,
  totalCollectedUsd: 100,
  totalCollectedLocalHistorical: 5000,
  totalPaymentsCount: 1,
  averageDaysToSettle: 10,
};

const checkoutPreview = {
  totalUSD: sale.totalUSD,
  totalBsS: sale.totalBsS,
  totalPaidUSD: 0,
  totalPaidBsS: 0,
  remainingBalanceUSD: sale.totalUSD,
  remainingBalanceBsS: sale.totalBsS,
  roundingAdjustment: 0,
  changeDueUSD: 0,
  changeDueBsS: 0,
  isFullyPaid: false,
};

/**
 * Mock de red para la galería dev. Evita depender de PostgreSQL/Backend.API y mantiene
 * los providers (auth, tasa, perfil monetario, carrito) funcionando.
 */
export function installModalGalleryMocks() {
  if (window.__modalGalleryMockInstalled) return;
  window.__modalGalleryMockInstalled = true;

  const originalFetch = window.fetch.bind(window);
  window.__modalGalleryOriginalFetch = originalFetch;

  window.fetch = async (input, init = {}) => {
    const rawUrl = typeof input === 'string' ? input : input?.url || '';
    let url;
    try {
      url = new URL(rawUrl, window.location.origin);
    } catch {
      return originalFetch(input, init);
    }

    if (!url.pathname.startsWith('/api/') && !url.pathname.startsWith('/hubs/')) {
      return originalFetch(input, init);
    }

    const path = url.pathname.replace(/\/$/, '');
    const method = (init.method || 'GET').toUpperCase();

    if (path.endsWith('/api/auth/login')) {
      return json({ user: adminUser, token: 'mock-jwt-token-gallery' });
    }

    if (path.endsWith('/api/auth/me') || path.endsWith('/api/auth/status')) {
      return json(adminUser);
    }

    if (path.endsWith('/api/client/monetary-profile')) {
      return json(monetaryProfile);
    }

    if (path.endsWith('/api/settings/company-name')) {
      return json({ name: 'CommandCenter POS' });
    }

    if (path.endsWith('/api/settings/currency-format')) {
      return json({ format: 'Venezuelan' });
    }

    if (path.endsWith('/api/exchange-rate/today')) {
      return json({ value: 50, updatedAt: new Date().toISOString() });
    }

    if (path.endsWith('/api/sales/start')) {
      return json(sale);
    }

    if (path.endsWith('/api/sales/pending')) {
      // Sin X-Total-Count la página cae al fallback y pinta 0 aunque haya filas.
      return json([sale], 200, { 'X-Total-Count': '1' });
    }

    if (path.endsWith('/api/sales/pending-pickups')) {
      return json([pickup]);
    }

    if (path.endsWith('/api/sales/credit-receivables')) {
      return json({
        items: [receivable],
        totalOpenUSD: 60,
        totalOverdueUSD: 0,
        openCount: 1,
        todayRate: 50,
        totalCount: 1,
        page: 1,
        pageSize: 20,
        hasMore: false,
      });
    }

    // Rutas específicas de pagadas antes de cualquier patrón genérico de receivables.
    if (path.endsWith('/api/receivables/paid/payments')) {
      return json({
        items: [paidReceivablePayment],
        summary: paidSummary,
        totalCount: 1,
        page: 1,
        pageSize: 25,
        hasMore: false,
      });
    }

    if (path.endsWith('/api/receivables/paid')) {
      return json({
        items: [paidReceivable],
        summary: paidSummary,
        totalCount: 1,
        page: 1,
        pageSize: 25,
        hasMore: false,
      });
    }

    if (/\/api\/receivables\/\d+\/payments$/.test(path)) {
      return json(paidTimeline);
    }

    if (/\/api\/sales\/customers\/\d+\/credit-statement$/.test(path)) {
      return json(creditStatement);
    }

    if (/\/api\/sales\/customers\/\d+\/credit-profile$/.test(path)) {
      return json(creditStatement.profile);
    }

    if (path.endsWith('/api/sales/customers/default')) {
      return json(customer);
    }

    if (path.endsWith('/api/sales/customers')) {
      return json([customer]);
    }

    if (path.endsWith('/api/customers')) {
      return json([customer]);
    }

    if (/\/api\/customer-credit\/customers\/\d+\/balances$/.test(path)) {
      return json({ balanceLocal: 1250, balanceUsd: 25 });
    }

    if (/\/api\/customer-credit\/customers\/\d+$/.test(path)) {
      return json(creditDetail);
    }

    if (path.includes('/api/customer-credit')) {
      return json({
        items: [
          {
            customerId: 1,
            customerName: 'María Rodríguez',
            cedulaOrRif: 'V-12.345.678',
            phone: '0414-1234567',
            balanceLocal: 1250,
            balanceUsd: 25,
            activeLotCount: 1,
            statusLabel: 'Con saldo',
            hasExpiringSoon: false,
            nextExpirationAtUtc: null,
          },
        ],
        totalCount: 1,
      });
    }

    if (path.includes('/api/PaymentMethods') || path.includes('/api/paymentmethods')) {
      return json(paymentMethods);
    }

    if (path.includes('/api/cashdrawer/physical-method-balances')) {
      return json(physicalMethods);
    }

    if (path.includes('/api/cashdrawer/physical-balances')) {
      return json({ bsS: 7500, usd: 150, methods: physicalMethods });
    }

    if (path.includes('/api/cashdrawer/advance-commission')) {
      return json({ isTransfer: false, percentage: 7 });
    }

    if (path.includes('/api/cashdrawer/active-session')) {
      return json(activeSession);
    }

    if (path.includes('/api/cashdrawer/history')) {
      return json([]);
    }

    if (path.includes('/api/cashdrawer/current-balance')) {
      return json(7500);
    }

    if (path.includes('/api/cashdrawer/petty-cash')) {
      return json([pettyCashExpense]);
    }

    if (path.includes('/api/cashdrawer')) {
      return json({ ok: true });
    }

    if (/\/api\/sales-returns\/sales\/\d+\/returnable$/.test(path)) {
      return json(returnableSale);
    }

    if (/\/api\/sales-returns\/sales\/\d+$/.test(path)) {
      return json(returnableSale);
    }

    if (/\/api\/sales-returns\/\d+\/ticket$/.test(path)) {
      return json(returnTicket);
    }

    if (/\/api\/sales-returns\/\d+$/.test(path)) {
      return json(returnTicket);
    }

    if (/\/api\/products\/\d+\/variants$/.test(path)) {
      return json(variants);
    }

    if (path.endsWith('/api/products/suggestions')) {
      return json([product]);
    }

    if (path.endsWith('/api/products/quick-check/7591001')) {
      return json(product);
    }

    if (path.endsWith('/api/products')) {
      return json({ items: [product, parentProduct], totalCount: 2, hasMore: false });
    }

    if (path.endsWith('/api/categories')) {
      return json(categories);
    }

    if (path.includes('/api/sales/checkout-preview')) {
      return json(checkoutPreview);
    }

    if (/\/api\/sales\/\d+\/complete$/.test(path)) {
      return new Response('42', { status: 200, headers: { 'Content-Type': 'text/plain' } });
    }

    if (/\/api\/sales\/\d+\/items/.test(path)) {
      return json(sale);
    }

    if (/\/api\/sales\/\d+\/customer$/.test(path)) {
      return json(sale);
    }

    if (/\/api\/sales\/\d+$/.test(path)) {
      return json(sale);
    }

    if (path.endsWith('/api/settings/pricing-policies')) {
      return json({});
    }

    if (path.endsWith('/api/settings/allow-negative-stock')) {
      return json({ allowed: false });
    }

    if (path.endsWith('/api/settings/return-window-days')) {
      return json({ days: 30 });
    }

    if (path.endsWith('/api/settings/cash-advance-commission')) {
      return json({ transferCommissionPct: 5, cashCommissionPct: 7 });
    }

    if (path.endsWith('/api/health')) {
      return json({ status: 'Healthy' });
    }

    if (path.startsWith('/hubs/')) {
      return new Response('', { status: 404 });
    }

    if (method !== 'GET') {
      return json({ ok: true });
    }

    return json({});
  };
}
