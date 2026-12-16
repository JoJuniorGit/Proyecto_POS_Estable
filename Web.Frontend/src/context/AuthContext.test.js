import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import { act, createElement } from 'react';
import { createRoot } from 'react-dom/client';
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
import { registerShutdownCleanup, resetShutdownCleanups } from '../utils/shutdownRegistry.js';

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

const LOGOUT_BROADCAST_KEY = 'pos_logout_broadcast';

function createMemoryStorage(initial = {}) {
  const store = new Map(Object.entries(initial));
  return {
    getItem(key) {
      return store.has(key) ? store.get(key) : null;
    },
    setItem(key, value) {
      store.set(key, String(value));
    },
    removeItem(key) {
      store.delete(key);
    },
    clear() {
      store.clear();
    },
  };
}

// Same hand-rolled DOM shim pattern as PartialDeliveryModal.mount.test.js: the web runner
// has no jsdom, but mounting AuthProvider is required for its window effects to run.
function createWindowDomShim() {
  class Node {
    constructor(nodeType, ownerDocument) {
      this.nodeType = nodeType;
      this.ownerDocument = ownerDocument;
      this.childNodes = [];
      this.parentNode = null;
      this._listeners = new Map();
    }

    appendChild(child) {
      if (child.parentNode) child.parentNode.removeChild(child);
      child.parentNode = this;
      this.childNodes.push(child);
      return child;
    }

    insertBefore(child, ref) {
      if (!ref) return this.appendChild(child);
      if (child.parentNode) child.parentNode.removeChild(child);
      child.parentNode = this;
      const idx = this.childNodes.indexOf(ref);
      if (idx === -1) this.childNodes.push(child);
      else this.childNodes.splice(idx, 0, child);
      return child;
    }

    removeChild(child) {
      const idx = this.childNodes.indexOf(child);
      if (idx !== -1) this.childNodes.splice(idx, 1);
      child.parentNode = null;
      return child;
    }

    addEventListener(type, fn) {
      if (!this._listeners.has(type)) this._listeners.set(type, new Set());
      this._listeners.get(type).add(fn);
    }

    removeEventListener(type, fn) {
      this._listeners.get(type)?.delete(fn);
    }

    dispatchEvent(evt) {
      const set = this._listeners.get(evt.type);
      if (set) for (const fn of [...set]) fn(evt);
      return !evt.defaultPrevented;
    }
  }

  class Text extends Node {
    constructor(text, doc) {
      super(3, doc);
      this.nodeValue = String(text);
    }

    set textContent(v) {
      this.nodeValue = String(v);
    }

    get textContent() {
      return this.nodeValue;
    }
  }

  class Element extends Node {
    constructor(tag, doc) {
      super(1, doc);
      this.tagName = tag.toUpperCase();
      this.nodeName = this.tagName;
      this.attributes = {};
      this.style = {};
      this.disabled = false;
      this.value = '';
    }

    setAttribute(k, v) {
      this.attributes[k] = String(v);
      if (k === 'class') this.className = String(v);
      if (k === 'disabled') this.disabled = true;
      if (k === 'value') this.value = String(v);
    }

    getAttribute(k) {
      return this.attributes[k] ?? null;
    }

    removeAttribute(k) {
      delete this.attributes[k];
      if (k === 'disabled') this.disabled = false;
    }

    set textContent(v) {
      this.childNodes = v ? [new Text(v, this.ownerDocument)] : [];
    }

    get textContent() {
      return this.childNodes.map((c) => c.textContent).join('');
    }

    querySelectorAll() {
      return [];
    }

    querySelector() {
      return null;
    }

    focus() {}
  }

  const windowListeners = new Map();
  const win = {
    HTMLIFrameElement: function HTMLIFrameElement() {},
    addEventListener(type, fn) {
      if (!windowListeners.has(type)) windowListeners.set(type, new Set());
      windowListeners.get(type).add(fn);
    },
    removeEventListener(type, fn) {
      windowListeners.get(type)?.delete(fn);
    },
    dispatchEvent(evt) {
      evt.target = evt.target || win;
      const set = windowListeners.get(evt.type);
      if (set) for (const fn of [...set]) fn(evt);
      return !evt.defaultPrevented;
    },
  };

  const doc = {
    nodeType: 9,
    activeElement: null,
    defaultView: win,
    createElement: (tag) => new Element(tag, doc),
    createElementNS: (_ns, tag) => new Element(tag, doc),
    createTextNode: (t) => new Text(t, doc),
    createComment: (t) => {
      const n = new Node(8, doc);
      n.nodeValue = t;
      return n;
    },
    addEventListener: () => {},
    removeEventListener: () => {},
  };
  win.document = doc;
  doc.documentElement = new Element('html', doc);
  doc.body = new Element('body', doc);

  return { doc, win };
}

describe('AuthProvider cross-tab session sync [#20 S6]', () => {
  let originalDocument;
  let originalWindow;
  let originalLocalStorage;
  let originalSessionStorage;
  let originalActEnvironment;
  let originalFetch;
  let doc;
  let win;
  let localStorageMock;
  let sessionStorageMock;
  let container;
  let root;
  let latestAuth;
  let cleanupCalls;

  function Probe() {
    latestAuth = useAuth();
    return null;
  }

  function restoreGlobal(name, value) {
    if (value === undefined) delete globalThis[name];
    else globalThis[name] = value;
  }

  async function dispatchWindowEvent(event) {
    await act(async () => {
      win.dispatchEvent(event);
    });
  }

  beforeEach(async () => {
    originalDocument = globalThis.document;
    originalWindow = globalThis.window;
    originalLocalStorage = globalThis.localStorage;
    originalSessionStorage = globalThis.sessionStorage;
    originalActEnvironment = globalThis.IS_REACT_ACT_ENVIRONMENT;
    originalFetch = globalThis.fetch;

    const shim = createWindowDomShim();
    doc = shim.doc;
    win = shim.win;
    localStorageMock = createMemoryStorage({
      pos_user: 'legacy-user',
      pos_token: 'legacy-token',
      [WEB_SESSION_FLAG]: '1',
    });
    sessionStorageMock = createMemoryStorage({
      pos_user_profile: JSON.stringify({ id: 7, name: 'Ana', role: 'Cashier' }),
    });
    win.localStorage = localStorageMock;
    win.sessionStorage = sessionStorageMock;
    globalThis.document = doc;
    globalThis.window = win;
    globalThis.localStorage = localStorageMock;
    globalThis.sessionStorage = sessionStorageMock;
    globalThis.IS_REACT_ACT_ENVIRONMENT = true;

    latestAuth = null;
    cleanupCalls = 0;

    container = doc.createElement('div');
    doc.body.appendChild(container);
    root = createRoot(container);
    await act(async () => {
      root.render(createElement(AuthProvider, null, createElement(Probe)));
    });
  });

  afterEach(async () => {
    if (root) {
      await act(async () => {
        root.unmount();
      });
    }
    root = null;
    resetShutdownCleanups();
    restoreGlobal('fetch', originalFetch);
    restoreGlobal('document', originalDocument);
    restoreGlobal('window', originalWindow);
    restoreGlobal('localStorage', originalLocalStorage);
    restoreGlobal('sessionStorage', originalSessionStorage);
    restoreGlobal('IS_REACT_ACT_ENVIRONMENT', originalActEnvironment);
  });

  it('clears the session and runs shutdown cleanups on a cross-tab logout storage event', async () => {
    registerShutdownCleanup(() => {
      cleanupCalls += 1;
    });
    assert.strictEqual(latestAuth.user?.id, 7);

    await dispatchWindowEvent({
      type: 'storage',
      key: LOGOUT_BROADCAST_KEY,
      newValue: String(Date.now()),
    });

    assert.strictEqual(latestAuth.user, null);
    assert.strictEqual(latestAuth.isAuthenticated, false);
    assert.strictEqual(cleanupCalls, 1);
    assert.strictEqual(localStorageMock.getItem('pos_user'), null);
    assert.strictEqual(localStorageMock.getItem('pos_token'), null);
    assert.strictEqual(localStorageMock.getItem(WEB_SESSION_FLAG), null);
    assert.strictEqual(sessionStorageMock.getItem('pos_user_profile'), null);
    assert.strictEqual(
      localStorageMock.getItem(LOGOUT_BROADCAST_KEY),
      null,
      'the receiving tab must not rebroadcast the logout marker'
    );
  });

  it('clears the session when auth localStorage is cleared in another tab', async () => {
    registerShutdownCleanup(() => {
      cleanupCalls += 1;
    });

    await dispatchWindowEvent({ type: 'storage', key: null, newValue: null });

    assert.strictEqual(latestAuth.user, null);
    assert.strictEqual(cleanupCalls, 1);
    assert.strictEqual(localStorageMock.getItem(WEB_SESSION_FLAG), null);
  });

  it('runs shutdown cleanups once on repeated 401 unauthorized events', async () => {
    registerShutdownCleanup(() => {
      cleanupCalls += 1;
    });

    await act(async () => {
      win.dispatchEvent({ type: 'pos_unauthorized' });
      win.dispatchEvent({ type: 'pos_unauthorized' });
    });

    assert.strictEqual(latestAuth.user, null);
    assert.strictEqual(cleanupCalls, 1, 'cleanup handlers must run exactly once');
    assert.strictEqual(localStorageMock.getItem('pos_user'), null);
    assert.strictEqual(localStorageMock.getItem('pos_token'), null);
    assert.strictEqual(localStorageMock.getItem(WEB_SESSION_FLAG), null);
    assert.strictEqual(sessionStorageMock.getItem('pos_user_profile'), null);
  });

  it('broadcasts a logout timestamp and does not re-run cleanups when a 401 follows logout', async () => {
    registerShutdownCleanup(() => {
      cleanupCalls += 1;
    });
    globalThis.fetch = async () => ({
      ok: true,
      status: 204,
      statusText: 'No Content',
      headers: { get: () => null },
    });
    const before = Date.now();

    await act(async () => {
      await latestAuth.logout();
    });

    const broadcast = localStorageMock.getItem(LOGOUT_BROADCAST_KEY);
    assert.ok(broadcast, 'logout must broadcast a cross-tab marker');
    assert.ok(Number(broadcast) >= before);
    assert.strictEqual(cleanupCalls, 1);
    assert.strictEqual(latestAuth.user, null);

    await dispatchWindowEvent({ type: 'pos_unauthorized' });
    assert.strictEqual(cleanupCalls, 1, 'a 401 after logout must not re-run shutdown cleanups');
  });
});
