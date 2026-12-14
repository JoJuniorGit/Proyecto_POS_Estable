// 13A.1 / S11: CICLO DE VIDA COMPARTIDO de la Idempotency-Key por intento lógico.
// La clave es ESTABLE mientras la firma del payload no cambie (los reenvíos por red comparten
// la MISMA clave), rota cuando el cajero edita el intento y se limpia solo tras un 2xx confirmado
// o el cierre/descarte explícito del modal. Centralizado para eliminar generadores ad-hoc.

function generateRandomToken() {
  const cryptoApi = globalThis.crypto;
  if (cryptoApi && typeof cryptoApi.randomUUID === 'function') {
    return cryptoApi.randomUUID();
  }
  if (cryptoApi && typeof cryptoApi.getRandomValues === 'function') {
    const bytes = new Uint8Array(16);
    cryptoApi.getRandomValues(bytes);
    return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
  }
  throw new Error('Web Crypto API (randomUUID or getRandomValues) is required.');
}

export function makeUid(prefix = 'id') {
  const cleanPrefix = String(prefix ?? '')
    .trim()
    .replace(/[^A-Za-z0-9-]+/g, '-')
    .replace(/^-+|-+$/g, '') || 'id';
  return `${cleanPrefix}-${generateRandomToken()}`;
}

export function generateIdempotencyKey(prefix = 'idem') {
  const safePrefix = String(prefix ?? '').trim().replace(/[^A-Za-z0-9._-]/g, '-') || 'idem';
  return `${safePrefix}-${generateRandomToken()}`;
}

function normalizeSignature(signature) {
  if (signature === null || signature === undefined) return '';
  if (typeof signature === 'string') return signature;
  try {
    return JSON.stringify(signature);
  } catch {
    return String(signature);
  }
}

/**
 * Holder por intento con fingerprint: misma firma => misma clave; firma distinta => clave nueva.
 * @param {(() => string)|null} generateKey generador inyectable (tests); por defecto UUID compartido.
 */
export function createIdempotentAttemptHolder(generateKey = null) {
  const generate = typeof generateKey === 'function' ? generateKey : () => generateIdempotencyKey();
  let key = null;
  let signature = null;

  const getKey = (nextSignature = '') => {
    const normalized = normalizeSignature(nextSignature);
    if (key === null || signature !== normalized) {
      key = generate();
      signature = normalized;
    }
    return key;
  };

  return {
    getKey,
    reset() {
      key = null;
      signature = null;
    },
    hasPendingKey() {
      return key !== null;
    },
    // Compatibilidad con call sites históricos que solo necesitan una clave estable.
    getOrCreateKey() {
      return getKey('');
    },
  };
}

// Alias retrocompatible para los modales que ya importaban este nombre (8.2-CR1 / 8.6-B4).
export function createCheckoutKeyHolder(getUuid = null) {
  return createIdempotentAttemptHolder(typeof getUuid === 'function' ? () => getUuid() : null);
}
