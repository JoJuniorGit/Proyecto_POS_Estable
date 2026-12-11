// 8.150 (T7, design D7): maquina de estados pura del flujo de espera web.
// Sin dependencias de React ni del DOM para que `node --test` la ejercite directo.

import { bsToUsd } from '../utils/money.js';

export const AUTHORIZATION_PHASES = Object.freeze({
  IDLE: 'idle',
  WAITING: 'waiting',
  LOCAL: 'local',
  GRANTED: 'granted',
  REJECTED: 'rejected',
  EXPIRED: 'expired',
});

// Textos exactos de la spec (remote-authorization-clients) + etiquetas minimas del
// formulario local alineadas con LoginPage ("Usuario"/"Contraseña").
export const AUTHORIZATION_STRINGS = Object.freeze({
  waiting: 'Esperando autorización remota...',
  localAuthorization: 'Autorización Local',
  rejected: 'Solicitud rechazada.',
  expired: 'Expirada',
  invalidCredentials: 'Credenciales inválidas o sin privilegios para autorizar.',
  retry: 'Reintentar',
  cancel: 'Cancelar',
  username: 'Usuario',
  password: 'Contraseña',
  authorize: 'Autorizar',
});

export function createAuthorizationFlowState() {
  return {
    phase: AUTHORIZATION_PHASES.IDLE,
    requestId: null,
    context: null,
    expiresAt: null,
    deduplicated: false,
    token: null,
    resolutionMode: null,
    resolvedByName: null,
    reason: null,
  };
}

export function startAuthorizationWait(state, { requestId, expiresAt, context = null, deduplicated = false } = {}) {
  const base = state ?? createAuthorizationFlowState();
  return {
    ...base,
    phase: AUTHORIZATION_PHASES.WAITING,
    requestId,
    context,
    expiresAt,
    deduplicated: Boolean(deduplicated),
    token: null,
    resolutionMode: null,
    resolvedByName: null,
    reason: null,
  };
}

export function applyAuthorizationResolution(
  state,
  { approved, token = null, reason = null, resolutionMode = 'Remote', resolvedByName = null } = {}
) {
  if (!state || state.phase !== AUTHORIZATION_PHASES.WAITING) return state;

  if (approved) {
    return {
      ...state,
      phase: resolutionMode === 'Local' ? AUTHORIZATION_PHASES.LOCAL : AUTHORIZATION_PHASES.GRANTED,
      token,
      resolutionMode,
      resolvedByName,
      reason: null,
    };
  }

  return {
    ...state,
    phase: AUTHORIZATION_PHASES.REJECTED,
    token: null,
    resolutionMode: null,
    resolvedByName,
    reason: reason ?? null,
  };
}

// Aprobacion sin token recuperable (ventana vencida/borde de reconexion) se degrada a
// "Expirada": sin token no se puede reanudar la accion y el retry inicia una solicitud nueva.
export function applyAuthorizationExpiry(state) {
  if (!state || state.phase === AUTHORIZATION_PHASES.IDLE
    || state.phase === AUTHORIZATION_PHASES.REJECTED
    || state.phase === AUTHORIZATION_PHASES.EXPIRED) {
    return state;
  }

  return { ...state, phase: AUTHORIZATION_PHASES.EXPIRED, token: null };
}

// Retry = solicitud nueva (S5): solo desde "Expirada"; cualquier otro estado queda intacto.
export function retryAuthorizationWait(state, request) {
  if (!state || state.phase !== AUTHORIZATION_PHASES.EXPIRED) return state;
  return startAuthorizationWait(createAuthorizationFlowState(), request);
}

export function cancelAuthorizationWait() {
  return createAuthorizationFlowState();
}

// 8.151 (W2, R5/design D5): causas de liquidacion de la promesa del caller. El reducer expone
// el resultado exacto; el provider decide el momento (el rechazo liquida al instante, la
// expirada solo al desestimarse sin reintento) y el cierre del modal de acuse.
export const AUTHORIZATION_SETTLEMENTS = Object.freeze({
  REJECTION: 'rejection',
  EXPIRED_DISMISSAL: 'expired-dismissal',
  MANUAL_CANCEL: 'manual-cancel',
});

/**
 * 8.151 (W2, R5/design D5): liquida el resultado que recibe el caller segun la fase alcanzada.
 * - rejection: { ok:false, outcome:'rejected', reason, resolvedByName } (acuse abierto)
 * - expired-dismissal: { ok:false, outcome:'expired' } (desestimar sin reintentar)
 * - manual-cancel: { ok:false, cancelled:true } (cancelacion desde la espera; tambien cierra una
 *   concesion granted/local cuya ejecucion fallo, con paridad WPF donde Cancelar sigue disponible)
 * Devuelve null cuando la fase no corresponde al trigger (sin liquidacion pendiente).
 */
export function getAuthorizationSettlement(state, trigger) {
  if (!state) return null;

  if (trigger === AUTHORIZATION_SETTLEMENTS.REJECTION
    && state.phase === AUTHORIZATION_PHASES.REJECTED) {
    return {
      ok: false,
      outcome: 'rejected',
      reason: state.reason ?? null,
      resolvedByName: state.resolvedByName ?? null,
    };
  }

  if (trigger === AUTHORIZATION_SETTLEMENTS.EXPIRED_DISMISSAL
    && state.phase === AUTHORIZATION_PHASES.EXPIRED) {
    return { ok: false, outcome: 'expired' };
  }

  if (trigger === AUTHORIZATION_SETTLEMENTS.MANUAL_CANCEL
    && (state.phase === AUTHORIZATION_PHASES.WAITING
      || state.phase === AUTHORIZATION_PHASES.GRANTED
      || state.phase === AUTHORIZATION_PHASES.LOCAL)) {
    return { ok: false, cancelled: true };
  }

  return null;
}

// 8.151 (W2, R4-client): el retiro server-side solo aplica mientras la solicitud sigue Pending;
// el formulario de autorizacion local es una sub-vista de waiting (mismo requestId vivo).
export function isAuthorizationPending(state) {
  return Boolean(state) && state.phase === AUTHORIZATION_PHASES.WAITING && state.requestId != null;
}

function isPositiveMoney(value) {
  const num = Number(value);
  return Number.isFinite(num) && num > 0 ? num : null;
}

// Mismo techo comercial que manualPriceLogic.ceilToTwoDecimals: el epsilon evita que un valor
// exacto como 2 × 40,005 suba un centavo por representación binaria.
function ceilToTwoDecimals(value) {
  return Math.ceil((value - 1e-12) * 100) / 100;
}

function isManualPriceAuthorizationContext(context) {
  if (!context || typeof context !== 'object') return false;
  const action = context.actionType;
  if (action === 'ManualPriceOverride' || Number(action) === 1) return true;
  return action == null && (
    context.customUnitPriceUsd != null
    || context.customUnitPriceLocal != null
    || context.newPriceUsd != null
    || context.newPriceLocal != null
  );
}

/**
 * Normaliza el precio base y el precio solicitado del override manual a las dos monedas.
 * La moneda faltante se deriva con la tasa vigente y la misma precision del flujo de precio
 * manual (USD 4 decimales contables, Bs.S techo comercial a 2). Sin dato valido el campo queda
 * en null: el modal nunca recibe NaN, undefined ni un 0,00 inventado.
 */
export function deriveManualPriceAuthorizationPrices({
  basePriceUsd = null,
  basePriceLocal = null,
  newPriceUsd = null,
  newPriceLocal = null,
  customUnitPriceUsd = null,
  customUnitPriceLocal = null,
  exchangeRate = null,
} = {}) {
  const rate = isPositiveMoney(exchangeRate);
  let baseUsd = isPositiveMoney(basePriceUsd);
  let baseLocal = isPositiveMoney(basePriceLocal);
  const explicitNewUsd = isPositiveMoney(newPriceUsd);
  const explicitNewLocal = isPositiveMoney(newPriceLocal);
  // Un precio nuevo explícito manda sobre el legacy: si solo llega un lado, el otro se deriva
  // de la tasa y no se reutiliza el customUnitPriceLocal/Usd que pueda estar desalineado.
  const hasExplicitNewPrice = explicitNewUsd != null || explicitNewLocal != null;
  let nextUsd = hasExplicitNewPrice ? explicitNewUsd : isPositiveMoney(customUnitPriceUsd);
  let nextLocal = hasExplicitNewPrice ? explicitNewLocal : isPositiveMoney(customUnitPriceLocal);

  if (rate != null) {
    if (baseUsd != null && baseLocal == null) baseLocal = ceilToTwoDecimals(baseUsd * rate);
    else if (baseLocal != null && baseUsd == null) baseUsd = bsToUsd(baseLocal, rate);
    if (nextUsd != null && nextLocal == null) nextLocal = ceilToTwoDecimals(nextUsd * rate);
    else if (nextLocal != null && nextUsd == null) nextUsd = bsToUsd(nextLocal, rate);
  }

  return {
    basePriceUsd: baseUsd,
    basePriceLocal: baseLocal,
    newPriceUsd: nextUsd,
    newPriceLocal: nextLocal,
    exchangeRate: rate,
  };
}

/**
 * Amplia (sin reemplazar) el contexto del override manual con la comparativa opcional.
 * `details` permite al modal aportar el producto y los precios ya calculados; el provider lo
 * llama sin detalles para normalizar cualquier llamador. Las acciones no manuales se devuelven
 * intactas para no alterar caja chica, credito, devoluciones ni sus contratos.
 */
export function normalizeManualPriceAuthorizationContext(context, details = {}) {
  if (!isManualPriceAuthorizationContext(context)) return context;

  const product = details?.product && typeof details.product === 'object' ? details.product : null;
  const productName = context.productName || product?.name || null;
  const sku = (typeof product?.sku === 'string' && product.sku.trim())
    ? product.sku.trim()
    : (typeof context.sku === 'string' && context.sku.trim() ? context.sku.trim() : null);
  const prices = deriveManualPriceAuthorizationPrices({
    basePriceUsd: details.basePriceUsd ?? context.basePriceUsd,
    basePriceLocal: details.basePriceLocal ?? context.basePriceLocal,
    newPriceUsd: details.newPriceUsd ?? context.newPriceUsd,
    newPriceLocal: details.newPriceLocal ?? context.newPriceLocal,
    customUnitPriceUsd: context.customUnitPriceUsd,
    customUnitPriceLocal: context.customUnitPriceLocal,
    exchangeRate: details.exchangeRate ?? context.exchangeRate,
  });

  const normalized = { ...context, ...prices };
  if (productName != null) normalized.productName = productName;
  if (sku != null) normalized.sku = sku;
  return normalized;
}

export function getRemainingSeconds(expiresAt, now = Date.now()) {
  if (!expiresAt) return 0;
  const target = new Date(expiresAt).getTime();
  if (!Number.isFinite(target)) return 0;
  const diff = target - now;
  if (diff <= 0) return 0;
  // 8.151 (W2, R7/design D4c): piso, nunca techo: el display no muestra 00:01 con <1s vivo.
  return Math.floor(diff / 1000);
}

export function isAuthorizationExpired(expiresAt, now = Date.now()) {
  if (!expiresAt) return false;
  return getRemainingSeconds(expiresAt, now) <= 0;
}

// Residual 3 (8.188, S4): fallback REST del flujo de espera. Sin socket vivo el push de
// resolucion nunca llega a la terminal solicitante; el sondeo del estado recupera la resolucion
// (y el token del solicitante) sin depender del reconnect. 1s: la aprobacion se refleja casi al
// instante aun cuando el push se pierde o el socket queda half-open.
export const AUTHORIZATION_STATUS_POLL_INTERVAL_MS = 1000;

/**
 * Poller inyectable del estado de la solicitud (GET /api/authorizations/{id}) mientras la espera
 * esta viva. El push de SignalR sigue siendo la via primaria; el provider lo usa como safety net
 * tambien con el socket conectado (1s) para que un push perdido o half-open no espere al reconnect.
 */
export function createAuthorizationStatusPoller({
  intervalMs = AUTHORIZATION_STATUS_POLL_INTERVAL_MS,
  isHubConnected,
  recover,
  setIntervalFn = setInterval,
  clearIntervalFn = clearInterval,
} = {}) {
  if (typeof isHubConnected !== 'function' || typeof recover !== 'function') {
    throw new Error('createAuthorizationStatusPoller requiere { isHubConnected, recover }.');
  }

  let timer = null;

  return {
    start() {
      if (timer !== null) return;
      timer = setIntervalFn(() => {
        if (!isHubConnected()) recover();
      }, intervalMs);
    },
    stop() {
      if (timer === null) return;
      clearIntervalFn(timer);
      timer = null;
    },
    isRunning() {
      return timer !== null;
    },
  };
}