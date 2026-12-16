import { createContext, useCallback, useContext, useEffect, useRef, useState } from 'react';
import { api, createRequestSignal } from '../services/api';
import { disconnectAuthorizationHub } from '../services/authorizationHub';
import { getClaimSessionId, resetClaimSessionId } from '../utils/claimSession';
import { runShutdownCleanups } from '../utils/shutdownRegistry';

const AuthContext = createContext(null);

/** Shared marker: another tab may still hold the web session even if this tab has no profile. */
export const WEB_SESSION_FLAG = 'pos_web_session_active';
const LOGOUT_BROADCAST_KEY = 'pos_logout_broadcast';
const AUTH_STORAGE_KEYS = new Set(['pos_user', 'pos_token', WEB_SESSION_FLAG]);
export const DEFAULT_IDLE_TIMEOUT_MS = 30 * 60 * 1000;
const MIN_IDLE_TIMEOUT_MS = 60 * 1000;

function readStorage(storage, key) {
  try {
    return storage?.getItem(key) ?? null;
  } catch {
    return null;
  }
}

function getSessionStorage() {
  try {
    return typeof sessionStorage !== 'undefined' ? sessionStorage : null;
  } catch {
    return null;
  }
}

function getLocalStorage() {
  try {
    return typeof localStorage !== 'undefined' ? localStorage : null;
  } catch {
    return null;
  }
}

function isAuthLogoutStorageEvent(event) {
  if (!event) return false;
  if (event.key === null) return true;
  const removed = event.newValue === null || event.newValue === undefined;
  if (event.key === LOGOUT_BROADCAST_KEY) return !removed;
  return removed && AUTH_STORAGE_KEYS.has(event.key);
}

function writeStorage(storage, key, value) {
  try {
    if (value === null) storage?.removeItem(key);
    else storage?.setItem(key, value);
  } catch {
    // Storage can be unavailable (privacy mode); auth still works in memory.
  }
}

function clearStorage(storage) {
  try {
    storage?.clear();
  } catch {
    // Storage can be unavailable (privacy mode).
  }
}

/**
 * Resolves the inactivity timeout from a minutes value. Missing/invalid values fall back to
 * 30 minutes; values below one minute are clamped so a bad config cannot log users out instantly.
 */
export function resolveIdleTimeoutMs(rawMinutes) {
  const minutes = Number(rawMinutes);
  if (!Number.isFinite(minutes) || minutes <= 0) return DEFAULT_IDLE_TIMEOUT_MS;
  return Math.max(MIN_IDLE_TIMEOUT_MS, minutes * 60 * 1000);
}

const ACTIVITY_EVENTS = ['mousemove', 'keydown', 'click', 'touchstart', 'scroll'];

/**
 * Inactivity watcher used by AuthProvider. Activity only records a timestamp; a low-frequency
 * interval compares it with the timeout, so mousemove does not reset a timer on every event.
 */
export function createInactivityWatcher({
  timeoutMs = DEFAULT_IDLE_TIMEOUT_MS,
  onIdle = () => {},
  now = () => Date.now(),
  setIntervalFn = setInterval,
  clearIntervalFn = clearInterval,
  addEventListenerFn = () => {},
  removeEventListenerFn = () => {},
} = {}) {
  let lastActivity = now();
  let stopped = false;

  const mark = () => {
    lastActivity = now();
  };

  const check = () => {
    if (stopped) return;
    if (now() - lastActivity >= timeoutMs) {
      stop();
      onIdle();
    }
  };

  const intervalMs = Math.min(30_000, Math.max(1_000, Math.floor(timeoutMs / 2)));
  const intervalId = setIntervalFn(check, intervalMs);
  for (const eventName of ACTIVITY_EVENTS) {
    addEventListenerFn(eventName, mark, { passive: true });
  }

  function stop() {
    if (stopped) return;
    stopped = true;
    clearIntervalFn(intervalId);
    for (const eventName of ACTIVITY_EVENTS) {
      removeEventListenerFn(eventName, mark, { passive: true });
    }
  }

  return { mark, stop, check };
}

/**
 * Decides what to do when the app mounts without a profile in this tab:
 * - another tab already owns the session (shared localStorage flag) -> restore via /me;
 * - otherwise -> clear any residual HttpOnly cookie with a logout request.
 * This avoids the multi-tab bug where an empty new tab would revoke the session of the active one.
 */
export async function bootstrapWebSession({
  hasStoredProfile,
  hasSharedActiveFlag,
  fetchMe,
  logoutRequest,
}) {
  if (hasStoredProfile) {
    return { action: 'stored' };
  }

  if (hasSharedActiveFlag) {
    try {
      const me = await fetchMe();
      if (me) {
        return { action: 'restored', user: me };
      }
    } catch {
      // Expired/revoked cookie: fall through to the residual cleanup.
    }
  }

  try {
    await logoutRequest();
  } catch {
    // Logout is best effort; local state is already clean.
  }
  return { action: 'logged-out' };
}

// 8.5-WEB4: Whitelist estricta de campos del perfil de usuario. La forma dual "data.user || data"
// podía persistir campos no relacionados (tokens, flags internos) que lleguen dentro de "data".
// Solamente se conservan los campos consumidos por la UI; todo lo demás se descarta.
export function normalizeUserProfile(src) {
  if (!src || typeof src !== 'object') return null;
  const role = src.role ?? null;
  // Model A (S3): close flags default to Admin-only when the payload omits them.
  const roleKey = String(role ?? '').trim().toLowerCase();
  const isAdminRole = roleKey === 'admin' || roleKey === '3';
  const resolveCloseFlag = (value) => (
    value === null || value === undefined ? isAdminRole : Boolean(value)
  );
  return {
    id: src.id ?? null,
    name: src.name ?? null,
    cedula: src.cedula ?? null,
    role,
    canCloseCashDrawer: resolveCloseFlag(src.canCloseCashDrawer),
    canCloseDailySales: resolveCloseFlag(src.canCloseDailySales),
  };
}

function readStoredProfile() {
  try {
    // BAJO-5: Mover perfil a sessionStorage para que no persista indefinidamente si se cierra la pestaña.
    const saved = readStorage(getSessionStorage(), 'pos_user_profile');
    if (!saved) return null;
    return normalizeUserProfile(JSON.parse(saved));
  } catch {
    return null;
  }
}

/**
 * Builds the logout request carrying the claim session captured before the local cleanup
 * rotates it. api.js spreads caller headers after its default X-Claim-Session, so this value
 * wins; an absent id is omitted rather than sent as a literal "undefined". The signal comes
 * from createRequestSignal because legacy Android WebViews lack AbortSignal.timeout.
 */
export function buildLogoutRequest(claimSessionId) {
  const headers = {};
  if (claimSessionId) {
    headers['X-Claim-Session'] = claimSessionId;
  }
  const { signal, cleanup } = createRequestSignal(5000);
  return { signal, headers, cleanup };
}

export function AuthProvider({ children }) {
  const [user, setUser] = useState(readStoredProfile);
  const bootRunIdRef = useRef(0);
  const bootRequestRef = useRef(null);
  const logoutRef = useRef(null);

  const clearLocalSession = useCallback(() => {
    bootRunIdRef.current += 1;
    bootRequestRef.current?.abort();
    // Idempotent at the registry root: logout, 401 and cross-tab logout share this path.
    runShutdownCleanups();
    // El socket SignalR captura la cookie al conectar: al soltar la sesion debe cerrarse para
    // que el siguiente usuario no herede la identidad previa (p. ej. Admin -> Cajero).
    void disconnectAuthorizationHub();
    setUser(null);
    clearStorage(getSessionStorage());
    writeStorage(getLocalStorage(), 'pos_user', null);
    writeStorage(getLocalStorage(), 'pos_token', null);
    writeStorage(getLocalStorage(), WEB_SESSION_FLAG, null);
    resetClaimSessionId();
  }, []);

  const logout = useCallback(async () => {
    bootRunIdRef.current += 1;
    bootRequestRef.current?.abort();
    // The backend releases only the claims of the id it receives; capture it before the local
    // cleanup below calls resetClaimSessionId(), which would make api.js send a fresh one.
    const claimSessionId = getClaimSessionId();
    // Broadcast only from logout; clearLocalSession must not rebroadcast or tabs would loop.
    writeStorage(getLocalStorage(), LOGOUT_BROADCAST_KEY, String(Date.now()));
    // Clear local state first so the UI returns to login even if the network is down.
    clearLocalSession();

    let serverLogoutSucceeded = false;
    const logoutRequest = buildLogoutRequest(claimSessionId);
    try {
      await api.post('/api/auth/logout', null, {
        signal: logoutRequest.signal,
        headers: logoutRequest.headers,
      });
      serverLogoutSucceeded = true;
    } catch {
      serverLogoutSucceeded = false;
    } finally {
      logoutRequest.cleanup();
    }

    if (!serverLogoutSucceeded) {
      console.warn('[AuthContext] No se pudo confirmar la revocación de la sesión en el servidor.');
    }
  }, [clearLocalSession]);

  logoutRef.current = logout;

  // 8.7-M1: la UI debe reaccionar al 401/revocación. api.js emite 'pos_unauthorized' cuando el
  // servidor rechaza el token (stamp inválido tras logout/rotación o expiración). Aquí se limpia
  // el estado de sesión en memoria para volver a la pantalla de login.
  // #20: otras pestañas también cierran sesión al recibir el broadcast de logout o al limpiarse
  // el almacenamiento de auth (event.key === null / claves de sesión eliminadas).
  useEffect(() => {
    if (typeof window === 'undefined') return undefined;

    const handleUnauthorized = () => {
      clearLocalSession();
    };
    const handleStorage = (event) => {
      if (isAuthLogoutStorageEvent(event)) {
        clearLocalSession();
      }
    };

    window.addEventListener('pos_unauthorized', handleUnauthorized);
    window.addEventListener('storage', handleStorage);
    return () => {
      window.removeEventListener('pos_unauthorized', handleUnauthorized);
      window.removeEventListener('storage', handleStorage);
    };
  }, [clearLocalSession]);

  // Shared-terminal cleanup: a tab without a profile either belongs to another active tab
  // (restore via /me) or is a fresh login after a browser close/crash (clear residual cookie).
  useEffect(() => {
    if (typeof window === 'undefined') return;

    const storedProfile = readStoredProfile();
    if (storedProfile) {
      writeStorage(getLocalStorage(), WEB_SESSION_FLAG, '1');
      return;
    }

    let cancelled = false;
    const runId = ++bootRunIdRef.current;
    const controller = new AbortController();
    bootRequestRef.current = controller;
    const boot = async () => {
      const result = await bootstrapWebSession({
        hasStoredProfile: false,
        hasSharedActiveFlag: readStorage(getLocalStorage(), WEB_SESSION_FLAG) === '1',
        fetchMe: () => api.get('/api/auth/me', controller.signal),
        logoutRequest: () => api.post('/api/auth/logout', null, { signal: controller.signal }),
      });

      if (cancelled || runId !== bootRunIdRef.current) return;

      if (result.action === 'restored') {
        const sessionUser = normalizeUserProfile(result.user);
        if (sessionUser) {
          setUser(sessionUser);
          writeStorage(getSessionStorage(), 'pos_user_profile', JSON.stringify(sessionUser));
          writeStorage(getLocalStorage(), WEB_SESSION_FLAG, '1');
          return;
        }
      }

      writeStorage(getLocalStorage(), WEB_SESSION_FLAG, null);
      writeStorage(getSessionStorage(), 'pos_user_profile', null);
    };

    boot();
    return () => {
      cancelled = true;
      controller.abort();
    };
  }, []);

  const configuredIdleMinutes = typeof import.meta !== 'undefined'
    ? import.meta.env?.VITE_WEB_IDLE_TIMEOUT_MINUTES
    : undefined;
  const idleTimeoutMs = resolveIdleTimeoutMs(configuredIdleMinutes);

  useEffect(() => {
    if (!user || typeof window === 'undefined') return undefined;

    const watcher = createInactivityWatcher({
      timeoutMs: idleTimeoutMs,
      onIdle: () => {
        console.warn('[AuthContext] Sesión cerrada por inactividad.');
        logoutRef.current?.();
      },
      addEventListenerFn: (eventName, handler, options) => window.addEventListener(eventName, handler, options),
      removeEventListenerFn: (eventName, handler, options) => window.removeEventListener(eventName, handler, options),
    });

    return () => watcher.stop();
  }, [user, idleTimeoutMs]);

  const login = async (cedula, password) => {
    if (!cedula || !cedula.trim()) {
      throw new Error('Por favor ingrese su número de cédula.');
    }
    if (!password) {
      throw new Error('Por favor ingrese su contraseña.');
    }

    // A slow residual-cookie cleanup must not race an explicit login.
    bootRunIdRef.current += 1;
    bootRequestRef.current?.abort();

    // Cualquier socket de una sesion anterior debe reconstruirse con la cookie del nuevo login.
    void disconnectAuthorizationHub();

    const data = await api.post('/api/auth/login', {
      cedula: cedula.trim(),
      password: password,
      platform: 'Web'
    });

    if (data?.requiresPasswordChange) {
      return { requiresPasswordChange: true, message: data.message };
    }

    const sessionUser = normalizeUserProfile(data.user || data);

    if (!sessionUser) {
      throw new Error('La respuesta del servidor no contiene un perfil de usuario válido.');
    }

    resetClaimSessionId();
    setUser(sessionUser);
    writeStorage(getSessionStorage(), 'pos_user_profile', JSON.stringify(sessionUser));
    writeStorage(getLocalStorage(), 'pos_user', null);
    writeStorage(getLocalStorage(), 'pos_token', null);
    writeStorage(getLocalStorage(), WEB_SESSION_FLAG, '1');
    return sessionUser;
  };

  const changePassword = async (cedula, currentPassword, newPassword) => {
    const res = await api.post('/api/auth/change-password', {
      cedula: cedula.trim(),
      currentPassword: currentPassword,
      newPassword: newPassword
    });
    return res;
  };

  return (
    <AuthContext.Provider value={{ user, login, changePassword, logout, isAuthenticated: !!user }}>
      {children}
    </AuthContext.Provider>
  );
}

export function useAuth() {
  const context = useContext(AuthContext);
  if (!context) {
    throw new Error('useAuth debe ser usado dentro de un AuthProvider');
  }
  return context;
}
