import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  CashRoundingRule,
  D,
  effectivePriceBsS,
  formatBs,
  formatUsd,
  roundDigital,
  roundPriceUp,
  toBsS,
  toBsSCeiling,
  toUsd,
} from './money';

test('roundDigital uses MidpointRounding.AwayFromZero', () => {
  assert.equal(roundDigital('1.005').toFixed(2), '1.01');
  assert.equal(roundDigital('1.004').toFixed(2), '1.00');
  assert.equal(roundDigital('2.675').toFixed(2), '2.68');
});

test('canonical conversions match PricingCalculator', () => {
  assert.equal(toBsS('10.00', '36.5').toFixed(2), '365.00');
  assert.equal(toBsSCeiling('0.81', '842.21').toFixed(2), '682.20');
  assert.equal(toUsd('365', '36.5').toFixed(2), '10.00');
  assert.equal(toUsd('365', '36.5', 4).toFixed(4), '10.0000');
  assert.equal(roundPriceUp('10.001').toFixed(2), '10.01');
});

test('cash rounding rules project Bs.S with and without never-round-down', () => {
  const value = '682.1901';
  assert.equal(effectivePriceBsS(value, 1, null, true).toFixed(2), '682.20');
  assert.equal(effectivePriceBsS(value, 1, CashRoundingRule.ExactMath, true).toFixed(2), '682.20');
  assert.equal(effectivePriceBsS(value, 1, CashRoundingRule.UsdPsychological, true).toFixed(2), '682.20');
  assert.equal(
    effectivePriceBsS(value, 1, CashRoundingRule.VesCashFriendlyStep5, true).toFixed(2),
    '685.00',
  );
  assert.equal(
    effectivePriceBsS(value, 1, CashRoundingRule.VesCashFriendlyStep5, false).toFixed(2),
    '680.00',
  );
  assert.equal(
    effectivePriceBsS('682.19', 1, CashRoundingRule.VesCashFriendlyInteger, true).toFixed(2),
    '683.00',
  );
  assert.equal(
    effectivePriceBsS('682.19', 1, CashRoundingRule.VesCashFriendlyStep10, true).toFixed(2),
    '690.00',
  );
});

test('decimal helpers keep exact arithmetic', () => {
  assert.equal(D('0.1').plus('0.2').toFixed(1), '0.3');
  assert.equal(formatUsd('10'), '$10.00');
  assert.equal(formatBs('365'), 'Bs.S 365.00');
});
