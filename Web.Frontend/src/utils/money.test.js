// 14B/S4: fuente única Bs.S<->USD. `bsToUsd` conserva la precisión real de 4 decimales y el
// redondeo AwayFromZero de `PricingCalculator.EffectiveUsdFromBsS` del backend.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { bsToUsd, usdToBs } from './money.js';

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
