// Bloque 7 — 18 configuración de inventario (S1-S3): inputs compactos con sufijo
// integrado, CTAs neutros sin cambios válidos y consistencia de las tarjetas.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import SettingsInventoryRules, { parseDays, sanitizeDaysInput, isDaysDirty } from './SettingsInventoryRules.jsx';

function renderPanel() {
  return renderToString(
    React.createElement(SettingsInventoryRules, { isAdmin: true, setMessage: () => {} })
  );
}

describe('18 configuración de inventario (S1-S3)', () => {
  it('renderiza las cinco tarjetas con badge de ícono', () => {
    const html = renderPanel();

    assert.strictEqual((html.match(/class="set-card-icon"/g) || []).length, 5);
    assert.strictEqual((html.match(/class="set-inv-checkbox"/g) || []).length, 3);
  });

  it('incluye el toggle de automatización de vuelto con su etiqueta y ayuda exactas', () => {
    const html = renderPanel();

    assert.match(html, /Automatizar vuelto para pagos en Bs\.S/);
    assert.match(html, /Los pagos que involucren USD siempre abrirán el modal de vuelto\./);
    assert.match(html, /Automatización de Vuelto/);
  });

  it('usa Autoguardado y el título de devoluciones sin (Días)', () => {
    const html = renderPanel();

    assert.match(html, /Autoguardado/);
    assert.doesNotMatch(html, /Auto-guardado/);
    assert.match(html, /Vigencia de Anticipos y Saldo a Favor/);
    assert.match(html, /Plazo Máximo de Devoluciones/);
    assert.doesNotMatch(html, /\(Días\)/);
  });

  it('integra el sufijo días y restringe los campos a enteros', () => {
    const html = renderPanel();

    assert.strictEqual((html.match(/class="set-inv-days-suffix">días<\/span>/g) || []).length, 2);
    assert.strictEqual((html.match(/class="set-inv-days-suffix">Bs\.S<\/span>/g) || []).length, 4);
    assert.strictEqual((html.match(/inputmode="numeric"/gi) || []).length, 2);
    assert.strictEqual((html.match(/pattern="\[0-9\]\*"/g) || []).length, 2);
    assert.strictEqual((html.match(/maxlength="4"/gi) || []).length, 2);
    assert.doesNotMatch(html, /\(días\)/);
  });

  it('mantiene los CTAs deshabilitados y neutros sin cambios', () => {
    const html = renderPanel();
    const buttons = html.match(/<button[^>]*set-inv-save[^>]*>/g) || [];

    assert.strictEqual(buttons.length, 3);
    for (const button of buttons) {
      assert.match(button, /disabled/);
      assert.doesNotMatch(button, /is-active/);
    }
    assert.match(html, /Guardar vigencia/);
    assert.match(html, /Guardar plazo/);
    assert.match(html, /Guardar tolerancias/);
  });

  it('parsea solo enteros >= 0 dentro del tope', () => {
    assert.strictEqual(parseDays(''), null);
    assert.strictEqual(parseDays('   '), null);
    assert.strictEqual(parseDays('-1'), null);
    assert.strictEqual(parseDays('1.5'), null);
    assert.strictEqual(parseDays('días'), null);
    assert.strictEqual(parseDays(' 30 '), 30);
    assert.strictEqual(parseDays('0'), 0);
    assert.strictEqual(parseDays('3650'), 3650);
    assert.strictEqual(parseDays('3651'), null);
  });

  it('sanea la entrada a dígitos', () => {
    assert.strictEqual(sanitizeDaysInput('12a'), '12');
    assert.strictEqual(sanitizeDaysInput('1 2'), '12');
    assert.strictEqual(sanitizeDaysInput(null), '');
  });

  it('detecta cambios reales contra el valor guardado', () => {
    assert.strictEqual(isDaysDirty('0', 0), false);
    assert.strictEqual(isDaysDirty('30', 30), false);
    assert.strictEqual(isDaysDirty('30', 0), true);
    assert.strictEqual(isDaysDirty('', 5), false);
    assert.strictEqual(isDaysDirty('abc', 5), false);
  });
});
