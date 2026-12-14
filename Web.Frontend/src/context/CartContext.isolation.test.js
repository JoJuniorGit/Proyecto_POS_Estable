// LOTE 22C (S4): aislamiento del carrito entre cajeros. El runner no dispone de DOM, así que la
// transición y la limpieza del almacenamiento se prueban como funciones puras y el montaje real
// del provider (SSR) confirma que la restauración inicial del MISMO usuario no se descarta.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import {
  CartProvider,
  clearCartForSessionChange,
  clearPersistedCartState,
  shouldClearCartOnSessionChange,
  useCartState,
} from './CartContext.jsx';
import { ExchangeRateProvider } from './ExchangeRateContext';
import { AuthProvider } from './AuthContext';

let cachedSale = null;
let storedProfile = null;

function createStorage(seed = {}) {
  const map = new Map(Object.entries(seed));
  return {
    getItem: (key) => (map.has(key) ? map.get(key) : null),
    setItem: (key, value) => { map.set(key, String(value)); },
    removeItem: (key) => { map.delete(key); },
    clear: () => { map.clear(); },
    has: (key) => map.has(key),
  };
}

function CartProbe() {
  const { currentSale, selectedItemId, pendingRecovery } = useCartState();
  return <span id="cart-probe">{`${currentSale?.id ?? 'none'}|${selectedItemId ?? 'none'}|${pendingRecovery?.saleId ?? 'none'}`}</span>;
}

function renderProviderProbe() {
  return renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <CartProvider>
          <CartProbe />
        </CartProvider>
      </ExchangeRateProvider>
    </AuthProvider>
  );
}

describe('CartContext session isolation [LOTE 22C S4]', () => {
  it('1. clears only on logout or authenticated user change, never on the initial same-user restore', () => {
    assert.strictEqual(shouldClearCartOnSessionChange(7, 7), false, 'initial same-user restore is preserved');
    assert.strictEqual(shouldClearCartOnSessionChange(undefined, 7), false, 'first login has nothing to clear');
    assert.strictEqual(shouldClearCartOnSessionChange(null, 7), false, 'login after an already-cleared logout');
    assert.strictEqual(shouldClearCartOnSessionChange(7, null), true, 'logout clears the cart');
    assert.strictEqual(shouldClearCartOnSessionChange(7, 8), true, 'cashier switch clears the cart');
  });

  it('2. removes every persisted cart key through the storage surface', () => {
    const storage = createStorage({
      active_pos_sale_id: '31',
      active_pos_sale_cache: '{"id":31}',
      active_pos_has_items: 'true',
      pos_user_profile: '{"id":7}',
    });

    clearPersistedCartState(storage);

    assert.strictEqual(storage.has('active_pos_sale_id'), false);
    assert.strictEqual(storage.has('active_pos_sale_cache'), false);
    assert.strictEqual(storage.has('active_pos_has_items'), false);
    assert.strictEqual(storage.has('pos_user_profile'), true, 'unrelated session state is untouched');
  });

  it('3. provider-level: a same-user restored cart is still exposed on mount', () => {
    cachedSale = { id: 31, status: 'Pending', items: [], cashierId: 7, totalUSD: 10, totalBsS: 500 };
    storedProfile = JSON.stringify({ id: 7, name: 'Ana', role: 'Cashier' });

    globalThis.window = {};
    globalThis.sessionStorage = createStorage({
      pos_user_profile: storedProfile,
      active_pos_sale_cache: JSON.stringify(cachedSale),
      active_pos_sale_id: '31',
    });

    try {
      const html = renderProviderProbe();
      assert.match(html, /31\|none\|none/, 'the restored same-user sale remains active');
    } finally {
      delete globalThis.window;
      delete globalThis.sessionStorage;
    }
  });

  it('4. provider-level: the logout/switch cleanup clears every surface, including pendingExchange', () => {
    const storage = createStorage({
      active_pos_sale_id: '31',
      active_pos_sale_cache: '{"id":31}',
      active_pos_has_items: 'true',
    });
    const calls = [];
    const set = (name, value) => calls.push([name, value]);
    const ref = { current: 4 };
    let snapshotCleared = 0;
    let exchangeCleared = 0;

    clearCartForSessionChange({
      cartRequestIdRef: ref,
      setCurrentSale: (value) => set('sale', value),
      setSelectedItemId: (value) => set('selectedItemId', value),
      setPendingRecovery: (value) => set('pendingRecovery', value),
      setRecoveryResolved: (value) => set('recoveryResolved', value),
      setRecoveryError: (value) => set('recoveryError', value),
      setRecoveryProcessing: (value) => set('recoveryProcessing', value),
      setError: (value) => set('error', value),
      setLoading: (value) => set('loading', value),
      clearSnapshot: () => { snapshotCleared += 1; },
      storage,
      clearExchange: () => { exchangeCleared += 1; },
    });

    assert.strictEqual(ref.current, 5, 'in-flight cart responses are invalidated');
    assert.deepStrictEqual(calls, [
      ['sale', null],
      ['selectedItemId', null],
      ['pendingRecovery', null],
      ['recoveryResolved', true],
      ['recoveryError', null],
      ['recoveryProcessing', false],
      ['error', null],
      ['loading', false],
    ]);
    assert.strictEqual(snapshotCleared, 1, 'the recovery snapshot/data is discarded');
    assert.strictEqual(storage.has('active_pos_sale_id'), false);
    assert.strictEqual(storage.has('active_pos_sale_cache'), false);
    assert.strictEqual(storage.has('active_pos_has_items'), false);
    assert.strictEqual(exchangeCleared, 1, 'pendingExchange lives in ExchangeReturnContext');
  });

  it('5. the provider effect calls the cleanup only on a real logout/switch and guards late restores', () => {
    const __dirname = path.dirname(fileURLToPath(import.meta.url));
    const source = fs.readFileSync(path.resolve(__dirname, 'CartContext.jsx'), 'utf-8');

    assert.match(source, /shouldClearCartOnSessionChange\(previousUserId, nextUserId\)/);
    assert.match(source, /clearCartForSessionChange\(\{/);
    assert.match(source, /userIdRef\.current !== saleUserId/);
    assert.match(source, /userIdRef\.current !== restoreUserId/);
  });
});
