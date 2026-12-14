// Bloque 8 — 20 configuración/sistema: pill Autoguardado y checkbox Enterprise del Cajero.
import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import ManualPriceRolesSection from './ManualPriceRolesSection.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const settingsCss = fs.readFileSync(
  path.resolve(__dirname, '../../pages/SettingsPage.css'),
  'utf-8',
);

describe('Bloque 8 — Permisos de Precio Manual', () => {
  it('1. muestra la pill Autoguardado y el checkbox Cajero con estilo Enterprise', () => {
    const html = renderToString(<ManualPriceRolesSection isAdmin />);

    assert.match(html, /Permisos de Precio Manual/);
    assert.match(html, /Autoguardado/);
    assert.match(
      html,
      /class="set-enterprise-checkbox"[^>]*data-testid="manual-price-role-cashier"/,
    );
    assert.match(
      html,
      /class="set-enterprise-checkbox"[^>]*data-testid="manual-price-role-manager"/,
    );
    assert.match(settingsCss, /\.set-page \.set-enterprise-checkbox:checked[\s\S]*?#7C3AED/);
  });

  it('2. no renderiza nada para perfiles sin administración', () => {
    assert.equal(renderToString(<ManualPriceRolesSection isAdmin={false} />), '');
  });

  it('3. mantiene tarjetas planas y el botón crítico ámbar con contraste WCAG', () => {
    assert.match(settingsCss, /\.set-card \{[\s\S]*?box-shadow: none/);
    assert.match(settingsCss, /\.set-btn-warning \{[\s\S]*?background: #FFFBEB/);
    assert.match(settingsCss, /\.set-btn-warning \{[\s\S]*?color: #78350F/);
    assert.match(
      settingsCss,
      /\[data-theme="dark"\] \.set-btn-warning \{[\s\S]*?background: rgba\(245, 158, 11, 0\.15\)/,
    );
    assert.match(
      settingsCss,
      /\[data-theme="dark"\] \.set-btn-warning \{[\s\S]*?color: #FDE68A/,
    );
  });
});
