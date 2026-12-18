import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  FORCE_DISCONNECT_EVENT,
  HEALTH_RECOVERED_EVENT,
  RATE_HUB_RESTART_DELAYS_MS,
  SESSION_REVOKED_EVENT,
  connectRateHub,
  disconnectRateHub,
  handleForceDisconnect,
  notifySessionRevoked,
  resolveRateHubRestartDelay,
} from './signalr.js';

const flushMicrotasks = () => new Promise((resolve) => { setTimeout(resolve, 0); });

function createFakeConnection() {
  const handlers = new Map();
  let closeHandler = null;
  const connection = {
    state: 'Disconnected',
    starts: 0,
    stops: 0,
    offCalls: [],
    async start() {
      connection.starts += 1;
      connection.state = 'Connected';
    },
    async stop() {
      connection.stops += 1;
      connection.state = 'Disconnected';
    },
    onclose(handler) {
      closeHandler = handler;
    },
    onreconnected(handler) {
      connection.reconnectedHandler = handler;
    },
    simulateClose() {
      connection.state = 'Disconnected';
      closeHandler?.();
    },
    simulateReconnected() {
      connection.state = 'Connected';
      connection.reconnectedHandler?.();
    },
    on(name, handler) {
      if (!handlers.has(name)) handlers.set(name, new Set());
      handlers.get(name).add(handler);
    },
    off(name, handler) {
      connection.offCalls.push(name);
      const set = handlers.get(name);
      if (!set) return;
      if (handler) set.delete(handler);
      else set.clear();
    },
    emit(name, ...args) {
      for (const handler of [...(handlers.get(name) ?? [])]) handler(...args);
    },
    handlerCount(name) {
      return handlers.get(name)?.size ?? 0;
    },
  };
  return connection;
}

function createFailingStart(connection, message = 'offline') {
  connection.start = async () => {
    connection.starts += 1;
    throw new Error(message);
  };
  return connection;
}

describe('signalr ForceDisconnect handler', () => {
  it('1. registers via off/on and stops the rate hub exactly once with the revoke warning', async () => {
    const connection = createFakeConnection();
    const warnings = [];
    let revoked = 0;

    handleForceDisconnect(connection, {
      logger: { warn: (message) => warnings.push(message) },
      onRevoked: () => { revoked += 1; },
    });

    assert.deepStrictEqual(connection.offCalls, [FORCE_DISCONNECT_EVENT]);
    assert.strictEqual(connection.handlerCount(FORCE_DISCONNECT_EVENT), 1);

    connection.emit(FORCE_DISCONNECT_EVENT);
    await flushMicrotasks();

    assert.strictEqual(connection.stops, 1);
    assert.strictEqual(connection.starts, 0, 'the explicit stop must not trigger a reconnect');
    assert.deepStrictEqual(warnings, ['[SignalR] Sesión revocada por el servidor; cerrando conexión de tasa en tiempo real.']);
    assert.strictEqual(revoked, 1);
  });

  it('2. re-registering does not duplicate the handler nor the stop', async () => {
    const connection = createFakeConnection();
    let revoked = 0;
    const options = { logger: { warn: () => {} }, onRevoked: () => { revoked += 1; } };

    handleForceDisconnect(connection, options);
    handleForceDisconnect(connection, options);

    assert.strictEqual(connection.handlerCount(FORCE_DISCONNECT_EVENT), 1);

    connection.emit(FORCE_DISCONNECT_EVENT);
    await flushMicrotasks();

    assert.strictEqual(connection.stops, 1);
    assert.strictEqual(revoked, 1);
  });

  it('3. notifies with the existing pos_unauthorized session event', () => {
    const dispatched = [];
    globalThis.window = { dispatchEvent: (event) => dispatched.push(event) };
    try {
      notifySessionRevoked();
    } finally {
      delete globalThis.window;
    }

    assert.strictEqual(SESSION_REVOKED_EVENT, 'pos_unauthorized');
    assert.strictEqual(dispatched.length, 1);
    assert.ok(dispatched[0] instanceof CustomEvent);
    assert.strictEqual(dispatched[0].type, SESSION_REVOKED_EVENT);
  });
});

describe('signalr connectRateHub CashDrawerChanged integration', () => {
  it('5. registers the drawer event and dispatches the session id', async () => {
    const connection = createFakeConnection();
    const dispatched = [];

    globalThis.window = { dispatchEvent: (event) => dispatched.push(event) };
    try {
      await connectRateHub(() => {}, undefined, undefined, { connectionFactory: () => connection });
      assert.strictEqual(connection.handlerCount('CashDrawerChanged'), 1);

      connection.emit('CashDrawerChanged', 42);

      assert.strictEqual(dispatched.length, 1);
      assert.strictEqual(dispatched[0].type, 'onCashDrawerChanged');
      assert.deepStrictEqual(dispatched[0].detail, { sessionId: 42 });
    } finally {
      delete globalThis.window;
      await disconnectRateHub();
    }
  });

  it('6. registers ShiftOperationalLocksChanged and dispatches the three-argument detail', async () => {
    const connection = createFakeConnection();
    const dispatched = [];

    globalThis.window = { dispatchEvent: (event) => dispatched.push(event) };
    try {
      await connectRateHub(() => {}, undefined, undefined, { connectionFactory: () => connection });
      assert.strictEqual(connection.handlerCount('ShiftOperationalLocksChanged'), 1);

      connection.emit('ShiftOperationalLocksChanged', 42, true, false);

      assert.strictEqual(dispatched.length, 1);
      assert.strictEqual(dispatched[0].type, 'onShiftOperationalLocksChanged');
      assert.deepStrictEqual(dispatched[0].detail, {
        sessionId: 42,
        isCashOperationsLocked: true,
        isSalesLocked: false,
      });

      connection.emit('ShiftOperationalLocksChanged', null, false, true);
      assert.deepStrictEqual(dispatched[1].detail, {
        sessionId: null,
        isCashOperationsLocked: false,
        isSalesLocked: true,
      });
    } finally {
      delete globalThis.window;
      await disconnectRateHub();
    }
  });
});

describe('signalr rate hub restart supervisor [LOTE 22C S3]', () => {
  function createTimers() {
    const timers = [];
    const cleared = [];
    const setTimeoutFn = (fn, ms) => {
      timers.push({ id: timers.length + 1, fn, ms });
      return timers.length;
    };
    const clearTimeoutFn = (id) => { cleared.push(id); };
    return { timers, cleared, setTimeoutFn, clearTimeoutFn };
  }

  it('6. a failed start is never reused: bounded backoff 5s -> 15s -> success refreshes the rate', async () => {
    const first = createFailingStart(createFakeConnection());
    const second = createFailingStart(createFakeConnection());
    const third = createFakeConnection();
    const pool = [first, second, third];
    let factoryCalls = 0;
    const { timers, setTimeoutFn, clearTimeoutFn } = createTimers();
    const rates = [];

    try {
      await connectRateHub((rate) => rates.push(rate), undefined, undefined, {
        connectionFactory: () => pool[factoryCalls++],
        setTimeoutFn,
        clearTimeoutFn,
        refreshRate: async () => 33.5,
      });

      assert.strictEqual(first.starts, 1);
      assert.strictEqual(timers.length, 1);
      assert.strictEqual(timers[0].ms, 5000);

      timers.shift().fn();
      await flushMicrotasks();
      await flushMicrotasks();

      assert.strictEqual(second.starts, 1, 'the second attempt must build a new connection');
      assert.strictEqual(timers.length, 1);
      assert.strictEqual(timers[0].ms, 15000);

      timers.shift().fn();
      await flushMicrotasks();
      await flushMicrotasks();

      assert.strictEqual(third.starts, 1);
      assert.strictEqual(timers.length, 0, 'a successful start stops the backoff');
      assert.deepStrictEqual(rates, [33.5], 'the rate is refreshed via the API after reconnect');
      assert.strictEqual(factoryCalls, 3);
    } finally {
      await disconnectRateHub();
    }
  });

  it('7. onclose after auto-reconnect exhaustion schedules a rebuild instead of reusing Disconnected', async () => {
    const first = createFakeConnection();
    const second = createFakeConnection();
    const pool = [first, second];
    let factoryCalls = 0;
    const { timers, setTimeoutFn, clearTimeoutFn } = createTimers();
    const rates = [];

    try {
      await connectRateHub((rate) => rates.push(rate), undefined, undefined, {
        connectionFactory: () => pool[factoryCalls++],
        setTimeoutFn,
        clearTimeoutFn,
        refreshRate: async () => 40,
      });

      assert.strictEqual(first.starts, 1);
      assert.strictEqual(factoryCalls, 1);

      first.simulateClose();
      assert.strictEqual(timers.length, 1);
      assert.strictEqual(timers[0].ms, 5000);

      timers.shift().fn();
      await flushMicrotasks();
      await flushMicrotasks();

      assert.strictEqual(second.starts, 1, 'a Disconnected connection must be rebuilt, not returned');
      assert.strictEqual(factoryCalls, 2);
      assert.deepStrictEqual(rates, [40], 'the rebuilt connection refreshes the rate');

      second.simulateReconnected();
      await flushMicrotasks();
      assert.deepStrictEqual(rates, [40, 40], 'SignalR automatic reconnect success also refreshes the rate');
    } finally {
      await disconnectRateHub();
    }
  });

  it('8. online/health recovery skips the pending backoff and reconnects immediately', async () => {
    const listeners = new Map();
    globalThis.window = {
      addEventListener: (name, handler) => listeners.set(name, handler),
      removeEventListener: (name) => listeners.delete(name),
    };

    const first = createFailingStart(createFakeConnection());
    const second = createFakeConnection();
    const pool = [first, second];
    let factoryCalls = 0;
    const { timers, cleared, setTimeoutFn, clearTimeoutFn } = createTimers();

    try {
      await connectRateHub(() => {}, undefined, undefined, {
        connectionFactory: () => pool[factoryCalls++],
        setTimeoutFn,
        clearTimeoutFn,
        refreshRate: async () => 50,
      });

      assert.strictEqual(timers.length, 1);
      assert.strictEqual(typeof listeners.get('online'), 'function');
      assert.strictEqual(typeof listeners.get(HEALTH_RECOVERED_EVENT), 'function');

      listeners.get('online')();
      await flushMicrotasks();
      await flushMicrotasks();

      assert.deepStrictEqual(cleared, [1], 'the pending backoff timer is cancelled');
      assert.strictEqual(second.starts, 1, 'the reconnect runs without waiting for the timer');
    } finally {
      await disconnectRateHub();
      assert.strictEqual(listeners.has('online'), false);
      assert.strictEqual(listeners.has(HEALTH_RECOVERED_EVENT), false);
      delete globalThis.window;
    }
  });

  it('9. disconnect cancels the pending restart while the session is logged out', async () => {
    const first = createFailingStart(createFakeConnection());
    const pool = [first];
    let factoryCalls = 0;
    const { timers, cleared, setTimeoutFn, clearTimeoutFn } = createTimers();

    await connectRateHub(() => {}, undefined, undefined, {
      connectionFactory: () => pool[factoryCalls++],
      setTimeoutFn,
      clearTimeoutFn,
      refreshRate: async () => 60,
    });

    assert.strictEqual(timers.length, 1);

    await disconnectRateHub();
    assert.deepStrictEqual(cleared, [1]);

    timers.shift().fn();
    await flushMicrotasks();
    assert.strictEqual(factoryCalls, 1, 'a logged-out session must not rebuild the hub');
  });

  it('10. clamps the backoff at 60s and exposes the bounded schedule', () => {
    assert.deepStrictEqual(RATE_HUB_RESTART_DELAYS_MS, [5000, 15000, 30000, 60000]);
    assert.strictEqual(resolveRateHubRestartDelay(0), 5000);
    assert.strictEqual(resolveRateHubRestartDelay(1), 15000);
    assert.strictEqual(resolveRateHubRestartDelay(2), 30000);
    assert.strictEqual(resolveRateHubRestartDelay(3), 60000);
    assert.strictEqual(resolveRateHubRestartDelay(99), 60000);
  });
});

describe('signalr connectRateHub ForceDisconnect integration', () => {
  it('4. clears the stopped module connection so a later connectRateHub rebuilds', async () => {
    const first = createFakeConnection();
    const onRate = () => {};

    await connectRateHub(onRate, undefined, undefined, { connectionFactory: () => first });

    assert.strictEqual(first.starts, 1);
    assert.strictEqual(first.handlerCount('ReceiveRateUpdate'), 1);
    assert.strictEqual(first.handlerCount(FORCE_DISCONNECT_EVENT), 1);

    // Un segundo connectRateHub con la conexión viva re-registra sin duplicar ni reconstruir.
    await connectRateHub(onRate, undefined, undefined, {
      connectionFactory: () => { throw new Error('no debe reconstruirse mientras la conexión vive'); },
    });
    assert.strictEqual(first.handlerCount('ReceiveRateUpdate'), 1);
    assert.strictEqual(first.handlerCount(FORCE_DISCONNECT_EVENT), 1);

    const dispatched = [];
    globalThis.window = { dispatchEvent: (event) => dispatched.push(event) };
    try {
      first.emit(FORCE_DISCONNECT_EVENT);
      await flushMicrotasks();

      assert.strictEqual(first.stops, 1);
      assert.strictEqual(dispatched.length, 1);
      assert.strictEqual(dispatched[0].type, SESSION_REVOKED_EVENT);

      const second = createFakeConnection();
      let rebuilds = 0;
      await connectRateHub(onRate, undefined, undefined, {
        connectionFactory: () => { rebuilds += 1; return second; },
      });

      assert.strictEqual(rebuilds, 1, 'the module connection must be released after the forced stop');
      assert.strictEqual(second.starts, 1);
      assert.strictEqual(second.handlerCount('ReceiveRateUpdate'), 1);
    } finally {
      delete globalThis.window;
      await disconnectRateHub();
    }
  });
});
