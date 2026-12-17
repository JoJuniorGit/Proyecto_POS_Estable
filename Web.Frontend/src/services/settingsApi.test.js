import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import {
  CASH_ROUNDING_OPTIONS,
  USD_ROUNDING_OPTIONS,
  getAllowNegativeStock,
  getAutoBsSChangeEnabled,
  getCashAdvanceCommission,
  getPricingPolicies,
  parseCommissionPct,
  setAllowNegativeStock,
  setAutoBsSChangeEnabled,
  setCashAdvanceCommission,
  setPricingPolicies,
} from './settingsApi.js';

function jsonResponse(payload) {
  return {
    ok: true,
    status: 200,
    statusText: 'OK',
    headers: { get: (header) => (header.toLowerCase() === 'content-type' ? 'application/json' : null) },
    text: async () => JSON.stringify(payload),
    json: async () => payload,
  };
}

describe('settingsApi', () => {
  let originalFetch;
  let calls;

  beforeEach(() => {
    originalFetch = global.fetch;
    calls = [];
    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse({});
    };
  });

  afterEach(() => {
    global.fetch = originalFetch;
  });

  it('1. reads the negative stock flag from its settings route', async () => {
    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse({ allowed: true });
    };

    assert.strictEqual(await getAllowNegativeStock(), true);
    assert.match(calls[0].url, /\/api\/settings\/allow-negative-stock$/);
    assert.strictEqual(calls[0].config.method, 'GET');
  });

  it('2. writes the negative stock flag as { allowed }', async () => {
    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse({ allowed: false });
    };

    assert.strictEqual(await setAllowNegativeStock(false), false);
    assert.strictEqual(calls[0].config.method, 'PUT');
    assert.deepStrictEqual(JSON.parse(calls[0].config.body), { allowed: false });
  });

  it('3. reads pricing policies and keeps the backend defaults', async () => {
    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse({ usdRoundingRule: 'UsdPsychological', cashBsRoundingRule: 'VesCashFriendlyStep5', enforceMinimumMarginFloor: false });
    };

    const policies = await getPricingPolicies();
    assert.deepStrictEqual(policies, {
      usdRoundingRule: 'UsdPsychological',
      cashBsRoundingRule: 'VesCashFriendlyStep5',
      enforceMinimumMarginFloor: false,
    });
    assert.match(calls[0].url, /\/api\/settings\/pricing-policies$/);
  });

  it('4. sends the rounding rules by name, never as numbers', async () => {
    const policies = await setPricingPolicies({
      usdRoundingRule: 'ExactMath',
      cashBsRoundingRule: 'VesCashFriendlyStep10',
      enforceMinimumMarginFloor: true,
    });

    assert.deepStrictEqual(JSON.parse(calls[0].config.body), {
      usdRoundingRule: 'ExactMath',
      cashBsRoundingRule: 'VesCashFriendlyStep10',
      enforceMinimumMarginFloor: true,
    });
    assert.strictEqual(policies.cashBsRoundingRule, 'VesCashFriendlyStep10');
  });

  it('5. reads and writes the cash advance commission percentages', async () => {
    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse({ transferCommissionPct: 3.5, cashCommissionPct: 2 });
    };

    const commission = await getCashAdvanceCommission();
    assert.deepStrictEqual(commission, { transferCommissionPct: 3.5, cashCommissionPct: 2 });
    assert.match(calls[0].url, /\/api\/settings\/cash-advance-commission$/);

    const saved = await setCashAdvanceCommission({ transferCommissionPct: 4, cashCommissionPct: 1.5 });
    assert.deepStrictEqual(JSON.parse(calls[1].config.body), { transferCommissionPct: 4, cashCommissionPct: 1.5 });
    assert.strictEqual(saved.transferCommissionPct, 3.5);
  });

  it('6. validates commission percentages within (0, 100]', () => {
    assert.strictEqual(parseCommissionPct('3,5'), 3.5);
    assert.strictEqual(parseCommissionPct('100'), 100);
    assert.strictEqual(parseCommissionPct(0), null);
    assert.strictEqual(parseCommissionPct('0'), null);
    assert.strictEqual(parseCommissionPct('100.5'), null);
    assert.strictEqual(parseCommissionPct('abc'), null);
    assert.strictEqual(parseCommissionPct(''), null);
  });

  it('7. exposes the same rounding options as the WPF selectors', () => {
    assert.deepStrictEqual(USD_ROUNDING_OPTIONS.map((option) => option.value), ['ExactMath', 'UsdPsychological']);
    assert.deepStrictEqual(
      CASH_ROUNDING_OPTIONS.map((option) => option.value),
      ['ExactMath', 'VesCashFriendlyInteger', 'VesCashFriendlyStep5', 'VesCashFriendlyStep10']
    );
  });

  it('8. reads the auto Bs.S change flag from its settings route and defaults to true', async () => {
    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse({ autoBsSChangeEnabled: false });
    };

    assert.strictEqual(await getAutoBsSChangeEnabled(), false);
    assert.match(calls[0].url, /\/api\/settings\/auto-bss-change-enabled$/);
    assert.strictEqual(calls[0].config.method, 'GET');

    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse({});
    };
    assert.strictEqual(await getAutoBsSChangeEnabled(), true);
  });

  it('9. writes the auto Bs.S change flag as { autoBsSChangeEnabled } and defaults to true', async () => {
    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse({ autoBsSChangeEnabled: false });
    };

    assert.strictEqual(await setAutoBsSChangeEnabled(false), false);
    assert.strictEqual(calls[0].config.method, 'PUT');
    assert.match(calls[0].url, /\/api\/settings\/auto-bss-change-enabled$/);
    assert.deepStrictEqual(JSON.parse(calls[0].config.body), { autoBsSChangeEnabled: false });

    global.fetch = async (url, config) => {
      calls.push({ url: String(url), config });
      return jsonResponse({});
    };
    assert.strictEqual(await setAutoBsSChangeEnabled(true), true);
    assert.deepStrictEqual(JSON.parse(calls[1].config.body), { autoBsSChangeEnabled: true });
  });
});
