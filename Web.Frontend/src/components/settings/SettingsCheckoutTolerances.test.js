import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import { parseToleranceBsS } from '../../services/settingsApi.js';
import SettingsCheckoutTolerances, { isCheckoutTolerancesDirty } from './SettingsCheckoutTolerances.jsx';

describe('SettingsCheckoutTolerances', () => {
  it('validates tolerance values strictly in [0.00, 50.00]', () => {
    assert.strictEqual(parseToleranceBsS('0'), 0);
    assert.strictEqual(parseToleranceBsS('0,00'), 0);
    assert.strictEqual(parseToleranceBsS('1.50'), 1.5);
    assert.strictEqual(parseToleranceBsS('50.00'), 50);
    assert.strictEqual(parseToleranceBsS('50.01'), null);
    assert.strictEqual(parseToleranceBsS('-1'), null);
    assert.strictEqual(parseToleranceBsS('abc'), null);
  });

  it('tracks dirty state across the 4 numeric fields and the electronic toggle', () => {
    const saved = {
      saleUnderpaymentToleranceBsS: 1,
      saleOverpaymentToleranceBsS: 1,
      changeShortfallToleranceBsS: 1,
      changeOverpaymentToleranceBsS: 1,
      applySaleTolerancesToElectronicMethods: false,
    };
    const clean = {
      saleUnderpaymentToleranceBsS: '1.00',
      saleOverpaymentToleranceBsS: '1.00',
      changeShortfallToleranceBsS: '1.00',
      changeOverpaymentToleranceBsS: '1.00',
      applySaleTolerancesToElectronicMethods: false,
    };
    assert.strictEqual(isCheckoutTolerancesDirty(clean, saved), false);
    assert.strictEqual(isCheckoutTolerancesDirty({ ...clean, saleOverpaymentToleranceBsS: '1.50' }, saved), true);
    assert.strictEqual(isCheckoutTolerancesDirty({ ...clean, applySaleTolerancesToElectronicMethods: true }, saved), true);
  });

  it('renders the 4 Bs.S tolerance fields, electronic toggle, and disabled save button cleanly', () => {
    const html = renderToString(<SettingsCheckoutTolerances isAdmin={false} />);
    assert.match(html, /Tolerancias de cobro y vuelto \(Bs\.S\)/);
    assert.match(html, /Impago en venta/);
    assert.match(html, /Sobrepago sin vuelto/);
    assert.match(html, /Vuelto faltante \(excedente\)/);
    assert.match(html, /Sobre-vuelto permitido/);
    assert.match(html, /Aplicar tolerancias de venta a métodos electrónicos/);
    assert.match(html, /<button[^>]*disabled[^>]*>Guardar tolerancias<\/button>/);
  });
});
