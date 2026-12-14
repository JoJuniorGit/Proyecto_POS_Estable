// Bloque 6 — 16 configuración de moneda (S4/S9): Autoguardado, vista previa sans/tabular,
// tarjetas planas y el bloque Divisa oculto en modo Single.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import SettingsCurrencyFormat from './SettingsCurrencyFormat.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const css = fs.readFileSync(path.resolve(__dirname, 'SettingsPage.css'), 'utf-8');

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

function renderCurrencyFormat() {
  return renderToString(
    React.createElement(SettingsCurrencyFormat, {
      currencyFormat: 'Venezuelan',
      handleFormatChange: () => {},
      formatBsS: (amount) => `Bs.S ${amount}`,
      formatUSD: (amount) => `$ ${amount}`,
    })
  );
}

describe('Bloque 6 — 16 configuración de moneda (S4/S9)', () => {
  beforeEach(() => storage.clear());

  it('en Single muestra Autoguardado y Moneda Local sin el bloque Divisa', () => {
    seedProfile(SINGLE_VES);
    const html = renderCurrencyFormat();

    assert.match(html, /Autoguardado/);
    assert.match(html, /Moneda Local/);
    assert.doesNotMatch(html, /Divisa/);
  });

  it('en Dual muestra Divisa y mantiene Autoguardado', () => {
    seedProfile(DUAL_USD_VES);
    const html = renderCurrencyFormat();

    assert.match(html, /Divisa/);
    assert.match(html, /Autoguardado/);
  });

  it('usa sans/tabular-nums en la vista previa y superficies planas', () => {
    const previewBlock = css.match(/\.set-preview-value\s*\{[^}]*\}/)?.[0] ?? '';

    assert.ok(previewBlock, 'debe existir el bloque .set-preview-value');
    assert.doesNotMatch(previewBlock, /font-family:\s*var\(--font-mono\)/);
    assert.match(previewBlock, /font-variant-numeric:\s*tabular-nums/);
    assert.match(css, /\.set-card\s*\{[^}]*box-shadow:\s*none/);
    assert.match(css, /\.set-page \.ent-table-card\s*\{[^}]*box-shadow:\s*none/);
  });
});
