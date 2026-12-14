import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import React from 'react';
import { renderToString } from 'react-dom/server';
import AuthorizationWaitModal from './AuthorizationWaitModal.jsx';
import { AUTHORIZATION_STRINGS } from '../../services/authorizationFlow.js';

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

const DUAL_USD_COP = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'COP',
  secondaryCurrencySymbol: 'COP',
  isConfigured: true,
};

const SINGLE_COP = {
  mode: 'Single',
  primaryCurrencyCode: 'COP',
  primaryCurrencySymbol: 'COP',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

function useProfile(profile) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

const CONTEXT = {
  saleId: 445,
  productId: 5,
  productName: 'Café molido',
  quantity: 2,
  customUnitPriceUsd: 1.5,
  customUnitPriceLocal: 55.5,
};

function render(overrides = {}) {
  return visibleText(renderToString(React.createElement(AuthorizationWaitModal, {
    isOpen: true,
    phase: 'waiting',
    context: CONTEXT,
    remainingSeconds: 30,
    onCancel: () => {},
    onOpenLocalForm: () => {},
    onCloseLocalForm: () => {},
    onLocalSubmit: () => {},
    onRetry: () => {},
    onRetryExecution: () => {},
    ...overrides,
  })));
}

describe('AuthorizationWaitModal (structural, SSR)', () => {
  it('1. renders the blocking wait state with exact copy, context and countdown', () => {
    const html = render();

    assert.match(html, /role="dialog"/);
    assert.match(html, /aria-modal="true"/);
    assert.match(html, /Esperando autorización remota\.\.\./);
    assert.match(html, /Factura/);
    assert.match(html, /#445/);
    assert.match(html, /Café molido/);
    assert.match(html, /00:30/);
    assert.match(html, /Autorización Local/);
    assert.match(html, /Cancelar/);
    assert.match(html, /La operación continúa automáticamente al aprobarse\./);
    assert.ok(html.indexOf('Cancelar') < html.indexOf('Autorización Local'), 'Cancelar must appear before Autorización Local');
    assert.ok(!html.includes(AUTHORIZATION_STRINGS.rejected), 'waiting state must not show the rejection copy');
  });

  it('1b. renders the petty cash context of the wait (session, category and dual amounts)', () => {
    const html = render({
      context: {
        actionType: 4,
        pettyCashSessionId: 42,
        pettyCashCurrency: 1,
        pettyCashAmountBsS: 1825,
        pettyCashAmountUsd: 50,
        pettyCashCategory: 2,
        terminal: 'Caja-Web-01',
      },
    });

    assert.match(html, /Esperando autorización remota\.\.\./);
    assert.match(html, /Sesión/);
    assert.match(html, /#42/);
    assert.match(html, /Categoría/);
    assert.match(html, /Mantenimiento y Reparaciones/);
    assert.match(html, /Bs\.S 1825\.00/);
    assert.match(html, /\$ 50\.00/);
    assert.ok(!html.includes('Factura'), 'la caja chica no tiene venta asociada');
  });

  it('1c. renders the CreditOverLimit context (sale, customer, financed and available USD)', () => {
    const html = render({
      context: {
        actionType: 3,
        saleId: 77,
        customerId: 7,
        customerName: 'Ana Pérez',
        financedUSD: 200.5,
        availableCreditUSD: 50,
        terminal: 'Caja-Web-01',
      },
    });

    assert.match(html, /Esperando autorización remota\.\.\./);
    assert.match(html, /Factura/);
    assert.match(html, /#77/);
    assert.match(html, /Cliente/);
    assert.match(html, /Ana Pérez/);
    assert.match(html, /Monto a financiar/);
    assert.match(html, /\$ 200\.50/);
    assert.match(html, /Crédito disponible/);
    assert.match(html, /\$ 50\.00/);
  });

  it('2. opens the supervisor credential form and keeps the wait state on invalid credentials', () => {
    const html = render({ isLocalFormOpen: true, localError: AUTHORIZATION_STRINGS.invalidCredentials });

    assert.match(html, /Esperando autorización remota\.\.\./);
    assert.match(html, /placeholder="Usuario"/);
    assert.match(html, /placeholder="Contraseña"/);
    assert.match(html, /Credenciales inválidas o sin privilegios para autorizar\./);
    assert.match(html, /Autorizar/);
    assert.match(html, /Cancelar/);
  });

  it('3. shows the rejection outcome with its optional reason', () => {
    const html = render({ phase: 'rejected', reason: 'Monto fuera de política' });

    assert.match(html, /Solicitud rechazada\./);
    assert.match(html, /Monto fuera de política/);
    assert.ok(!html.includes('Esperando autorización remota...'), 'rejection must replace the wait headline');
  });

  it('4. shows the expiry outcome with a retry action that starts a new request', () => {
    const html = render({ phase: 'expired' });

    assert.match(html, /Expirada/);
    assert.match(html, /Reintentar/);
    assert.match(html, /Cancelar/);
  });

  it('4b. surfaces a failed retry request on the expired state', () => {
    const html = render({ phase: 'expired', retryError: 'No se pudo conectar con el servidor POS.' });

    assert.match(html, /Expirada/);
    assert.match(html, /No se pudo conectar con el servidor POS\./);
    assert.match(html, /Reintentar/);
  });

  it('5. surfaces a failed token retry with the retry action', () => {
    const html = render({ phase: 'granted', retryError: 'No se pudo conectar con el servidor POS.' });

    assert.match(html, /No se pudo conectar con el servidor POS\./);
    assert.match(html, /Reintentar/);
    assert.match(html, /Cancelar/);
  });

  it('6. renders nothing while closed', () => {
    assert.strictEqual(render({ isOpen: false }), '');
  });

  it('7. floors the countdown display instead of showing a ceiling second', () => {
    const html = render({ remainingSeconds: 0.9 });

    assert.match(html, /00:00/);
    assert.ok(!html.includes('00:01'), 'fractional seconds must floor, never ceil');
  });
});

describe('AuthorizationWaitModal — profile-aware context labels (8.211-T4b2b2b)', () => {
  beforeEach(() => storage.clear());

  const CONTEXT_WITH_CURRENCIES = {
    saleId: 445,
    productName: 'Café molido',
    quantity: 2,
    customUnitPriceUsd: 1.5,
    customUnitPriceLocal: 6000,
    pettyCashSessionId: 42,
    pettyCashCategory: 2,
    pettyCashAmountBsS: 1825,
    pettyCashAmountUsd: 50,
  };

  it('8. shows the primary and local labels for a Dual USD/COP profile', () => {
    useProfile(DUAL_USD_COP);
    const html = render({ context: CONTEXT_WITH_CURRENCIES });

    assert.match(html, /Precio USD/);
    assert.match(html, /Precio COP/);
    assert.match(html, /\$ 1,50/);
    assert.match(html, /COP 6000\.00/);
    assert.match(html, /Monto COP/);
    assert.match(html, /COP 1825\.00/);
    assert.match(html, /Monto USD/);
    assert.match(html, /\$ 50\.00/);
  });

  it('9. hides the duplicated USD lines for a Single COP profile', () => {
    useProfile(SINGLE_COP);
    const html = render({ context: CONTEXT_WITH_CURRENCIES });

    assert.match(html, /Precio COP/);
    assert.match(html, /COP 1,50/);
    assert.match(html, /Monto COP/);
    assert.match(html, /COP 1825\.00/);
    assert.doesNotMatch(html, /Precio USD/);
    assert.doesNotMatch(html, /Monto USD/);
    assert.doesNotMatch(html, /\$ /);
  });
});

// Frente 2: el modal del cajero muestra el mismo bloque comparativo base vs. nuevo que la
// notificación del supervisor. El fallback retrocompatible (solicitudes históricas) conserva
// las filas clave-valor intactas.
describe('AuthorizationWaitModal — manual price comparison block (Frente 2)', () => {
  beforeEach(() => storage.clear());

  const MANUAL_PRICE_CONTEXT = {
    actionType: 'ManualPriceOverride',
    saleId: 445,
    productName: 'Harina PAN 1kg',
    quantity: 2,
    sku: 'PAN-1',
    basePriceUsd: 1.5,
    basePriceLocal: 75,
    newPriceUsd: 3.5,
    newPriceLocal: 175,
    exchangeRate: 50,
    customUnitPriceUsd: 3.5,
    customUnitPriceLocal: 175,
  };

  it('10. renders product, SKU, quantity, base price, new price and variation', () => {
    useProfile(DUAL_USD_COP);
    const html = render({ context: MANUAL_PRICE_CONTEXT });

    assert.match(html, /Harina PAN 1kg/);
    assert.match(html, /SKU: PAN-1/);
    assert.match(html, /× 2/);
    assert.match(html, /PRECIO BASE/);
    assert.match(html, /PRECIO NUEVO/);
    assert.match(html, /\$ 1,50/);
    assert.match(html, /COP 75,00/);
    assert.match(html, /\$ 3,50/);
    assert.match(html, /COP 175,00/);
    assert.match(html, /\+133%/);
    assert.doesNotMatch(html, /NaN|undefined/);
  });

  it('11. shows only the active currency in Single mode even when both prices arrive', () => {
    useProfile(SINGLE_COP);
    const html = render({ context: MANUAL_PRICE_CONTEXT });

    assert.match(html, /PRECIO BASE/);
    assert.match(html, /PRECIO NUEVO/);
    assert.match(html, /COP 1,50/);
    assert.match(html, /COP 3,50/);
    assert.doesNotMatch(html, /Precio USD|Precio COP/);
    assert.doesNotMatch(html, /COP 75|COP 175|COP 75,00|COP 175,00/);
  });

  it('12. keeps the key-value rendering clean for historical requests without base price', () => {
    useProfile(DUAL_USD_COP);
    const html = render({
      context: {
        actionType: 'ManualPriceOverride',
        saleId: 445,
        productName: 'Café molido',
        quantity: 1,
        customUnitPriceUsd: 1.5,
        customUnitPriceLocal: 75,
      },
    });

    assert.match(html, /Café molido/);
    assert.doesNotMatch(html, /PRECIO BASE|PRECIO NUEVO|authorization-price-comparison/);
    assert.match(html, /Precio USD/);
    assert.doesNotMatch(html, /NaN|undefined|0,00/);
  });

  it('13. leaves non-manual authorization contexts on the key-value layout', () => {
    useProfile(DUAL_USD_COP);
    const html = render({
      context: {
        actionType: 4,
        pettyCashSessionId: 42,
        pettyCashCategory: 2,
        pettyCashAmountBsS: 1825,
        pettyCashAmountUsd: 50,
      },
    });

    assert.doesNotMatch(html, /PRECIO BASE|PRECIO NUEVO|authorization-price-comparison/);
    assert.match(html, /Sesión/);
    assert.match(html, /#42/);
  });
});