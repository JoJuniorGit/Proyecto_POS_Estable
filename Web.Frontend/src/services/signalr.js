import * as signalR from '@microsoft/signalr';
import { api, getBaseUrl } from './api';

let connection = null;

// LOTE 22C (S3): estado del supervisor de reconexión. `hubHandlers` no nulo significa que la
// sesión autenticada quiere el hub vivo; `disconnectRateHub` (logout/desmontaje) lo anula y
// cancela cualquier reintento pendiente.
let hubHandlers = null;
let connectionFactory = null;
let restartTimer = null;
let restartAttempt = 0;
let refreshOnNextConnect = false;
let hasConnectedOnce = false;
let rebuilding = false;
let recoveryListenersAttached = false;
let setTimeoutFn = (fn, ms) => setTimeout(fn, ms);
let clearTimeoutFn = (id) => clearTimeout(id);
let refreshRateFromApi = defaultRefreshRate;

// LOTE 22C (S3): backoff acotado 5s → 15s → 30s → 60s (máximo). Un fallo de `start` o un
// `onclose` tras agotar `withAutomaticReconnect` reconstruye la conexión, nunca la reutiliza.
export const RATE_HUB_RESTART_DELAYS_MS = [5000, 15000, 30000, 60000];

// Señal opcional de recuperación de salud de la red (p. ej. un sondeo de /api/health que vuelve
// a responder). `online` cubre la recuperación del navegador.
export const HEALTH_RECOVERED_EVENT = 'pos_health_recovered';

const RECOVERY_EVENTS = ['online', HEALTH_RECOVERED_EVENT];

export function resolveRateHubRestartDelay(attempt) {
  const raw = Number(attempt) || 0;
  const index = Math.max(0, Math.min(raw, RATE_HUB_RESTART_DELAYS_MS.length - 1));
  return RATE_HUB_RESTART_DELAYS_MS[index];
}

// 8.157 (SEC-07, REQ-HFC-02): evento exacto que el servidor empuja al grupo user:{id} cuando
// revoca la sesión (InvalidateUserSessionsAsync) sobre ambos hubs.
export const FORCE_DISCONNECT_EVENT = 'ForceDisconnect';

// 8.157: la notificación de revocación reutiliza el mecanismo existente de sesión expirada:
// api.js emite 'pos_unauthorized' ante un 401 y AuthContext lo escucha para limpiar la sesión
// en memoria y volver al login. Como la revocación la origina el servidor (sello invalidado),
// aquí no se repite el POST /api/auth/logout: la próxima llamada REST rechazada completará
// ese flujo 401 existente.
export const SESSION_REVOKED_EVENT = 'pos_unauthorized';

export function notifySessionRevoked() {
  if (typeof window !== 'undefined') {
    window.dispatchEvent(new CustomEvent(SESSION_REVOKED_EVENT));
  }
}

/**
 * 8.157 (SEC-07, REQ-HFC-02): registra el manejo de ForceDisconnect sobre la conexión del hub
 * de tasa. El stop explícito impide que withAutomaticReconnect reactive el socket y el patrón
 * off/on evita handlers duplicados cuando rewireHandlers corre en cada connectRateHub.
 * Exportado para poder probarlo con una conexión fake.
 * @param {object} conn - Conexión SignalR (o fake con off/on/stop).
 * @param {object} [options] - onRevoked/logger/onStopped inyectables; defaults de producción.
 */
export function handleForceDisconnect(conn, { onRevoked = notifySessionRevoked, logger = console, onStopped = () => {} } = {}) {
  conn.off(FORCE_DISCONNECT_EVENT);
  conn.on(FORCE_DISCONNECT_EVENT, () => {
    logger.warn('[SignalR] Sesión revocada por el servidor; cerrando conexión de tasa en tiempo real.');
    Promise.resolve()
      .then(() => conn.stop())
      .catch(() => {})
      .finally(() => {
        // Liberar la conexión módulo para que un futuro connectRateHub reconstruya el socket
        // en vez de devolver esta conexión ya detenida.
        if (connection === conn) connection = null;
        // S3: una revocación no debe dejar un reintento de fondo programado.
        onStopped();
        onRevoked();
      });
  });
}

async function defaultRefreshRate() {
  const data = await api.get('/api/exchange-rate/today');
  const value = data?.value ?? data?.Value;
  return typeof value === 'number' && value > 0 ? value : null;
}

function clearRestartTimer() {
  if (restartTimer !== null) {
    clearTimeoutFn(restartTimer);
    restartTimer = null;
  }
}

function stopRestartLoop() {
  hubHandlers = null;
  restartAttempt = 0;
  refreshOnNextConnect = false;
  hasConnectedOnce = false;
  clearRestartTimer();
  detachRecoveryListeners();
}

function attachRecoveryListeners() {
  if (recoveryListenersAttached || typeof window === 'undefined' || typeof window.addEventListener !== 'function') return;
  for (const eventName of RECOVERY_EVENTS) {
    window.addEventListener(eventName, handleRecoverySignal);
  }
  recoveryListenersAttached = true;
}

function detachRecoveryListeners() {
  if (!recoveryListenersAttached) return;
  recoveryListenersAttached = false;
  if (typeof window === 'undefined' || typeof window.removeEventListener !== 'function') return;
  for (const eventName of RECOVERY_EVENTS) {
    window.removeEventListener(eventName, handleRecoverySignal);
  }
}

// S3: la recuperación de red (online) o de salud salta el backoff pendiente y reconstruye ya.
function handleRecoverySignal() {
  if (!hubHandlers) return;
  if (connection && connection.state !== 'Disconnected') return;
  clearRestartTimer();
  void rebuildConnection();
}

function scheduleRestart() {
  if (!hubHandlers || restartTimer !== null) return;
  const delay = resolveRateHubRestartDelay(restartAttempt);
  restartAttempt += 1;
  refreshOnNextConnect = true;
  restartTimer = setTimeoutFn(() => {
    restartTimer = null;
    void rebuildConnection();
  }, delay);
}

function buildConnection() {
  const hubUrl = `${getBaseUrl()}/hubs/exchange-rate`;
  return connectionFactory
    ? connectionFactory({ url: hubUrl })
    : new signalR.HubConnectionBuilder()
        .withUrl(hubUrl, { withCredentials: true })
        .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
        .configureLogging(signalR.LogLevel.Warning)
        .build();
}

async function refreshRateAfterReconnect() {
  if (!hubHandlers || typeof refreshRateFromApi !== 'function') return;
  try {
    const value = await refreshRateFromApi();
    if (value != null && hubHandlers?.onRateUpdate) {
      hubHandlers.onRateUpdate(value);
    }
  } catch (err) {
    console.warn('[SignalR] No se pudo refrescar la tasa tras reconectar:', err?.message);
  }
}

async function startConnection(conn) {
  try {
    await conn.start();
  } catch (err) {
    console.warn('[SignalR] Error al conectar con Hub de Tasa de Cambio:', err?.message);
    if (connection === conn) {
      connection = null;
      scheduleRestart();
    }
    return false;
  }

  if (connection !== conn) return false;

  // Un start exitoso invalida cualquier backoff pendiente (evita un rebuild redundante).
  clearRestartTimer();
  restartAttempt = 0;
  const shouldRefresh = refreshOnNextConnect || hasConnectedOnce;
  refreshOnNextConnect = false;
  hasConnectedOnce = true;
  if (shouldRefresh) {
    await refreshRateAfterReconnect();
  }
  return true;
}

async function rebuildConnection() {
  if (!hubHandlers || rebuilding) return connection;
  rebuilding = true;
  try {
    const previous = connection;
    connection = null;
    if (previous) {
      try {
        await previous.stop();
      } catch {
        // La conexión ya estaba cerrada.
      }
    }

    // Un logout durante el stop no debe dejar un socket nuevo huérfano.
    const handlers = hubHandlers;
    if (!handlers) return null;

    const next = buildConnection();
    connection = next;
    rewireHandlers(handlers.onRateUpdate, handlers.onHoldSalesUpdated, handlers.onPaymentMethodsUpdated);
    // Tras agotar el auto-reconnect, onclose dispara el backoff; el stop explícito de
    // disconnectRateHub limpia `connection` antes para que el handler no rearme nada.
    if (typeof next.onclose === 'function') {
      next.onclose(() => {
        if (connection !== next) return;
        connection = null;
        scheduleRestart();
      });
    }
    // S3: un auto-reconnect exitoso también refresca la tasa por API (no llega por `start`).
    if (typeof next.onreconnected === 'function') {
      next.onreconnected(() => {
        void refreshRateAfterReconnect();
      });
    }
    await startConnection(next);
    return next;
  } finally {
    rebuilding = false;
  }
}

// 8.6-M2: cada mensaje del hub produce UN SOLO dispatch. Los callbacks registrados por
// ExchangeRateProvider ya despachan el CustomEvent de ventana (onHoldSalesUpdated,
// onPaymentMethodsUpdated). Aquí NO se despacha de nuevo, para evitar doble notificación.
const rewireHandlers = (onRateUpdate, onHoldSalesUpdated, onPaymentMethodsUpdated) => {
  // ReceiveRateUpdate se registra una sola vez en la construcción (ver abajo).
  if (onHoldSalesUpdated) {
    connection.off('OnHoldSalesUpdated');
    connection.on('OnHoldSalesUpdated', () => onHoldSalesUpdated());
  }
  if (onPaymentMethodsUpdated) {
    connection.off('OnPaymentMethodsUpdated');
    connection.on('OnPaymentMethodsUpdated', () => onPaymentMethodsUpdated());
  }

  // 8.6-M4: off/on explícito para la tasa en re-conexiones evita suscriptores acumulados.
  connection.off('ReceiveRateUpdate');
  connection.on('ReceiveRateUpdate', (newRate) => {
    if (typeof newRate === 'number' && onRateUpdate) {
      onRateUpdate(newRate);
    }
  });

  connection.off('OnCurrencyFormatUpdated');
  connection.on('OnCurrencyFormatUpdated', (newFormat) => {
    if (newFormat) {
      window.dispatchEvent(new CustomEvent('onCurrencyFormatUpdated', { detail: newFormat }));
    }
  });

  // 8.212-WU5: the server publishes CashDrawerChanged(sessionId) after a committed operation.
  connection.off('CashDrawerChanged');
  connection.on('CashDrawerChanged', (sessionId) => {
    if (typeof window !== 'undefined') {
      window.dispatchEvent(new CustomEvent('onCashDrawerChanged', { detail: { sessionId } }));
    }
  });

  // Unified closure control center (S9): broadcast lock state changes to every open page.
  connection.off('ShiftOperationalLocksChanged');
  connection.on('ShiftOperationalLocksChanged', (sessionId, isCashOperationsLocked, isSalesLocked) => {
    if (typeof window !== 'undefined') {
      window.dispatchEvent(new CustomEvent('onShiftOperationalLocksChanged', {
        detail: {
          sessionId: sessionId ?? null,
          isCashOperationsLocked: isCashOperationsLocked === true,
          isSalesLocked: isSalesLocked === true,
        },
      }));
    }
  });

  connection.off('PendingPickupsUpdated');
  connection.on('PendingPickupsUpdated', () => {
    if (typeof window !== 'undefined') {
      window.dispatchEvent(new CustomEvent('onPendingPickupsUpdated'));
    }
  });

  connection.off('CreditReceivablesUpdated');
  connection.on('CreditReceivablesUpdated', () => {
    if (typeof window !== 'undefined') {
      window.dispatchEvent(new CustomEvent('onCreditReceivablesUpdated'));
    }
  });

  // 8.157 (SEC-07, REQ-HFC-02): la revocación del servidor detiene este hub.
  handleForceDisconnect(connection, { onStopped: stopRestartLoop });
};

/**
 * Conecta al Hub de SignalR para recibir actualizaciones de la tasa de cambio, ventas en espera y métodos de pago en tiempo real.
 * @param {function(number): void} onRateUpdate - Callback ejecutado al recibir una nueva tasa
 * @param {function(): void} [onHoldSalesUpdated] - Callback ejecutado cuando se recalculan las ventas en espera
 * @param {function(): void} [onPaymentMethodsUpdated] - Callback ejecutado cuando cambian los métodos de pago
 * @param {object} [options] - Opciones de infraestructura (inyección usada por el harness de tests).
 * @param {function({url: string}): object} [options.connectionFactory] - Factory alternativa de la conexión;
 *   por defecto construye el HubConnection real con auto-reconnect y logging Warning.
 */
export async function connectRateHub(onRateUpdate, onHoldSalesUpdated, onPaymentMethodsUpdated, options = {}) {
  hubHandlers = { onRateUpdate, onHoldSalesUpdated, onPaymentMethodsUpdated };
  if (typeof options.connectionFactory === 'function') connectionFactory = options.connectionFactory;
  if (typeof options.setTimeoutFn === 'function') setTimeoutFn = options.setTimeoutFn;
  if (typeof options.clearTimeoutFn === 'function') clearTimeoutFn = options.clearTimeoutFn;
  if (typeof options.refreshRate === 'function') refreshRateFromApi = options.refreshRate;
  attachRecoveryListeners();
  clearRestartTimer();

  const existing = connection;
  if (existing && existing.state !== 'Disconnected' && existing.state !== 'Disconnecting') {
    rewireHandlers(onRateUpdate, onHoldSalesUpdated, onPaymentMethodsUpdated);
    return existing;
  }

  if (existing) {
    // S3: una conexión en Disconnected (auto-reconnect agotado) NUNCA se reutiliza.
    connection = null;
    refreshOnNextConnect = true;
    clearRestartTimer();
    restartAttempt = 0;
    try {
      await existing.stop();
    } catch {
      // La conexión ya estaba cerrada.
    }
  }

  return rebuildConnection();
}

/**
 * Desconecta el Hub de SignalR y detiene el supervisor de reconexión (logout/desmontaje).
 */
export async function disconnectRateHub() {
  hubHandlers = null;
  clearRestartTimer();
  connectionFactory = null;
  restartAttempt = 0;
  refreshOnNextConnect = false;
  hasConnectedOnce = false;
  refreshRateFromApi = defaultRefreshRate;
  setTimeoutFn = (fn, ms) => setTimeout(fn, ms);
  clearTimeoutFn = (id) => clearTimeout(id);
  detachRecoveryListeners();

  const conn = connection;
  connection = null;
  if (conn) {
    try {
      await conn.stop();
    } catch {
      // Ignorar errores al desconectar
    }
  }
}