// 30-inventory-promotion (S1/S10): copia exacta, pluralización, campo compuesto `%` y CTA
// deshabilitado fuera de 1..100 o con selección truncada. Render SSR puro: sin jsdom.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import { PromotionModal } from './InventoryHealthPage.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'InventoryHealthPage.jsx'), 'utf-8');
const css = fs.readFileSync(path.resolve(__dirname, 'InventoryHealthPage.css'), 'utf-8');

function stripSsrComments(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function renderPromotion(props = {}) {
  return renderToString(
    React.createElement(PromotionModal, {
      selection: { totalCount: 1, truncated: false },
      percentage: '25',
      onPercentageChange: () => {},
      onClose: () => {},
      onApply: () => {},
      applying: false,
      error: null,
      ...props,
    })
  );
}

function ctaOpeningTag(html) {
  const match = html.match(/<button[^>]*class="ih-promotion-btn-primary"[^>]*>/);
  return match?.[0] || '';
}

function inputOpeningTag(html) {
  const match = html.match(/<input[^>]*id="ih-promotion-percentage"[^>]*>/);
  return match?.[0] || '';
}

describe('PromotionModal — 30 inventory-promotion (S1)', () => {
  it('1. renders the exact title, label and a standalone 1-product copy with pluralization', () => {
    const html = stripSsrComments(renderPromotion({ selection: { totalCount: 1, truncated: false } }));

    assert.match(html, /<h3 id="ih-promotion-title" class="ih-promotion-title">Aplicar promoción \/ descuento<\/h3>/);
    assert.match(html, /Porcentaje de descuento \*/);
    assert.match(
      html,
      /Se aplicará una rebaja porcentual al precio detal USD de\s*<strong class="ih-promotion-count">1 producto<\/strong>\s*en stock muerto\./
    );
    assert.match(html, /Aplicar descuento/);
    assert.match(html, /Cancelar/);
  });

  it('2. pluralizes to 2 productos and keeps the count in the tabular-nums contract', () => {
    const html = stripSsrComments(renderPromotion({ selection: { totalCount: 2, truncated: false } }));

    assert.match(
      html,
      /Se aplicará una rebaja porcentual al precio detal USD de\s*<strong class="ih-promotion-count">2 productos<\/strong>\s*en stock muerto\./
    );
    assert.match(css, /\.ih-promotion-count\s*\{[\s\S]*?font-variant-numeric:\s*tabular-nums/);
  });

  it('3. renders the `%` suffix and the numeric input value', () => {
    const html = renderPromotion({ percentage: '25' });

    assert.match(html, /<span class="ih-percentage-suffix" aria-hidden="true">%<\/span>/);
    const input = inputOpeningTag(html);
    assert.match(input, /type="text"/);
    assert.match(input, /inputMode="numeric"/);
    assert.match(input, /maxlength="6"/i);
    assert.match(input, /value="25"/);
  });

  it('4. keeps `Aplicar descuento` disabled outside 1..100, for blank input and truncated selections', () => {
    for (const percentage of ['0', '101', '', '-5']) {
      const tag = ctaOpeningTag(renderPromotion({ percentage }));
      assert.match(tag, /disabled/, `percentage "${percentage}" must disable the CTA`);
    }

    const truncated = ctaOpeningTag(renderPromotion({
      percentage: '25',
      selection: { totalCount: 1200, truncated: true },
    }));
    assert.match(truncated, /disabled/);
  });

  it('5. keeps `Aplicar descuento` enabled at the 1 and 100 boundaries', () => {
    for (const percentage of ['1', '55', '100']) {
      const tag = ctaOpeningTag(renderPromotion({ percentage }));
      assert.ok(tag, 'the primary CTA must render');
      assert.doesNotMatch(tag, /disabled/, `percentage "${percentage}" must keep the CTA enabled`);
    }
  });

  it('6. wires the percentage input and CTA to the parent callbacks without focusing the close button', () => {
    assert.match(source, /onChange=\{\(event\) => onPercentageChange\(sanitizeIntegerInput\(event\.target\.value, \{ maxLength: 6 \}\)\)\}/);
    assert.match(source, /onPaste=\{\(event\) => \{/);
    assert.match(source, /onClick=\{onApply\}/);
    assert.match(source, /percentageInputRef\.current\?\.focus\(\)/);
    assert.doesNotMatch(source, /autoFocus/);
  });

  it('7. conserva el copy acentuado y el trato formal del modal', () => {
    const html = stripSsrComments(renderPromotion({ selection: { totalCount: 1200, truncated: true } }));

    assert.match(html, /Aplicar promoción \/ descuento/);
    assert.match(html, /Refine la categoría o aumente el umbral\./);
  });
});
