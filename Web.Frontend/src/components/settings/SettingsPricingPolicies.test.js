// Bloque 6 — 16 configuración de moneda (S4/S9): el redondeo de divisa secundaria solo
// se ofrece en modo Dual; en Single el bloque desaparece.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import SettingsPricingPolicies from './SettingsPricingPolicies.jsx';

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

const SINGLE_VES = {
  mode: 'Single',
  primaryCurrencyCode: 'VES',
  primaryCurrencySymbol: 'Bs.S',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

function seedProfile(profile) {
  storage.set('monetary_profile_client', JSON.stringify(profile));
}

function renderPricingPolicies() {
  return renderToString(
    React.createElement(SettingsPricingPolicies, {
      isAdmin: true,
      setMessage: () => {},
    })
  );
}

describe('Bloque 6 — 16 Políticas de precios (S4/S9)', () => {
  beforeEach(() => storage.clear());

  it('oculta Redondeo divisa (Detal/Mayor) en Single', () => {
    seedProfile(SINGLE_VES);
    const html = renderPricingPolicies();

    assert.match(html, /Redondeo efectivo Bs\.S \(proyección\)/);
    assert.doesNotMatch(html, /Redondeo divisa \(Detal\/Mayor\)/);
  });

  it('conserva Redondeo divisa (Detal/Mayor) en Dual', () => {
    seedProfile(DUAL_USD_VES);

    assert.match(renderPricingPolicies(), /Redondeo divisa \(Detal\/Mayor\)/);
  });
});
