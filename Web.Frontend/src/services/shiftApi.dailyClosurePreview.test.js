import { describe, it } from 'node:test';
import assert from 'node:assert';
import { api } from './api.js';
import { getDailyClosurePreview } from './shiftApi.js';

describe('shiftApi — Daily Closure preview', () => {
  it('calls GET /api/dailyclosure/preview with the encoded dateUtc query', async () => {
    const originalGet = api.get;
    const calls = [];
    const preview = {
      dateUtc: '2026-12-17T12:00:00.000Z',
      exchangeRate: 50,
      expectedTotals: [],
      electronicRefunds: [],
      refundsSummary: { totalRefundsBsS: 0, totalRefundsUsd: 0, byMethod: [], items: [] },
      refundsByMethod: [],
      refundItems: [],
    };
    api.get = async (url) => {
      calls.push(url);
      return preview;
    };

    try {
      const iso = '2026-12-17T12:00:00.000Z';
      const result = await getDailyClosurePreview(iso);
      assert.deepStrictEqual(calls, [
        `/api/dailyclosure/preview?dateUtc=${encodeURIComponent(iso)}`,
      ]);
      assert.strictEqual(result, preview);

      await getDailyClosurePreview(new Date(iso));
      assert.strictEqual(calls[1], `/api/dailyclosure/preview?dateUtc=${encodeURIComponent(iso)}`);
    } finally {
      api.get = originalGet;
    }
  });
});
