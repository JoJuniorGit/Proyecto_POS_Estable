const shutdownHandlers = new Map();

let shutdownSequence = 0;

export function registerShutdownCleanup(handler) {
  if (typeof handler !== 'function') return () => {};

  const id = ++shutdownSequence;
  shutdownHandlers.set(id, handler);

  let released = false;
  return () => {
    if (released) return;
    released = true;
    shutdownHandlers.delete(id);
  };
}

export function runShutdownCleanups() {
  if (shutdownHandlers.size === 0) return;

  // Snapshot and clear before invoking so logout, 401 and pagehide cannot re-run handlers
  // already executed; handlers registered during this run stay queued for the next call.
  const handlers = Array.from(shutdownHandlers.values()).reverse();
  shutdownHandlers.clear();

  for (const handler of handlers) {
    try {
      handler();
    } catch {}
  }
}

export function shutdownCleanupCount() {
  return shutdownHandlers.size;
}

export function resetShutdownCleanups() {
  shutdownHandlers.clear();
}
