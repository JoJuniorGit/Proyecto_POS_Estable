const CLAIM_SESSION_KEY = 'pos_claim_session_id';
const CLAIM_TERMINAL_KEY = 'pos_terminal_label';

let memorySessionId = null;

function createUuid() {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  return `web-${Date.now()}-${Math.random().toString(36).slice(2, 11)}`;
}

export function getClaimSessionId() {
  if (typeof window !== 'undefined' && window.sessionStorage) {
    try {
      let existing = window.sessionStorage.getItem(CLAIM_SESSION_KEY);
      if (!existing) {
        existing = createUuid();
        window.sessionStorage.setItem(CLAIM_SESSION_KEY, existing);
      }
      memorySessionId = existing;
      return existing;
    } catch {
      // ignore storage errors
    }
  }

  if (!memorySessionId) {
    memorySessionId = createUuid();
  }
  return memorySessionId;
}

export function resetClaimSessionId() {
  const next = createUuid();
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
