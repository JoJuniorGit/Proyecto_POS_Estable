// 14B/S4: fuente única Bs.S<->USD. `bsToUsd` conserva la precisión real de 4 decimales y el
// redondeo AwayFromZero de `PricingCalculator.EffectiveUsdFromBsS` del backend.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { bsToUsd, ceilToTwoDecimals, getQuantityStep, resolveQuantityStep, roundAwayFromZero, roundBs, roundQty, roundUsd, roundUsd4, usdToBs } from './money.js';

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

  it('8. rounds to 2 decimals AwayFromZero, precision-safe at binary midpoints', () => {
    assert.strictEqual(roundUsd(0), 0);
    assert.strictEqual(roundUsd(0.005), 0.01);
    assert.strictEqual(roundUsd(0.015), 0.02);
    // Binary float: 1.005 * 100 = 100.499999..., but decimal midpoint parity requires 1.01.
    assert.strictEqual(roundUsd(1.005), 1.01);
    assert.strictEqual(roundBs(1.005), 1.01);
    assert.strictEqual(roundUsd('12.345'), 12.35);
  });

  it('9. supports negatives AwayFromZero (backend RoundToDigital parity)', () => {
    assert.strictEqual(roundUsd(-1.5), -1.5);
    assert.strictEqual(roundUsd(-2.5), -2.5);
    assert.strictEqual(roundUsd(-0.015), -0.02);
    assert.strictEqual(roundBs(-0.015), -0.02);
    assert.strictEqual(roundUsd(-1.005), -1.01);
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

describe('money.js precision-safe Ceiling and 4dp AwayFromZero [Audit Round 4 #1]', () => {
  it('11. usdToBs ceiling does not inflate exact cents by binary drift', () => {
    assert.strictEqual(usdToBs(0.07, 100), 7);
    assert.strictEqual(usdToBs(0.07, 1), 0.07);
    assert.strictEqual(usdToBs(0.1, 36.5), 3.65);
  });

  it('12. usdToBs ceiling stays exact on large Bs.S totals and still ceils genuine fractional cents', () => {
    assert.strictEqual(usdToBs(500, 100.01), 50005);
    assert.strictEqual(usdToBs(1000, 50.07), 50070);
    assert.strictEqual(usdToBs(1, 1.001), 1.01);
    assert.strictEqual(ceilToTwoDecimals(1.001), 1.01);
    assert.strictEqual(ceilToTwoDecimals(3.65), 3.65);
    assert.strictEqual(ceilToTwoDecimals(7.000000000000001), 7);
  });

  it('13. roundUsd4 rounds AwayFromZero at 4 decimals and negative zero normalizes to 0', () => {
    assert.strictEqual(roundUsd4(0.03125), 0.0313);
    assert.strictEqual(roundUsd4(-1.00505), -1.0051);
    assert.strictEqual(roundUsd4(33.33333), 33.3333);
    assert.strictEqual(roundUsd4('abc'), 0);
    assert.strictEqual(roundUsd(-0), 0);
    assert.strictEqual(roundUsd(-0.001), 0);
    assert.strictEqual(roundUsd4(-0.00001), 0);
    assert.strictEqual(ceilToTwoDecimals(-0.001), 0);
  });
});

describe('money.js roundAwayFromZero and roundQty [Audit #4/#5]', () => {
  it('14. roundAwayFromZero supports arbitrary decimal places with AwayFromZero and -0 normalization', () => {
    assert.strictEqual(roundAwayFromZero(1.005), 1.01);
    assert.strictEqual(roundAwayFromZero(-1.005), -1.01);
    assert.strictEqual(roundAwayFromZero(2.5, 0), 3);
    assert.strictEqual(roundAwayFromZero(-2.5, 0), -3);
    assert.strictEqual(roundAwayFromZero(0.03125, 4), 0.0313);
    assert.strictEqual(roundAwayFromZero(-0.001, 2), 0);
    assert.strictEqual(roundAwayFromZero('abc', 3), 0);
    assert.strictEqual(roundAwayFromZero(Infinity, 2), 0);
  });

  it('15. roundQty rounds quantities to 3 decimals AwayFromZero', () => {
    assert.strictEqual(roundQty(0.5005), 0.501);
    assert.strictEqual(roundQty(-0.5005), -0.501);
    assert.strictEqual(roundQty(1.2344), 1.234);
    assert.strictEqual(roundQty(0.1 + 0.2), 0.3);
    assert.strictEqual(roundQty(-0.0001), 0);
    assert.strictEqual(roundQty(NaN), 0);
  });
});

describe('money.js quantity step [canonical WPF/docs rule]', () => {
  it('16. getQuantityStep pins Und/Oz=1, Kg/Lt=0.1, Lb=0.25, Grs/Ml=100 and fallback=1', () => {
    assert.strictEqual(getQuantityStep('Und'), 1);
    assert.strictEqual(getQuantityStep('Oz'), 1);
    assert.strictEqual(getQuantityStep('Kg'), 0.1);
    assert.strictEqual(getQuantityStep('Lt'), 0.1);
    assert.strictEqual(getQuantityStep('Lb'), 0.25);
    assert.strictEqual(getQuantityStep('Grs'), 100);
    assert.strictEqual(getQuantityStep('Ml'), 100);
    assert.strictEqual(getQuantityStep('Xyz'), 1);
    assert.strictEqual(getQuantityStep(null), 1);
    assert.strictEqual(getQuantityStep(undefined), 1);
    assert.strictEqual(getQuantityStep(''), 1);
  });

  it('17. resolveQuantityStep keeps Oz/Und at 1 even when isFractional is true', () => {
    assert.strictEqual(resolveQuantityStep({ unitOfMeasure: 'Oz', isFractional: true }), 1);
    assert.strictEqual(resolveQuantityStep({ unitOfMeasure: 'Und', isFractional: true }), 1);
    assert.strictEqual(resolveQuantityStep({ unitOfMeasure: 'Kg', isFractional: true }), 0.1);
    assert.strictEqual(resolveQuantityStep({ unitOfMeasure: 'Lt', isFractional: true }), 0.1);
    assert.strictEqual(resolveQuantityStep({ unitOfMeasure: 'Lb', isFractional: true }), 0.25);
    assert.strictEqual(resolveQuantityStep({ unitOfMeasure: 'Grs', isFractional: true }), 100);
    assert.strictEqual(resolveQuantityStep({ unitOfMeasure: 'Ml', isFractional: true }), 100);
    assert.strictEqual(resolveQuantityStep({ unitOfMeasure: 'Grs' }), 100);
    assert.strictEqual(resolveQuantityStep({ isFractional: false }), 1);
    assert.strictEqual(resolveQuantityStep(null), 1);
  });

  it('18. preserves the existing unit normalization (case, trim and numeric enum)', () => {
    assert.strictEqual(getQuantityStep(' kg '), 0.1);
    assert.strictEqual(getQuantityStep('ML'), 100);
    assert.strictEqual(getQuantityStep(2), 100);
    assert.strictEqual(getQuantityStep('5'), 0.1);
  });
});
