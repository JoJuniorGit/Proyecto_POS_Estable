// S11 Web parity: POS shows live lock banners and disables starting/completing/holding sales
// while system sales are locked from Cierre.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import ShiftLockBanners from '../components/shared/ShiftLockBanners.jsx';
import SummaryPanel from '../components/pos/SummaryPanel.jsx';
import { CartProvider } from '../context/CartContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';
import { AuthProvider } from '../context/AuthContext';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const posSource = fs.readFileSync(path.resolve(__dirname, 'PosPage.jsx'), 'utf-8');

let cachedSale = null;
const profileStore = new Map();
globalThis.window = {
  localStorage: {
    getItem: (key) => (profileStore.has(key) ? profileStore.get(key) : null),
    setItem: (key, value) => profileStore.set(key, value),
    removeItem: (key) => profileStore.delete(key),
  },
};
globalThis.sessionStorage = {
  getItem(key) {
    if (key === 'active_pos_sale_cache') {
      return cachedSale ? JSON.stringify(cachedSale) : null;
    }
    return null;
  },
  setItem() {},
  removeItem() {},
  clear() {},
};

const SALES_LOCK_MESSAGE = 'Las ventas están cerradas temporalmente en este turno desde la sección de Cierre.';
const CASH_LOCK_MESSAGE = 'Las operaciones en efectivo están bloqueadas en este turno desde la sección de Cierre.';

function renderBanners(locks) {
  return renderToString(<ShiftLockBanners locks={locks} testIdPrefix="pos" />)
    .replace(/<!--[\s\S]*?-->/g, '');
}

function renderSummary(salesLocked) {
  cachedSale = {
    id: 31,
    status: 'Pending',
    items: [{ id: 1, productId: 1, name: 'Producto', quantity: 1, unitPrice: 10, subtotal: 10 }],
    subtotal: 10,
    totalUSD: 10,
    totalBsS: 500,
    appliedRate: 50,
    effectiveTotalUSD: 10,
  };
  return renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <CartProvider>
          <SummaryPanel onCheckout={() => {}} onHold={() => {}} salesLocked={salesLocked} />
        </CartProvider>
      </ExchangeRateProvider>
    </AuthProvider>
  ).replace(/<!--[\s\S]*?-->/g, '');
}

describe('POS operational lock UI [S11]', () => {
  beforeEach(() => profileStore.clear());

  it('1. renders both lock banners with the required copy and sales first', () => {
    const html = renderBanners({ isSalesLocked: true, isCashOperationsLocked: true });

    assert.match(html, /data-testid="pos-sales-lock-banner"/);
    assert.match(html, /Ventas cerradas desde Cierre/);
    assert.match(html, /data-testid="pos-cash-lock-banner"/);
    assert.match(html, /Operaciones en efectivo bloqueadas desde Cierre — solo pagos electrónicos/);
    assert.ok(html.includes(SALES_LOCK_MESSAGE));
    assert.ok(html.includes(CASH_LOCK_MESSAGE));
    assert.ok(html.indexOf('pos-sales-lock-banner') < html.indexOf('pos-cash-lock-banner'));
  });

  it('2. renders nothing when both locks are inactive', () => {
    assert.strictEqual(renderBanners({ isSalesLocked: false, isCashOperationsLocked: false }), '');
  });

  it('3. sales lock disables Cobrar and Guardar with the backend explanation', () => {
    const lockedHtml = renderSummary(true);
    const checkoutButton = lockedHtml.match(/<button[^>]*checkout-btn[^>]*>[\s\S]*?<\/button>/)?.[0];
    const holdButton = lockedHtml.match(/<button[^>]*btn-hold-action[^>]*>[\s\S]*?<\/button>/)?.[0];
    assert.ok(checkoutButton, 'Cobrar button must render');
    assert.ok(holdButton, 'Guardar button must render');
    assert.match(checkoutButton, /disabled=""/);
    assert.match(holdButton, /disabled=""/);
    assert.ok(checkoutButton.includes(SALES_LOCK_MESSAGE));
    assert.ok(holdButton.includes(SALES_LOCK_MESSAGE));

    const unlockedHtml = renderSummary(false);
    const unlockedCheckout = unlockedHtml.match(/<button[^>]*checkout-btn[^>]*>[\s\S]*?<\/button>/)?.[0];
    const unlockedHold = unlockedHtml.match(/<button[^>]*btn-hold-action[^>]*>[\s\S]*?<\/button>/)?.[0];
    assert.doesNotMatch(unlockedCheckout, /disabled=""/);
    assert.doesNotMatch(unlockedHold, /disabled=""/);
  });

  it('4. PosPage wires locks into banners, hotkeys, product start and hold/checkout actions', () => {
    assert.match(posSource, /useShiftOperationalLocks\(\)/);
    assert.match(posSource, /<ShiftLockBanners locks=\{operationalLocks\} testIdPrefix="pos" \/>/);
    assert.match(posSource, /salesLocked=\{isSalesLocked\}/);
    assert.match(posSource, /onCheckout: \(\) => \{\s*\n\s*if \(isSalesLocked\) \{\s*\n\s*setError\(SHIFT_LOCK_MESSAGES\.salesLocked\);/);
    assert.match(posSource, /onHold: \(\) => \{\s*\n\s*if \(isSalesLocked\) \{\s*\n\s*setError\(SHIFT_LOCK_MESSAGES\.salesLocked\);/);
    assert.match(posSource, /const handleSelectProduct = \(product\) => \{\s*\n\s*if \(isSalesLocked\) \{/);
    assert.match(posSource, /const handleScannedCode = async \(code\) => \{\s*\n\s*if \(isSalesLocked\) \{/);
    assert.match(posSource, /const handleOpenCheckout = \(\) => \{\s*\n\s*if \(isSalesLocked\) \{/);
    assert.match(posSource, /const handleOpenHold = \(\) => \{\s*\n\s*if \(isSalesLocked\) \{/);
    assert.match(posSource, /onSelectVariant=\{\(variant\) => \{\s*\n\s*if \(isSalesLocked\) \{/);
  });
});
