import { describe, it } from 'node:test';
import assert from 'node:assert';
import { createElement } from 'react';
import { renderToString } from 'react-dom/server';
import {
  AuthProvider,
  DEFAULT_IDLE_TIMEOUT_MS,
  WEB_SESSION_FLAG,
  bootstrapWebSession,
  buildLogoutRequest,
  createInactivityWatcher,
  resolveIdleTimeoutMs,
  useAuth,
} from './AuthContext.jsx';
import { getClaimSessionId, resetClaimSessionId } from '../utils/claimSession.js';

describe('resolveIdleTimeoutMs', () => {
  it('uses the 30 minute default for missing, invalid or non-positive values', () => {
    assert.strictEqual(resolveIdleTimeoutMs(undefined), DEFAULT_IDLE_TIMEOUT_MS);
    assert.strictEqual(resolveIdleTimeoutMs(''), DEFAULT_IDLE_TIMEOUT_MS);
    assert.strictEqual(resolveIdleTimeoutMs('0'), DEFAULT_IDLE_TIMEOUT_MS);
    assert.strictEqual(resolveIdleTimeoutMs('-5'), DEFAULT_IDLE_TIMEOUT_MS);
    assert.strictEqual(resolveIdleTimeoutMs('not-a-number'), DEFAULT_IDLE_TIMEOUT_MS);
  });

  it('converts configured minutes and clamps values below one minute', () => {
    assert.strictEqual(resolveIdleTimeoutMs('45'), 45 * 60 * 1000);
    assert.strictEqual(resolveIdleTimeoutMs(2), 2 * 60 * 1000);
    assert.strictEqual(resolveIdleTimeoutMs('0.5'), 60 * 1000);
  });
});

describe('bootstrapWebSession', () => {
  const me = { id: 7, name: 'Ana', role: 'Cashier' };

  it('keeps the stored profile without network calls', async () => {
    let fetchCalls = 0;
    let logoutCalls = 0;

    const result = await bootstrapWebSession({
      hasStoredProfile: true,
      hasSharedActiveFlag: false,
      fetchMe: async () => {
        fetchCalls += 1;
        return me;
      },
      logoutRequest: async () => {
        logoutCalls += 1;
      },
    });

    assert.deepStrictEqual(result, { action: 'stored' });
    assert.strictEqual(fetchCalls, 0);
    assert.strictEqual(logoutCalls, 0);
  });

  it('restores the session from another tab instead of logging it out', async () => {
    let logoutCalls = 0;

    const result = await bootstrapWebSession({
      hasStoredProfile: false,
      hasSharedActiveFlag: true,
      fetchMe: async () => me,
      logoutRequest: async () => {
        logoutCalls += 1;
      },
    });

    assert.deepStrictEqual(result, { action: 'restored', user: me });
    assert.strictEqual(logoutCalls, 0);
  });

  it('clears a residual cookie when no tab owns the session', async () => {
    let logoutCalls = 0;

    const result = await bootstrapWebSession({
      hasStoredProfile: false,
      hasSharedActiveFlag: false,
      fetchMe: async () => me,
      logoutRequest: async () => {
        logoutCalls += 1;
      },
    });

    assert.deepStrictEqual(result, { action: 'logged-out' });
    assert.strictEqual(logoutCalls, 1);
  });

  it('clears the cookie when the shared flag is stale', async () => {
    let logoutCalls = 0;

    const result = await bootstrapWebSession({
      hasStoredProfile: false,
      hasSharedActiveFlag: true,
      fetchMe: async () => {
        throw new Error('401');
      },
      logoutRequest: async () => {
        logoutCalls += 1;
      },
    });

    assert.deepStrictEqual(result, { action: 'logged-out' });
    assert.strictEqual(logoutCalls, 1);
  });

  it('uses a stable shared flag name', () => {
    assert.strictEqual(WEB_SESSION_FLAG, 'pos_web_session_active');
  });
});

describe('createInactivityWatcher', () => {
  function createHarness(timeoutMs = 1000) {
    let nowValue = 0;
    let tick = null;
    let clearCalls = 0;
    let idleCalls = 0;
    const listeners = new Map();

    const watcher = createInactivityWatcher({
      timeoutMs,
      onIdle: () => {
        idleCalls += 1;
      },
      now: () => nowValue,
      setIntervalFn: (callback) => {
        tick = callback;
        return 99;
      },
      clearIntervalFn: () => {
        clearCalls += 1;
      },
      addEventListenerFn: (name, handler) => {
        listeners.set(name, handler);
      },
      removeEventListenerFn: (name) => {
        listeners.delete(name);
      },
    });

    return {
      watcher,
      listeners,
      tick: () => tick(),
      setNow: (value) => {
        nowValue = value;
      },
      get clearCalls() {
        return clearCalls;
      },
      get idleCalls() {
        return idleCalls;
      },
    };
  }

  it('fires once after the timeout and removes every listener', () => {
    const harness = createHarness(1000);
    assert.strictEqual(harness.listeners.size, 5);

    harness.setNow(500);
    harness.tick();
    assert.strictEqual(harness.idleCalls, 0);

    harness.setNow(1000);
    harness.tick();
    assert.strictEqual(harness.idleCalls, 1);
    assert.strictEqual(harness.clearCalls, 1);
    assert.strictEqual(harness.listeners.size, 0);

    harness.setNow(5000);
    harness.tick();
    assert.strictEqual(harness.idleCalls, 1);
  });

  it('resets the idle clock on user activity', () => {
    const harness = createHarness(1000);

    harness.setNow(900);
    harness.listeners.get('keydown')();
    harness.setNow(1500);
    harness.tick();
    assert.strictEqual(harness.idleCalls, 0);

    harness.setNow(1900);
    harness.tick();
    assert.strictEqual(harness.idleCalls, 1);
  });

  it('stop is idempotent', () => {
    const harness = createHarness(1000);
    harness.watcher.stop();
    harness.watcher.stop();
    assert.strictEqual(harness.clearCalls, 1);
    assert.strictEqual(harness.listeners.size, 0);
  });
});

describe('buildLogoutRequest', () => {
  it('sends the claim session id captured before the local reset', () => {
    const captured = getClaimSessionId();
    const request = buildLogoutRequest(captured);
    const fresh = resetClaimSessionId();

    assert.notStrictEqual(captured, fresh);
    assert.strictEqual(request.headers['X-Claim-Session'], captured);
    assert.notStrictEqual(request.headers['X-Claim-Session'], fresh);
    assert.ok(request.signal);
    assert.strictEqual(typeof request.cleanup, 'function');
    request.cleanup();
  });

  it('omits the header instead of crashing when no claim session id exists', () => {
    const request = buildLogoutRequest(undefined);

    assert.deepStrictEqual(request.headers, {});
    assert.ok(request.signal);
    assert.strictEqual(typeof request.cleanup, 'function');
    request.cleanup();
  });
});

describe('logout', () => {
  it('still POSTs /api/auth/logout and cleans up when AbortSignal.timeout is unavailable', async () => {
    const originalTimeout = AbortSignal.timeout;
    const originalFetch = globalThis.fetch;
    const originalClearTimeout = globalThis.clearTimeout;
    let capturedRequest = null;
    let clearCalls = 0;
    let logout = null;

    function Probe() {
      logout = useAuth().logout;
      return null;
    }

    try {
      AbortSignal.timeout = undefined;
      globalThis.fetch = async (url, config) => {
        capturedRequest = { url, config };
        return {
          ok: true,
          status: 204,
          statusText: 'No Content',
          headers: { get: () => null },
        };
      };
      globalThis.clearTimeout = (...args) => {
        clearCalls += 1;
        return originalClearTimeout(...args);
      };

      renderToString(createElement(AuthProvider, null, createElement(Probe)));
      assert.strictEqual(typeof logout, 'function');

      await logout();

      assert.ok(capturedRequest, 'logout must reach the network layer');
      assert.match(String(capturedRequest.url), /\/api\/auth\/logout$/);
      assert.strictEqual(capturedRequest.config.method, 'POST');
      // One clear for apiFetch's request signal, one for the logout request signal.
      assert.ok(clearCalls >= 2, `logout must call cleanup() in finally (clearTimeout calls: ${clearCalls})`);
    } finally {
      AbortSignal.timeout = originalTimeout;
      globalThis.fetch = originalFetch;
      globalThis.clearTimeout = originalClearTimeout;
    }
  });
});
