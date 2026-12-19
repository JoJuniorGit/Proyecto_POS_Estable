import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import { CONNECTION_INTERRUPTED_MESSAGE, apiFetch, createRequestSignal } from './api.js';

// Legacy Android WebViews lack AbortSignal.any and AbortSignal.timeout. The request signal must
// stay self-contained: one internal AbortController, one timer, and caller-listener cleanup.
describe('api.js — legacy WebView abort signal fallback', () => {
  let originalAny;
  let originalTimeout;
  let originalFetch;

  beforeEach(() => {
    originalAny = AbortSignal.any;
    originalTimeout = AbortSignal.timeout;
    originalFetch = globalThis.fetch;
    AbortSignal.any = undefined;
    AbortSignal.timeout = undefined;
  });

  afterEach(() => {
    AbortSignal.any = originalAny;
    AbortSignal.timeout = originalTimeout;
    globalThis.fetch = originalFetch;
  });

  it('createRequestSignal aborts with TimeoutError without AbortSignal.any/timeout', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    try {
      const request = createRequestSignal(5000, null);

      t.mock.timers.tick(4999);
      assert.strictEqual(request.signal.aborted, false);

      t.mock.timers.tick(1);
      assert.strictEqual(request.signal.aborted, true);
      assert.strictEqual(request.signal.reason?.name, 'TimeoutError');
      request.cleanup();
    } finally {
      t.mock.timers.reset();
    }
  });

  it('apiFetch aborts on its own timeout when the legacy statics are missing', async (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    try {
      let fetchAborted = false;
      globalThis.fetch = (url, config) => new Promise((resolve, reject) => {
        config.signal.addEventListener('abort', () => {
          fetchAborted = true;
          reject(config.signal.reason);
        }, { once: true });
      });

      const pending = apiFetch('/api/products');
      for (let i = 0; i < 4; i += 1) await Promise.resolve();

      t.mock.timers.tick(14999);
      assert.strictEqual(fetchAborted, false);
      t.mock.timers.tick(1);
      assert.strictEqual(fetchAborted, true);

      await assert.rejects(pending, (err) => {
        assert.strictEqual(err.name, 'TimeoutError');
        assert.strictEqual(err.message, CONNECTION_INTERRUPTED_MESSAGE);
        return true;
      });
    } finally {
      t.mock.timers.reset();
    }
  });

  it("apiFetch sends cache: 'no-store' by default and lets callers override it", async () => {
    const seen = [];
    globalThis.fetch = async (url, config) => {
      seen.push(config.cache);
      return new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } });
    };

    await apiFetch('/api/cashdrawer/active-session');
    await apiFetch('/api/cashdrawer/active-session', { cache: 'default' });

    assert.deepStrictEqual(seen, ['no-store', 'default']);
  });

  it('caller abort cancels the request and cleanup clears the timer without a late abort', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    try {
      const caller = new AbortController();
      const request = createRequestSignal(1000, caller.signal);
      let abortEvents = 0;
      request.signal.addEventListener('abort', () => {
        abortEvents += 1;
      });

      caller.abort();
      assert.strictEqual(request.signal.aborted, true);
      assert.strictEqual(request.signal.reason?.name, 'AbortError');
      assert.strictEqual(abortEvents, 1);

      let clearCalls = 0;
      const originalClearTimeout = globalThis.clearTimeout;
      globalThis.clearTimeout = (...args) => {
        clearCalls += 1;
        return originalClearTimeout(...args);
      };
      try {
        request.cleanup();
      } finally {
        globalThis.clearTimeout = originalClearTimeout;
      }

      assert.strictEqual(clearCalls, 1);
      t.mock.timers.tick(5000);
      assert.strictEqual(abortEvents, 1);
      assert.strictEqual(request.signal.reason?.name, 'AbortError');
    } finally {
      t.mock.timers.reset();
    }
  });
});
