import { makeUid } from './idempotency.js';

const CLAIM_SESSION_KEY = 'pos_claim_session_id';
const CLAIM_TERMINAL_KEY = 'pos_terminal_label';

let memorySessionId = null;

export function getClaimSessionId() {
  if (typeof window !== 'undefined' && window.sessionStorage) {
    try {
      let existing = window.sessionStorage.getItem(CLAIM_SESSION_KEY);
      if (!existing) {
        existing = makeUid('web');
        window.sessionStorage.setItem(CLAIM_SESSION_KEY, existing);
      }
      memorySessionId = existing;
      return existing;
    } catch {
      // ignore storage errors
    }
  }

  if (!memorySessionId) {
    memorySessionId = makeUid('web');
  }
  return memorySessionId;
}

export function resetClaimSessionId() {
  const next = makeUid('web');
  memorySessionId = next;
  if (typeof window !== 'undefined' && window.sessionStorage) {
    try {
      window.sessionStorage.setItem(CLAIM_SESSION_KEY, next);
    } catch {
      // ignore storage errors
    }
  }
  return next;
}

export function getClaimTerminalLabel() {
  if (typeof window !== 'undefined') {
    try {
      const configured = window.localStorage?.getItem(CLAIM_TERMINAL_KEY)
        || window.sessionStorage?.getItem(CLAIM_TERMINAL_KEY);
      if (configured && configured.trim()) {
        return configured.trim();
      }
    } catch {
      // ignore storage errors
    }
  }
  return 'Caja Web';
}
