import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import DenominationCalculator, {
  calculateDenominationTotal,
  getDenominationCatalog,
  normalizeDenominationQuantities,
} from './DenominationCalculator.jsx';

function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

describe('DenominationCalculator — S3 UI-only bill calculator', () => {
  it('1. exposes common USD and Bs.S bills and coins', () => {
    const usdValues = getDenominationCatalog('USD').map((denomination) => denomination.value);
    for (const value of [100, 50, 20, 10, 5, 2, 1, 0.5, 0.25, 0.1, 0.05, 0.01]) {
      assert.ok(usdValues.includes(value), `USD catalog must include ${value}`);
    }
    const bssValues = getDenominationCatalog('Bs.S').map((denomination) => denomination.value);
    for (const value of [500, 200, 100, 50, 20, 10, 5, 2, 1, 0.5]) {
      assert.ok(bssValues.includes(value), `Bs.S catalog must include ${value}`);
    }
    assert.deepStrictEqual(getDenominationCatalog('COP'), []);
  });

  it('2. calculates totals from quantities keyed by catalog id or denomination value', () => {
    assert.strictEqual(calculateDenominationTotal('USD', { 'usd-20': 2, 'usd-0.5': 3 }), 41.5);
    assert.strictEqual(calculateDenominationTotal('VES', { '500': 1, '100': 2, '50': 1 }), 750);
    assert.strictEqual(calculateDenominationTotal('USD', { 'usd-0.01': 3 }), 0.03);
    assert.deepStrictEqual(normalizeDenominationQuantities({ a: '2', b: '', c: -1, d: '0' }), { a: 2 });
  });

  it('3. renders a collapsed expander per currency without persisting anything', () => {
    const html = visibleText(renderToString(
      <DenominationCalculator currency="USD" onApply={() => {}} />
    ));
    assert.match(html, /Calculadora de billetes/);
    assert.match(html, /aria-expanded="false"/);
    assert.doesNotMatch(html, /denom-panel/);
    assert.doesNotMatch(html, /<input/);
  });

  it('4. returns null for currencies without a configured denomination catalog', () => {
    const html = visibleText(renderToString(
      <DenominationCalculator currency="COP" onApply={() => {}} />
    ));
    assert.doesNotMatch(html, /Calculadora de billetes/);
  });
});
