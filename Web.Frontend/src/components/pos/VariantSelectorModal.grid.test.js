import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import { VariantGrid } from './VariantSelectorModal.jsx';

const parent = { id: 1, name: 'Refresco', priceRetailUSD: 2 };
const variants = [
  { id: 10, name: 'Refresco Cola', sku: 'COL-1', stockQuantity: 12, effectivePriceBsS: 100 },
  { id: 11, name: 'Refresco Naranja', sku: 'NAR-1', stockQuantity: 3, effectivePriceBsS: 100 },
  { id: 12, name: 'Refresco Uva', sku: 'UVA-1', stockQuantity: 0, effectivePriceBsS: 100 },
];

describe('VariantSelectorModal — grid accesible', () => {
  const html = renderToString(
    <VariantGrid variants={variants} parentProduct={parent} exchangeRate={50} onSelect={() => {}} />
  ).replace(/<!-- -->/g, '');

  it('1. renderiza una tarjeta <button type="button"> por cada variante', () => {
    assert.strictEqual((html.match(/<button[^>]*class="vs-card"/g) || []).length, variants.length);
    assert.strictEqual((html.match(/type="button"/g) || []).length, variants.length);
  });

  it('2. la variante agotada queda deshabilitada y sin CTA; las demás no', () => {
    assert.strictEqual((html.match(/<button[^>]*disabled/g) || []).length, 1);
    assert.strictEqual((html.match(/Seleccionar/g) || []).length, 2);
    assert.ok(html.includes('Agotado'));
  });

  it('3. muestra SKU y tono de stock bajo/agotado', () => {
    for (const sku of ['COL-1', 'NAR-1', 'UVA-1']) assert.ok(html.includes(`SKU: ${sku}`));
    assert.ok(html.includes('vs-stock low'));
    assert.ok(html.includes('vs-stock out'));
  });
});
