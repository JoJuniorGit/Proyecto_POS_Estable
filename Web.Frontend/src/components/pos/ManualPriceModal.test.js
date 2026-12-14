import test from 'node:test';
import assert from 'node:assert/strict';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import {
  coerceQuantityTextForProduct,
  computeManualPriceComparison,
  deriveManualPriceValues,
  sanitizeQuantityText,
  submitManualPriceItem,
  syncManualPriceOnLocalChange,
  syncManualPriceOnUsdChange,
  validateManualPriceQuantity,
} from './manualPriceLogic.js';
import ManualPriceModal from './ManualPriceModal.jsx';
import { AuthorizationProvider } from '../authorization/AuthorizationProvider.jsx';
import { createIdempotentAttemptHolder, generateIdempotencyKey } from '../../utils/idempotency.js';
import ManualPriceRolesSection, { buildManualPriceRolesPayload } from '../settings/ManualPriceRolesSection.jsx';

test('syncManualPriceOnUsdChange — typing USD updates Bs.S with 2-decimal ceiling and preserves raw USD text', () => {
  const step1 = syncManualPriceOnUsdChange('1.', { exchangeRate: 936.36, isSingleMode: false });
  assert.equal(step1.usdText, '1.');
  assert.equal(step1.localText, '936.36');
  assert.equal(step1.lastEditedCurrency, 'USD');

  const stepComma = syncManualPriceOnUsdChange('1,5', { exchangeRate: 936.36, isSingleMode: false });
  assert.equal(stepComma.usdText, '1,5');
  assert.equal(stepComma.localText, '1404.54');

  const cleared = syncManualPriceOnUsdChange('', { exchangeRate: 936.36, isSingleMode: false });
  assert.equal(cleared.usdText, '');
  assert.equal(cleared.localText, '');
  assert.equal(cleared.lastEditedCurrency, null);
});

test('syncManualPriceOnLocalChange — typing Bs.S updates USD without overwriting exact Bs.S text', () => {
  const next = syncManualPriceOnLocalChange('1000,5', { exchangeRate: 936.36 });
  assert.equal(next.localText, '1000,5');
  assert.equal(next.usdText, '1.0685');
  assert.equal(next.lastEditedCurrency, 'VES');

  const cleared = syncManualPriceOnLocalChange('', { exchangeRate: 936.36 });
  assert.equal(cleared.localText, '');
  assert.equal(cleared.usdText, '');
  assert.equal(cleared.lastEditedCurrency, null);
});

test('deriveManualPriceValues — Dual & Single modes + integer vs fractional quantity validation', () => {
  const dual = deriveManualPriceValues({
    usdText: '3.33',
    localText: '166.50',
    exchangeRate: 50,
    isSingleMode: false,
    quantityText: '2',
    isFractional: false,
    lastEditedCurrency: 'USD',
  });
  assert.equal(dual.ok, true);
  assert.equal(dual.unitPriceUsd, 3.33);
  assert.equal(dual.unitPriceLocal, 166.5);
  assert.equal(dual.quantity, 2);

  const badQty = deriveManualPriceValues({
    usdText: '5',
    localText: '250',
    exchangeRate: 50,
    isSingleMode: false,
    quantityText: '1.5',
    isFractional: false,
  });
  assert.equal(badQty.ok, false);
  assert.match(badQty.error, /enteras/i);

  const single = deriveManualPriceValues({
    usdText: '12.50',
    localText: '',
    exchangeRate: 0,
    isSingleMode: true,
    quantityText: '1.25',
    isFractional: true,
  });
  assert.equal(single.ok, true);
  assert.equal(single.unitPriceUsd, 12.5);
  assert.equal(single.unitPriceLocal, 12.5);
  assert.equal(single.quantity, 1.25);
});

test('cantidad entera — bloquea/rechaza decimales y acepta enteros >= 1', () => {
  assert.equal(sanitizeQuantityText('1.5', false), null);
  assert.equal(sanitizeQuantityText('0,5', false), null);
  assert.equal(sanitizeQuantityText('abc', false), null);
  assert.equal(sanitizeQuantityText('3', false), '3');

  const decimal = validateManualPriceQuantity('1.5', false);
  assert.equal(decimal.ok, false);
  assert.equal(decimal.error, 'Este producto solo admite cantidades enteras.');

  const one = validateManualPriceQuantity('1', false);
  assert.equal(one.ok, true);
  assert.equal(one.quantity, 1);
  assert.equal(validateManualPriceQuantity('3', false).quantity, 3);

  const derivedDecimal = deriveManualPriceValues({
    usdText: '5',
    localText: '250',
    exchangeRate: 50,
    isSingleMode: false,
    quantityText: '1.5',
    isFractional: false,
  });
  assert.equal(derivedDecimal.ok, false);
});

test('cantidad fraccionaria — acepta . y , hasta 3 decimales y recalcula el total de línea', () => {
  assert.equal(sanitizeQuantityText('0.5', true), '0.5');
  assert.equal(sanitizeQuantityText('0,75', true), '0,75');
  assert.equal(sanitizeQuantityText('1.250', true), '1.250');
  assert.equal(sanitizeQuantityText('0.', true), '0.');
  assert.equal(sanitizeQuantityText('0,', true), '0,');
  assert.equal(sanitizeQuantityText('1.2345', true), null);

  const derived = deriveManualPriceValues({
    usdText: '10',
    localText: '500',
    exchangeRate: 50,
    isSingleMode: false,
    quantityText: '0,75',
    isFractional: true,
    lastEditedCurrency: 'USD',
  });
  assert.equal(derived.ok, true);
  assert.equal(derived.quantity, 0.75);
  assert.equal(derived.unitPriceUsd, 10);

  const comparison = computeManualPriceComparison({
    product: { priceUSD: 10, priceBsS: 500 },
    derived,
    exchangeRate: 50,
    isSingleMode: false,
  });
  assert.equal(comparison.lineTotalUsd, 7.5);
  assert.equal(comparison.lineTotalLocal, 375);
});

test('cambiar de fraccionario con 0.5 a no fraccionario ajusta la cantidad a entera', () => {
  assert.equal(coerceQuantityTextForProduct('0.5', false), '1');
  assert.equal(coerceQuantityTextForProduct('0,5', false), '1');
  assert.equal(coerceQuantityTextForProduct('0,5', true), '0,5');
  assert.equal(coerceQuantityTextForProduct('3', false), '3');
});

test('computeManualPriceComparison & ManualPriceModal SSR — renders Base Price, Desired Manual Price, variation, and line total for qty > 1', () => {
  const product = { id: 42, name: 'Harina Mary 900gr', sku: '7591473005393', priceUSD: 1.25, priceBsS: 1170.45, isFractional: false };
  const derived = deriveManualPriceValues({
    usdText: '1.00',
    localText: '936.36',
    exchangeRate: 936.36,
    isSingleMode: false,
    quantityText: '3',
    isFractional: false,
    lastEditedCurrency: 'USD',
  });

  const cmp = computeManualPriceComparison({
    product,
    derived,
    exchangeRate: 936.36,
    isSingleMode: false,
  });

  assert.equal(cmp.baseUsd, 1.25);
  assert.equal(cmp.baseLocal, 1170.45);
  assert.equal(cmp.desiredUsd, 1);
  assert.equal(cmp.desiredLocal, 936.36);
  assert.equal(cmp.direction, 'lower');
  assert.equal(cmp.deltaUsd, -0.25);
  assert.equal(Math.round(cmp.deltaPct), -20);
  assert.equal(cmp.lineTotalUsd, 3);
  assert.equal(cmp.lineTotalLocal, 2809.08);

  const html = renderToStaticMarkup(
    React.createElement(
      AuthorizationProvider,
      null,
      React.createElement(ManualPriceModal, {
        isOpen: true,
        onClose: () => {},
        currentSale: { id: 10, appliedRate: 936.36 },
        exchangeRate: 936.36,
        initialProduct: product,
      }),
    ),
  );
  assert.match(html, /PRECIO BASE \(CATÁLOGO\)/);
  assert.match(html, /PRECIO MANUAL DESEADO/);
  assert.match(html, /7591473005393/);
  assert.match(html, /Tasa:/);
  assert.match(html, /data-testid="manual-price-rate-chip"/);
  assert.match(html, /Tasa: Bs\.S 936,36 \/ USD/);
  assert.match(html, /data-testid="manual-price-usd-input"/);
  assert.match(html, /data-testid="manual-price-local-input"/);
  assert.match(html, /data-testid="manual-price-qty"/);
  assert.match(html, /Cantidad/);
  assert.match(html, /class="mp-required"/);
  assert.match(html, /class="mp-grid-2"/);
  assert.match(html, /class="mp-footer"/);
  assert.match(html, /data-testid="manual-price-submit-btn"/);
  assert.match(html, /\(entera\)/);
  assert.match(html, /inputMode="numeric"/);
});

test('ManualPriceModal SSR — producto fraccionario muestra peso/decimal y unidad con inputMode decimal', () => {
  const fractionalProduct = {
    id: 43,
    name: 'Queso Gouda',
    sku: 'KG-1',
    priceUSD: 12,
    priceBsS: 600,
    isFractional: true,
    unitOfMeasure: 1,
  };

  const html = renderToStaticMarkup(
    React.createElement(
      AuthorizationProvider,
      null,
      React.createElement(ManualPriceModal, {
        isOpen: true,
        onClose: () => {},
        currentSale: { id: 10, appliedRate: 50 },
        exchangeRate: 50,
        initialProduct: fractionalProduct,
      }),
    ),
  );

  assert.match(html, /Cantidad/);
  assert.match(html, /class="mp-required"/);
  assert.match(html, /Tasa: Bs\.S 50,00 \/ USD/);
  assert.match(html, /\(peso \/ decimal · Kg\)/);
  assert.match(html, /inputMode="decimal"/);
});

test('submitManualPriceItem — 403 ManualPriceOverride triggers startWait and retries with SAME Idempotency-Key and X-Authorization-Token', async () => {
  const holder = createIdempotentAttemptHolder(() => generateIdempotencyKey('sale-item'));
  const calls = [];
  const addItemFn = async (saleId, productId, qty, rate, idempotencyKey, authToken, customPrices) => {
    calls.push({ saleId, productId, qty, rate, idempotencyKey, authToken, customPrices });
    if (!authToken) {
      const err = new Error('Requiere autorización');
      err.status = 403;
      err.authorizationRequired = true;
      err.authorizationAction = 'ManualPriceOverride';
      throw err;
    }
    return { id: saleId, items: [{ id: 9, productId, quantity: qty, isCustomPrice: true }] };
  };

  let capturedContext = null;
  const startWait = async ({ context, retry }) => {
    capturedContext = context;
    await retry('auth-token-xyz');
    // Contrato real de AuthorizationProvider: el grant liquida con ok:true.
    return { ok: true };
  };

  const result = await submitManualPriceItem({
    saleId: 77,
    product: { id: 42, name: 'Harina PAN' },
    quantity: 1,
    unitPriceUsd: 5,
    unitPriceLocal: 250,
    exchangeRate: 50,
    idempotencyHolder: holder,
    addItemFn,
    startWait,
  });

  assert.equal(result.status, 'succeeded');
  assert.equal(calls.length, 2);
  assert.equal(calls[0].idempotencyKey, calls[1].idempotencyKey);
  assert.equal(calls[0].authToken, null);
  assert.equal(calls[1].authToken, 'auth-token-xyz');
  assert.equal(capturedContext.actionType, 'ManualPriceOverride');
  assert.equal(capturedContext.productId, 42);
});

test('submitManualPriceItem — cantidad fraccionaria viaja exacta al payload y al contexto 403', async () => {
  const holder = createIdempotentAttemptHolder(() => generateIdempotencyKey('sale-item'));
  const calls = [];
  const addItemFn = async (saleId, productId, qty, rate, idempotencyKey, authToken, customPrices) => {
    calls.push({ saleId, productId, qty, rate, idempotencyKey, authToken, customPrices });
    if (!authToken) {
      const err = new Error('Requiere autorización');
      err.status = 403;
      err.authorizationRequired = true;
      err.authorizationAction = 'ManualPriceOverride';
      throw err;
    }
    return { id: saleId, items: [{ id: 9, productId, quantity: qty, isCustomPrice: true }] };
  };

  let capturedContext = null;
  const startWait = async ({ context, retry }) => {
    capturedContext = context;
    await retry('auth-token-frac');
    return { ok: true };
  };

  const result = await submitManualPriceItem({
    saleId: 77,
    product: { id: 42, name: 'Queso Gouda' },
    quantity: 0.5,
    unitPriceUsd: 10,
    unitPriceLocal: 500,
    exchangeRate: 50,
    idempotencyHolder: holder,
    addItemFn,
    startWait,
  });

  assert.equal(result.status, 'succeeded');
  assert.equal(calls.length, 2);
  assert.equal(calls[0].qty, 0.5);
  assert.equal(calls[1].qty, 0.5);
  assert.equal(calls[0].idempotencyKey, calls[1].idempotencyKey);
  assert.equal(capturedContext.quantity, 0.5);
  assert.equal(capturedContext.customUnitPriceUsd, 10);
  assert.equal(capturedContext.customUnitPriceLocal, 500);
});

test('ManualPriceRolesSection — buildManualPriceRolesPayload always keeps Admin and SSR renders Admin disabled', () => {
  assert.deepEqual(
    buildManualPriceRolesPayload({ managerAllowed: false, cashierAllowed: false }),
    ['Admin'],
  );
  assert.deepEqual(
    buildManualPriceRolesPayload({ managerAllowed: true, cashierAllowed: true }),
    ['Admin', 'Manager', 'Cashier'],
  );

  const html = renderToStaticMarkup(React.createElement(ManualPriceRolesSection, { isAdmin: true }));
  assert.match(html, /Permisos de Precio Manual/);
  assert.match(html, /data-testid="manual-price-role-admin"/);
  assert.match(html, /disabled=""/);
});
