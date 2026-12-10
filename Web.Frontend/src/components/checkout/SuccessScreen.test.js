import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import React from 'react';
import { renderToString } from 'react-dom/server';
import SuccessScreen from './SuccessScreen.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const cssPath = path.resolve(__dirname, '../ui/SuccessScreen.css');

describe('SuccessScreen (structural, SSR)', () => {
  it('1. renders invoice badge, Enter hint, and no decorative emojis', () => {
    const html = renderToString(
      React.createElement(SuccessScreen, {
        invoiceNumber: 42,
        onClose: () => {},
      })
    );

    assert.match(html, /¡Venta Completada!/);
    assert.match(html, /Factura N° 000042/);
    assert.match(html, /Enter para continuar/);
    assert.match(html, /class="[^"]*success-modal[^"]*"/);
    assert.ok(!/[\u{1F300}-\u{1FAFF}\u{2600}-\u{27BF}]/u.test(html), 'must not render decorative emojis');
  });

  it('2. applies tabular-nums in SuccessScreen.css', () => {
    const css = fs.readFileSync(cssPath, 'utf8');
    assert.match(css, /font-variant-numeric:\s*tabular-nums/);
  });
});
