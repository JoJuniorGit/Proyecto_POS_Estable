// 14B/S4: fuente única Bs.S<->USD. `bsToUsd` conserva la precisión real de 4 decimales y el
// redondeo AwayFromZero de `PricingCalculator.EffectiveUsdFromBsS` del backend.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { bsToUsd, roundBs, roundUsd, usdToBs } from './money.js';

describe('money.js bsToUsd [14B/S4]', () => {
  it('1. preserves 4-decimal precision', () => {
    assert.strictEqual(bsToUsd(100, 3), 33.3333);
    assert.strictEqual(bsToUsd(1000, 3), 333.3333);
  });

  it('2. rounds away from zero at the 4th decimal (matches backend midpoint)', () => {
    // 1 / 32 = 0.03125 -> AwayFromZero 4dp = 0.0313 (same as PricingCalculator.ToUSD).
    assert.strictEqual(bsToUsd(1, 32), 0.0313);
    assert.strictEqual(bsToUsd(100.02, 3), 33.34);
  });

  it('3. matches the backend EffectiveUsdFromBsS result for the same inputs', () => {
    // Backend: Math.Round(100m / 3m, 4, MidpointRounding.AwayFromZero) = 33.3333m.
    assert.strictEqual(bsToUsd(100, 3), 33.3333);
    // Backend: Math.Round(1m / 32m, 4, MidpointRounding.AwayFromZero) = 0.0313m.
    assert.strictEqual(bsToUsd(1, 32), 0.0313);
  });

  it('4. returns 0 for zero/invalid rate and non-positive amounts', () => {
    assert.strictEqual(bsToUsd(100, 0), 0);
    assert.strictEqual(bsToUsd(100, -5), 0);
    assert.strictEqual(bsToUsd(100, 'abc'), 0);
    assert.strictEqual(bsToUsd(0, 3), 0);
    assert.strictEqual(bsToUsd(-100, 3), 0);
    assert.strictEqual(bsToUsd(null, 3), 0);
    assert.strictEqual(bsToUsd(100, null), 0);
  });

  it('5. usdToBs keeps the commercial ceiling to 2 decimals', () => {
    assert.strictEqual(usdToBs(10, 36.5), 365);
    assert.strictEqual(usdToBs(1, 1.001), 1.01);
    assert.strictEqual(usdToBs(10, 0), 0);
  });
});

describe('money.js roundUsd/roundBs [dedup]', () => {
  it('6. roundBs is the same single implementation as roundUsd (alias)', () => {
    assert.strictEqual(roundBs, roundUsd);
  });

  it('7. roundUsd and roundBs return identical values for representative inputs', () => {
    const inputs = [0, 1.004, 1.006, 0.005, 0.015, 1.005, -0.015, -1.005, -2.5, 1234567.895, 999999999.99, '12.345', 'abc', null, undefined, NaN, Infinity, -Infinity];
    for (const input of inputs) {
      assert.strictEqual(roundBs(input), roundUsd(input), `roundBs(${input}) !== roundUsd(${input})`);
    }
  });

  it('8. rounds to 2 decimals with Math.round semantics (half toward +Infinity)', () => {
    assert.strictEqual(roundUsd(0), 0);
    assert.strictEqual(roundUsd(0.005), 0.01);
    assert.strictEqual(roundUsd(0.015), 0.02);
    // Binary float: 1.005 * 100 = 100.499999..., so Math.round gives 100, not 101.
    assert.strictEqual(roundUsd(1.005), 1);
    assert.strictEqual(roundBs(1.005), 1);
    assert.strictEqual(roundUsd('12.345'), 12.35);
  });

  it('9. supports negatives with Math.round semantics (not away from zero)', () => {
    assert.strictEqual(roundUsd(-1.5), -1.5);
    assert.strictEqual(roundUsd(-2.5), -2.5);
    // Math.round(-1.5) === -1, so -0.015 rounds toward +Infinity, not away from zero.
    assert.strictEqual(roundUsd(-0.015), -0.01);
    assert.strictEqual(roundBs(-0.015), -0.01);
    assert.strictEqual(roundUsd(-1.005), -1);
  });

  it('10. returns 0 for non-finite/non-numeric input and keeps large values intact', () => {
    for (const round of [roundUsd, roundBs]) {
      assert.strictEqual(round('abc'), 0);
      assert.strictEqual(round(null), 0);
      assert.strictEqual(round(undefined), 0);
      assert.strictEqual(round(NaN), 0);
      assert.strictEqual(round(Infinity), 0);
      assert.strictEqual(round(-Infinity), 0);
    }
    assert.strictEqual(roundUsd(1234567.895), 1234567.9);
    assert.strictEqual(roundBs(1234567.895), 1234567.9);
    assert.strictEqual(roundUsd(999999999.99), 999999999.99);
  });
});
