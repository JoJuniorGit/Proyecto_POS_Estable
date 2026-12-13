// #16/#17: live 24-hour expiration. A register tab left open without a new rate
// broadcast must flip isRateOutdated by itself via the 1-minute tick, and the
// interval must be cleaned up on unmount (provider effect cleanup calls stop()).
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { RATE_OUTDATED_MS, isRateOutdatedAt, createRateOutdatedTicker } from './ExchangeRateContext.jsx';

function createFakeTimers() {
  let nextId = 1;
  const intervals = new Map();
  const clearedIds = [];
  return {
    intervals,
    clearedIds,
    setIntervalFn(callback, ms) {
      const id = nextId++;
      intervals.set(id, { callback, ms });
      return id;
    },
    clearIntervalFn(id) {
      clearedIds.push(id);
      intervals.delete(id);
    },
  };
}

describe('ExchangeRateContext 24-hour outdated tick (#16/#17)', () => {
  it('1. isRateOutdatedAt flips from false to true when crossing the 24-hour boundary', () => {
    const lastUpdated = new Date('2026-01-01T08:00:00.000Z').toISOString();
    const lastMs = new Date(lastUpdated).getTime();

    assert.strictEqual(RATE_OUTDATED_MS, 24 * 60 * 60 * 1000);
    assert.strictEqual(isRateOutdatedAt(lastUpdated, lastMs), false);
    assert.strictEqual(isRateOutdatedAt(lastUpdated, lastMs + RATE_OUTDATED_MS - 1), false);
    assert.strictEqual(isRateOutdatedAt(lastUpdated, lastMs + RATE_OUTDATED_MS + 1), true);
    assert.strictEqual(isRateOutdatedAt(null, lastMs), true, 'no rate loaded yet counts as outdated');
  });

  it('2. the 1-minute ticker drives the flip across the boundary with fake timers', () => {
    const timers = createFakeTimers();
    const lastUpdated = new Date('2026-01-01T08:00:00.000Z').toISOString();
    const lastMs = new Date(lastUpdated).getTime();
    let currentNow = lastMs + RATE_OUTDATED_MS - 60_000;
    const ticks = [];

    const ticker = createRateOutdatedTicker({
      onTick: (tickNow) => { ticks.push(tickNow); },
      setIntervalFn: timers.setIntervalFn,
      clearIntervalFn: timers.clearIntervalFn,
      now: () => currentNow,
    });

    assert.strictEqual(timers.intervals.size, 1, 'exactly one interval must be registered');
    const [{ callback, ms }] = [...timers.intervals.values()];
    assert.strictEqual(ms, 60_000, 'tick interval must be 1 minute');

    callback();
    assert.deepStrictEqual(ticks, [currentNow]);
    assert.strictEqual(isRateOutdatedAt(lastUpdated, ticks[ticks.length - 1]), false);

    currentNow = lastMs + RATE_OUTDATED_MS + 60_000;
    callback();
    assert.strictEqual(isRateOutdatedAt(lastUpdated, ticks[ticks.length - 1]), true, 'crossing 24h must flip outdated to true without a new rate');

    ticker.stop();
  });

  it('3. stop() cleans up the interval exactly once (unmount cleanup)', () => {
    const timers = createFakeTimers();
    const ticker = createRateOutdatedTicker({
      onTick: () => {},
      setIntervalFn: timers.setIntervalFn,
      clearIntervalFn: timers.clearIntervalFn,
      now: () => Date.now(),
    });

    const [id] = [...timers.intervals.keys()];
    ticker.stop();
    assert.deepStrictEqual(timers.clearedIds, [id]);
    assert.strictEqual(timers.intervals.size, 0);

    ticker.stop();
    assert.deepStrictEqual(timers.clearedIds, [id], 'repeated cleanup must not clear again');
  });
});
