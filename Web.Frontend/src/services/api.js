import { getClaimSessionId, getClaimTerminalLabel } from '../utils/claimSession';
import { isPrivateOrLoopbackHost as isAllowedApiHost } from '../utils/privateNetwork';

// 14B/S5: versión real inyectada por Vite (vite.config.js -> Directory.Build.props).
// El typeof evita ReferenceError en tests/dev donde el define no está disponible.
const CLIENT_VERSION = typeof __APP_VERSION__ !== 'undefined' ? __APP_VERSION__ : '0.0.0';

export { CLIENT_VERSION };

/**
 * Resuelve la URL base del Backend dinámicamente con la siguiente precedencia:
 * 1. Modo Kestrel integrado en puerto 5000 o 5001 -> window.location.origin.
 * 2. Parámetro en URL (?api=... o ?server=...) al escanear QR -> Sanitiza y guarda en localStorage.
 * 3. Valor guardado en localStorage ('pos_custom_api_url') -> Sanitiza si la página está en HTTPS para evitar Mixed Content.
 * 4. Variable de entorno VITE_API_URL (si está configurada).
 * 5. Modo desarrollo Vite (puerto 5173 u otros) -> http://${hostname}:5000 o https://${hostname}:5001 según protocolo.
 * 6. Fallback general: window.location.origin o http://${hostname}:5000.
 */

/**
 * 8.9-M4: reclama el secreto efímero de emparejamiento (single-use) incrustado en el QR.
 * Solo persiste la URL si el backend confirma el token antes de su expiración y consumo.
 */
export async function claimPairingToken(apiBaseUrl, token) {
  if (!token) return false;
  try {
    const response = await fetch(`${apiBaseUrl}/api/pairing/claim`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ token }),
    });
    if (!response.ok) return false;
    const body = await response.json().catch(() => null);
    return !!(body && body.status === 'ok' && body.paired === true);
  } catch (err) {
    if (typeof console !== 'undefined' && console.warn) {
      console.warn('Pairing claim failed:', err);
    }
    return false;
  }
}

/**
 * #7: retira los parámetros de emparejamiento de la URL visible. El token es de un
 * solo uso: tras el intento de claim se quema en éxito y en fallo, para que nunca
 * quede en el historial ni dispare un nuevo claim al re-resolver la URL base.
 */
function scrubPairingParams(urlParams) {
  try {
    urlParams.delete('pair');
    urlParams.delete('paired');
    urlParams.delete('thumbprint');
    if (!window.history?.replaceState || !window.location?.pathname) return;
    const newQuery = urlParams.toString();
    const newUrl = window.location.pathname + (newQuery ? `?${newQuery}` : '') + (window.location.hash || '');
    window.history.replaceState({}, (typeof document !== 'undefined' ? document.title : ''), newUrl);
  } catch (err) {
    if (typeof console !== 'undefined' && console.warn) {
      console.warn('Failed to scrub pairing params from URL:', err);
    }
  }
}

export function resolveBaseUrl() {
  if (typeof window === 'undefined') {
    return 'http://localhost:5000';
  }

  const isHttps = window.location?.protocol === 'https:';
  const origin = window.location?.origin;
  const hostname = window.location?.hostname || 'localhost';
  const port = window.location?.port ? String(window.location.port) : '';

  // #7: el QR de emparejamiento apunta al origen Kestrel (5000/5001) sin ?api=.
  // Reclamar antes del early-exit: el objetivo es el propio origen, así que no se
  // persiste URL ni se recarga; el token se limpia de la URL tras el intento.
  if (port === '5000' || port === '5001') {
    try {
      const pairParams = new URLSearchParams(window.location?.search || '');
      const pairToken = pairParams.get('pair');
      const hasApiParam = pairParams.get('api') || pairParams.get('server') || pairParams.get('backend');
      if (pairToken && !hasApiParam) {
        const targetOrigin = origin || (isHttps ? `https://${hostname}:5001` : `http://${hostname}:5000`);
        claimPairingToken(targetOrigin, pairToken).then(
          () => scrubPairingParams(pairParams),
          () => scrubPairingParams(pairParams)
        );
      }
    } catch (err) {
      if (typeof console !== 'undefined' && console.warn) {
        console.warn('Error claiming pairing token on default port:', err);
      }
    }
  }

  // 1. Si se sirve directamente desde el servidor Kestrel integrado en 5000 o 5001
  if (port === '5000' || port === '5001') {
    return origin || (isHttps ? `https://${hostname}:5001` : `http://${hostname}:5000`);
  }

  // 2. Parámetro en URL (?api=... o ?server=...)
  try {
    const search = window.location?.search || '';
    const urlParams = new URLSearchParams(search);
    const paramApi = urlParams.get('api') || urlParams.get('server') || urlParams.get('backend');
    if (paramApi) {
      let normalized = paramApi.trim();
      if (!normalized.startsWith('http://') && !normalized.startsWith('https://')) {
        normalized = isHttps ? `https://${normalized}` : `http://${normalized}`;
      }
      if (normalized.endsWith('/')) {
        normalized = normalized.slice(0, -1);
      }
      // Sanitización: si la página es HTTPS pero el param trajo http:// o :5000, actualizar protocolo y mapear :5000 -> :5001
      if (isHttps) {
        if (normalized.startsWith('http://')) {
          normalized = normalized.replace(/^http:\/\//i, 'https://');
        }
        if (normalized.endsWith(':5000')) {
          normalized = normalized.replace(/:5000$/, ':5001');
        }
      }

      // Validar host contra lista blanca LAN/Loopback (H-WEB-2)
      let isAllowed = false;
      try {
        const parsed = new URL(normalized);
        isAllowed = isAllowedApiHost(parsed.hostname);
      } catch (err) {
        if (typeof console !== 'undefined' && console.warn) {
          console.warn('Invalid URL in search param:', err);
        }
        isAllowed = false;
      }

      if (isAllowed) {
        // 8.16-ALTO-4: Fail-closed. Sin claim exitoso no se persiste ni usa el override.
        // Rechazar URLs con ?api= sin ?pair.
        const pairToken = urlParams.get('pair');
        if (pairToken) {
          claimPairingToken(normalized, pairToken).then((claimed) => {
            try {
              if (claimed) {
                localStorage.setItem('pos_custom_api_url', normalized);
                urlParams.delete('api');
                urlParams.delete('server');
                urlParams.delete('backend');
                scrubPairingParams(urlParams);
                // Si cambió, forzar recarga para usar la nueva URL validada
                window.location.reload();
              } else {
                // #7: el token se quema también en fallo; sin scrub quedaría en el
                // historial y podría reintentarse en cada resolveBaseUrl.
                scrubPairingParams(urlParams);
              }
            } catch (err) {
              if (typeof console !== 'undefined' && console.warn) {
                console.warn('Failed to update URL history state:', err);
              }
            }
          });
        }
        // No retornamos `normalized` aquí. Se resolverá usando la URL anterior o por defecto
        // hasta que el claim sea exitoso y recargue la página.
      }
    }
  } catch (err) {
    if (typeof console !== 'undefined' && console.warn) {
      console.warn('Error resolving URL from search params:', err);
    }
  }

  // 3. Sanitización de valor almacenado en localStorage
  try {
    let stored = localStorage.getItem('pos_custom_api_url');
    if (stored) {
      let sanitized = stored.trim();
      if (isHttps && sanitized.startsWith('http://')) {
        sanitized = sanitized.replace(/^http:\/\//i, 'https://').replace(/:5000$/, ':5001');
      }
      // 8.9-L11: revalidación zero-trust del host guardado (una URL previamente válida puede
      // quedar comprometida o ser manipulada en localStorage).
      let storedHostAllowed = false;
      try {
        storedHostAllowed = isAllowedApiHost(new URL(sanitized).hostname);
      } catch (err) {
        if (typeof console !== 'undefined' && console.warn) {
          console.warn('Failed to validate stored API URL:', err);
        }
        storedHostAllowed = false;
      }
      if (storedHostAllowed) {
        if (sanitized !== stored) {
          try {
            localStorage.setItem('pos_custom_api_url', sanitized);
          } catch (err) {
            if (typeof console !== 'undefined' && console.warn) {
              console.warn('Failed to save sanitized API URL to localStorage:', err);
            }
          }
        }
        return sanitized;
      }
      try {
        localStorage.removeItem('pos_custom_api_url');
      } catch (err) {
        if (typeof console !== 'undefined' && console.warn) {
          console.warn('Failed to remove invalid API URL from localStorage:', err);
        }
      }
    }
  } catch (err) {
    if (typeof console !== 'undefined' && console.warn) {
      console.warn('Error accessing localStorage for custom API URL:', err);
    }
  }

  // 4. Variables de entorno (con guard seguro para Node/Jest/Vitest/Vite).
  // 8.9-L11: también se revalidan contra la whitelist LAN/Loopback.
  const isDev = typeof import.meta !== 'undefined' && import.meta.env?.DEV;
  const viteApiUrl = typeof import.meta !== 'undefined' ? import.meta.env?.VITE_API_URL : undefined;
  if (viteApiUrl) {
    let viteAllowed = false;
    try {
      viteAllowed = isAllowedApiHost(new URL(viteApiUrl).hostname);
    } catch (err) {
      if (typeof console !== 'undefined' && console.warn) {
        console.warn('Invalid Vite API URL:', err);
      }
      viteAllowed = false;
    }
    if (viteAllowed) return viteApiUrl;
  }

  // 5. Servidor de desarrollo Vite (ej. puerto 5173 o puerto no Kestrel)
  if (port === '5173' || (isDev && port !== '5000' && port !== '5001')) {
    return isHttps ? `https://${hostname}:5001` : `http://${hostname}:5000`;
  }

  // 6. Si hay origin válido en Kestrel u otro servidor
  if (origin && origin.startsWith('http')) {
    return origin;
  }

  return isHttps ? `https://${hostname}:5001` : `http://${hostname}:5000`;
}

let CURRENT_BASE_URL = resolveBaseUrl();

export function setCustomBaseUrl(url) {
  if (typeof window === 'undefined') return;
  const isHttps = window.location?.protocol === 'https:';

  if (!url) {
    localStorage.removeItem('pos_custom_api_url');
    CURRENT_BASE_URL = resolveBaseUrl();
  } else {
    let normalized = url.trim();
    if (!normalized.startsWith('http://') && !normalized.startsWith('https://')) {
      normalized = isHttps ? `https://${normalized}` : `http://${normalized}`;
    }
    if (normalized.endsWith('/')) normalized = normalized.slice(0, -1);

    if (isHttps) {
      if (normalized.startsWith('http://')) {
        normalized = normalized.replace(/^http:\/\//i, 'https://');
      }
      if (normalized.endsWith(':5000')) {
        normalized = normalized.replace(/:5000$/, ':5001');
      }
    }

    // Validación zero-trust del host contra la whitelist LAN/Loopback (H-WEB-2, 8.4-N1)
    let isAllowed = false;
    try {
      const parsed = new URL(normalized);
      isAllowed = isAllowedApiHost(parsed.hostname);
    } catch {
      isAllowed = false;
    }

    if (!isAllowed) {
      localStorage.removeItem('pos_custom_api_url');
      // 8.9-L11: al rechazar se revierte la URL base activa a la resolución válida (no se
      // mantiene un estado huérfano apuntando al host rechazado).
      CURRENT_BASE_URL = resolveBaseUrl();
      return;
    }

    localStorage.setItem('pos_custom_api_url', normalized);
    CURRENT_BASE_URL = normalized;
  }
}


const API_TIMEOUT_MS = 15000;
const LONG_RUNNING_TIMEOUT_MS = 45000;
const RETRYABLE_STATUS = new Set([503, 504]);
const MAX_RETRIES = 1;
const NETWORK_RETRY_DELAY_MS = 1000;
const STATUS_RETRY_DELAY_MS = 300;

export const CONNECTION_INTERRUPTED_MESSAGE =
  'Conexión interrumpida. Puede reintentar con seguridad sin duplicar la operación.';

const LONG_RUNNING_PATTERNS = Object.freeze([
  /\/api\/sales\/\d+\/complete(?:\?|$)/,
  /\/api\/sales\/\d+\/complete-credit(?:\?|$)/,
  /\/api\/sales\/\d+\/payments\/batch(?:\?|$)/,
  /\/api\/shifts\/close(?:\?|$)/,
]);

/**
 * 13A.5 / S15: timeout por llamada. Los cierres financieros pesados usan 45s; el resto de
 * lecturas conservan 15s. Las devoluciones solo son largas en su POST de ejecución.
 */
export function resolveRequestTimeoutMs(endpoint, explicitTimeoutMs, method = 'GET') {
  if (Number.isFinite(explicitTimeoutMs) && explicitTimeoutMs > 0) return explicitTimeoutMs;
  const isPost = String(method || 'GET').toUpperCase() === 'POST';
  if (isPost && /\/api\/sales-returns\/sales\/\d+(?:\?|$)/.test(endpoint)) {
    return LONG_RUNNING_TIMEOUT_MS;
  }
  return LONG_RUNNING_PATTERNS.some((pattern) => pattern.test(endpoint))
    ? LONG_RUNNING_TIMEOUT_MS
    : API_TIMEOUT_MS;
}

const TIMEOUT_ERROR_MESSAGE = 'The request timed out.';

function createTimeoutError() {
  if (typeof DOMException === 'function') {
    return new DOMException(TIMEOUT_ERROR_MESSAGE, 'TimeoutError');
  }
  const error = new Error(TIMEOUT_ERROR_MESSAGE);
  error.name = 'TimeoutError';
  return error;
}

/**
 * Builds the per-request AbortSignal without AbortSignal.any/timeout, which older Android
 * WebViews lack. The returned cleanup clears the timer and detaches the caller listener;
 * callers must invoke it after the response body is consumed or the request fails.
 */
export function createRequestSignal(timeoutMs, callerSignal) {
  const controller = new AbortController();

  const abortFromCaller = () => {
    if (controller.signal.aborted) return;
    if (callerSignal && callerSignal.reason !== undefined) {
      controller.abort(callerSignal.reason);
    } else {
      controller.abort();
    }
  };

  let timer = null;
  if (callerSignal?.aborted) {
    abortFromCaller();
  } else {
    if (callerSignal) {
      callerSignal.addEventListener('abort', abortFromCaller, { once: true });
    }
    timer = setTimeout(() => {
      if (!controller.signal.aborted) {
        controller.abort(createTimeoutError());
      }
    }, timeoutMs);
  }

  let cleaned = false;
  const cleanup = () => {
    if (cleaned) return;
    cleaned = true;
    if (timer !== null) {
      clearTimeout(timer);
      timer = null;
    }
    if (callerSignal) {
      callerSignal.removeEventListener('abort', abortFromCaller);
    }
  };

  return { signal: controller.signal, cleanup };
}

function isRetryableMethod(config) {
  const method = (config.method || 'GET').toUpperCase();
  if (method === 'GET' || method === 'HEAD') return true;
  const headers = config.headers || {};
  return Object.keys(headers).some(
    (name) => name.toLowerCase() === 'idempotency-key' && Boolean(headers[name])
  );
}

function shouldRetry(config, response, { noRetry = false, retryOn503 = true } = {}) {
  if (noRetry) return false;
  if (response.status === 503 && retryOn503 === false) return false;
  if (!RETRYABLE_STATUS.has(response.status)) return false;
  return isRetryableMethod(config);
}

function isTransientFetchTypeError(error) {
  return error?.name === 'TypeError' || error instanceof TypeError;
}

/**
 * Mapea TimeoutError/AbortError/TypeError del transporte al mensaje operativo exacto. Conserva
 * `name: AbortError` para que los flujos existentes que ignoran cancelaciones sigan funcionando.
 */
export function mapNetworkError(error) {
  const name = error?.name;
  if (name !== 'TimeoutError' && name !== 'AbortError' && !isTransientFetchTypeError(error)) {
    return error;
  }
  const mapped = new ApiError(CONNECTION_INTERRUPTED_MESSAGE, 0, null);
  mapped.name = name === 'AbortError' ? 'AbortError' : (name === 'TimeoutError' ? 'TimeoutError' : 'NetworkError');
  mapped.isNetworkError = true;
  mapped.cause = error;
  return mapped;
}

/** true cuando el resultado de la mutación es incierto y conviene reconciliar contra el servidor. */
export function isUncertainRequestError(error) {
  if (!error) return false;
  return error.isNetworkError === true
    || error.name === 'TimeoutError'
    || error.name === 'AbortError'
    || error.status === 0
    || error.status === 422;
}

export class ApiError extends Error {
  constructor(message, status, body) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.body = body;
    // 8.150 (T8, design D5/D7): extensiones ProblemDetails del gate de acciones protegidas.
    // Aditivas: los flujos 401/403 existentes conservan su manejo y forma.
    const extensions = body && typeof body === 'object' ? body : null;
    this.authorizationRequired = extensions?.authorizationRequired === true
      || extensions?.AuthorizationRequired === true;
    this.authorizationAction = typeof extensions?.authorizationAction === 'string'
      ? extensions.authorizationAction
      : (typeof extensions?.AuthorizationAction === 'string' ? extensions.AuthorizationAction : null);
  }
}

/**
 * Realiza una petición HTTP al backend.
 * @param {string} endpoint - Ruta relativa (ej: "/api/products/suggestions")
 * @param {object} options - Opciones adicionales de fetch (method, body, headers, signal, responseType, etc.)
 * @returns {Promise<any>} - La respuesta parseada según responseType, o null para 204 No Content.
 */
export async function apiFetch(endpoint, options = {}) {
  const url = `${CURRENT_BASE_URL}${endpoint}`;

  const {
    headers: customHeaders,
    signal: callerSignal,
    _includeMeta,
    responseType = 'auto',
    timeoutMs: explicitTimeoutMs,
    noRetry = false,
    retryOn503 = true,
    ...restOptions
  } = options;
  const config = {
    credentials: 'include',
    ...restOptions,
    headers: {
      'Content-Type': 'application/json',
      'Accept': 'application/json',
      'X-Client-Platform': 'Web',
      'X-Client-Version': CLIENT_VERSION,
      'X-Claim-Session': getClaimSessionId(),
      'X-Claim-Terminal': getClaimTerminalLabel(),
      ...customHeaders,
    },
  };

  // No enviar Content-Type para peticiones sin body (GET, DELETE)
  if (!config.body) {
    delete config.headers['Content-Type'];
  }

  const timeoutMs = resolveRequestTimeoutMs(endpoint, explicitTimeoutMs, config.method);

  let cleanupRequestSignal = () => {};
  try {
    let response;
    for (let attempt = 0; attempt <= MAX_RETRIES; attempt++) {
      const requestSignal = createRequestSignal(timeoutMs, callerSignal);
      cleanupRequestSignal = requestSignal.cleanup;
      try {
        response = await fetch(url, { ...config, signal: requestSignal.signal });
      } catch (err) {
        // 13A.5 / S15: una caída transitoria de red reintenta UNA vez con la MISMA Idempotency-Key.
        if (!noRetry && isTransientFetchTypeError(err) && attempt < MAX_RETRIES && isRetryableMethod(config)) {
          requestSignal.cleanup();
          await new Promise((resolve) => setTimeout(resolve, NETWORK_RETRY_DELAY_MS));
          continue;
        }
        throw mapNetworkError(err);
      }
      if (attempt === MAX_RETRIES || !shouldRetry(config, response, { noRetry, retryOn503 })) break;
      requestSignal.cleanup();
      await new Promise((resolve) => setTimeout(resolve, STATUS_RETRY_DELAY_MS));
    }

    // 204 No Content — no hay body que parsear
    if (response.status === 204) {
      return _includeMeta
        ? { data: null, totalCount: 0, notPickedCount: 0, partialCount: 0 }
        : null;
    }

    if (!response.ok) {
      if (response.status === 401 && !endpoint.includes('api/auth/login')) {
        try {
          // 8.5-WEB4: limpiar el perfil guardado (PII) al revocar la sesión por 401.
          localStorage.removeItem('pos_user');
          localStorage.removeItem('pos_token');
          sessionStorage.clear();
          if (typeof window !== 'undefined') {
            window.dispatchEvent(new CustomEvent('pos_unauthorized'));
          }
        } catch (err) {
          if (typeof console !== 'undefined' && console.warn) {
            console.warn('Error clearing storage on 401:', err);
          }
        }
      }

      let errorMessage = response.status === 401
        ? 'Cédula o contraseña incorrecta.'
        : `Error ${response.status}: ${response.statusText}`;
      let errorBody = null;

      try {
        const rawBody = await response.text();
        if (rawBody) {
          errorBody = rawBody;
          try {
            const jsonErr = JSON.parse(rawBody);
            errorBody = jsonErr;
            if (jsonErr.requiresPasswordChange) {
              const err = new ApiError(jsonErr.message || 'Debe cambiar su contraseña antes de continuar.', response.status, jsonErr);
              err.requiresPasswordChange = true;
              throw err;
            }
            if (jsonErr.message) errorMessage = jsonErr.message;
            else if (jsonErr.Message) errorMessage = jsonErr.Message;
            else if (jsonErr.detail) errorMessage = jsonErr.detail;
            else if (jsonErr.Detail) errorMessage = jsonErr.Detail;
            else if (Array.isArray(jsonErr.errors) && jsonErr.errors.length > 0) {
              errorMessage = jsonErr.errors.join('; ');
            } else if (jsonErr.errors && typeof jsonErr.errors === 'object') {
              errorMessage = Object.values(jsonErr.errors).flat().join('; ');
            } else if (jsonErr.title) errorMessage = jsonErr.title;
            else if (jsonErr.Title) errorMessage = jsonErr.Title;
          } catch (e) {
            if (e.requiresPasswordChange) throw e;
            // 8.9-M15: descartar cuerpos que contengan marcas HTML/markup ('<' o '>') para
            // nunca volcar HTML crudo u otro contenido no estructurado a la UI.
            if (!/</.test(rawBody) && !/>/.test(rawBody) && rawBody.length < 300) {
              errorMessage = rawBody;
            }
          }
        }
      } catch (e) {
        if (e.requiresPasswordChange) throw e;
      }
      throw new ApiError(errorMessage, response.status, errorBody);
    }

    // Intentar parsear como JSON, si falla retornar texto plano
    const contentType = response.headers.get('content-type');
    const data = responseType === 'blob'
      ? await response.blob()
      : contentType && contentType.includes('application/json')
        ? await response.json()
        : await response.text();

    if (_includeMeta) {
      const readCountHeader = (name) => {
        const value = Number(response.headers.get(name) || 0);
        return Number.isFinite(value) ? value : 0;
      };
      return {
        data,
        totalCount: readCountHeader('X-Total-Count'),
        // S2: chip counts travel only on the pending-pickups response; defaults keep
        // the previous getWithMeta destructuring source-compatible elsewhere.
        notPickedCount: readCountHeader('X-Not-Picked-Count'),
        partialCount: readCountHeader('X-Partial-Count'),
      };
    }
    return data;
  } finally {
    cleanupRequestSignal();
  }
}

/**
 * Resolves the server-side pagination window for a page-based list. The requested
 * page is clamped into [1, totalPages] so an out-of-range page (for example after
 * a filter shrinks the dataset) is reloaded at the last page that still exists.
 * @param {number} totalCount
 * @param {number} currentPage
 * @param {number} pageSize
 * @returns {{totalCount: number, totalPages: number, currentPage: number}}
 */
export function resolvePaginationState(totalCount, currentPage, pageSize) {
  const normalizedTotal = Math.max(0, Number(totalCount) || 0);
  const normalizedSize = Math.max(1, Number(pageSize) || 1);
  const totalPages = Math.max(1, Math.ceil(normalizedTotal / normalizedSize));
  const requestedPage = Math.max(1, Number(currentPage) || 1);
  return {
    totalCount: normalizedTotal,
    totalPages,
    currentPage: Math.min(requestedPage, totalPages),
  };
}

/**
 * Atajos para métodos HTTP comunes.
 */
export const api = {
  get: (endpoint, signal) =>
    apiFetch(endpoint, { method: 'GET', signal }),

  // 8.14-N1: GET devolviendo { data, totalCount } para paginación (X-Total-Count).
  getWithMeta: (endpoint, signal) =>
    apiFetch(endpoint, { method: 'GET', signal, _includeMeta: true }),

  getBlob: (endpoint, optionsOrSignal) => {
    const opts = (optionsOrSignal && typeof optionsOrSignal === 'object' && !('aborted' in optionsOrSignal))
      ? optionsOrSignal
      : { signal: optionsOrSignal };
    return apiFetch(endpoint, { method: 'GET', ...opts, responseType: 'blob' });
  },

  post: (endpoint, body, optionsOrSignal) => {
    const opts = (optionsOrSignal && typeof optionsOrSignal === 'object' && !('aborted' in optionsOrSignal))
      ? optionsOrSignal
      : { signal: optionsOrSignal };
    return apiFetch(endpoint, {
      method: 'POST',
      body: body ? JSON.stringify(body) : undefined,
      ...opts,
    });
  },

  put: (endpoint, body, optionsOrSignal) => {
    const opts = (optionsOrSignal && typeof optionsOrSignal === 'object' && !('aborted' in optionsOrSignal))
      ? optionsOrSignal
      : { signal: optionsOrSignal };
    return apiFetch(endpoint, {
      method: 'PUT',
      body: body ? JSON.stringify(body) : undefined,
      ...opts,
    });
  },

  delete: (endpoint, signal) =>
    apiFetch(endpoint, { method: 'DELETE', signal }),
};

/**
 * Expone la URL base para que el servicio de SignalR pueda construir
 * la URL del hub sin duplicar la configuración.
 */
export function getBaseUrl() {
  return CURRENT_BASE_URL;
}
