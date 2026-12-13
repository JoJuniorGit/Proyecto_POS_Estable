import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  AUTHORIZATION_PHASES,
  AUTHORIZATION_SETTLEMENTS,
  AUTHORIZATION_STATUS_POLL_INTERVAL_MS,
  AUTHORIZATION_STRINGS,
  applyAuthorizationExpiry,
  applyAuthorizationResolution,
  cancelAuthorizationWait,
  createAuthorizationFlowState,
  createAuthorizationStatusPoller,
  deriveManualPriceAuthorizationPrices,
  getAuthorizationSettlement,
  getRemainingSeconds,
  isAuthorizationExpired,
  isAuthorizationPending,
  normalizeManualPriceAuthorizationContext,
  retryAuthorizationWait,
  startAuthorizationWait,
} from './authorizationFlow.js';
import { buildAuthorizationRequestPayload } from './authorizationHub.js';

const EXPIRES_AT = '2026-10-08T12:00:30.000Z';
const NOW = Date.parse('2026-10-08T12:00:00.000Z');

function startWaiting() {
  return startAuthorizationWait(createAuthorizationFlowState(), {
    requestId: 7,
    expiresAt: EXPIRES_AT,
    context: { saleId: 445, productId: 5, productName: 'Café molido', quantity: 2 },
    deduplicated: false,
  });
}

describe('authorizationFlow state machine', () => {
  it('1. starts idle and moves to waiting with the request data', () => {
    const initial = createAuthorizationFlowState();
    assert.strictEqual(initial.phase, AUTHORIZATION_PHASES.IDLE);

    const waiting = startWaiting();
    assert.strictEqual(waiting.phase, AUTHORIZATION_PHASES.WAITING);
    assert.strictEqual(waiting.requestId, 7);
    assert.strictEqual(waiting.expiresAt, EXPIRES_AT);
    assert.strictEqual(waiting.context.saleId, 445);
    assert.strictEqual(waiting.deduplicated, false);
  });

  it('2. approved remote resolution grants with the token', () => {
    const granted = applyAuthorizationResolution(startWaiting(), {
      approved: true,
      token: 'jwt-token',
      resolutionMode: 'Remote',
      resolvedByName: 'Admin Dos',
    });

    assert.strictEqual(granted.phase, AUTHORIZATION_PHASES.GRANTED);
    assert.strictEqual(granted.token, 'jwt-token');
    assert.strictEqual(granted.resolutionMode, 'Remote');
    assert.strictEqual(granted.resolvedByName, 'Admin Dos');
  });

  it('3. approved local resolution grants in the local phase', () => {
    const local = applyAuthorizationResolution(startWaiting(), {
      approved: true,
      token: 'local-token',
      resolutionMode: 'Local',
      resolvedByName: 'Supervisora 80',
    });

    assert.strictEqual(local.phase, AUTHORIZATION_PHASES.LOCAL);
    assert.strictEqual(local.token, 'local-token');
    assert.strictEqual(local.resolutionMode, 'Local');
  });

  it('4. rejection keeps the reason and resolves the wait', () => {
    const rejected = applyAuthorizationResolution(startWaiting(), {
      approved: false,
      reason: 'Monto fuera de política',
      resolvedByName: 'Admin Uno',
    });

    assert.strictEqual(rejected.phase, AUTHORIZATION_PHASES.REJECTED);
    assert.strictEqual(rejected.reason, 'Monto fuera de política');
    assert.strictEqual(rejected.resolvedByName, 'Admin Uno');
  });

  it('5. expiry switches waiting to expired and an unrecoverable approval also expires', () => {
    assert.strictEqual(applyAuthorizationExpiry(startWaiting()).phase, AUTHORIZATION_PHASES.EXPIRED);

    const approvedWithoutToken = applyAuthorizationResolution(startWaiting(), {
      approved: true,
      token: null,
      resolutionMode: 'Remote',
    });
    assert.strictEqual(applyAuthorizationExpiry(approvedWithoutToken).phase, AUTHORIZATION_PHASES.EXPIRED);
  });

  it('6. retry starts a brand new request and only applies from expired', () => {
    const expired = applyAuthorizationExpiry(startWaiting());
    const retried = retryAuthorizationWait(expired, {
      requestId: 8,
      expiresAt: '2026-10-08T12:01:30.000Z',
      context: { saleId: 445, productId: 5, productName: 'Café molido', quantity: 2 },
      deduplicated: false,
    });

    assert.strictEqual(retried.phase, AUTHORIZATION_PHASES.WAITING);
    assert.strictEqual(retried.requestId, 8);
    assert.strictEqual(retried.expiresAt, '2026-10-08T12:01:30.000Z');
    assert.strictEqual(retried.context.saleId, 445);

    const untouched = startWaiting();
    assert.strictEqual(retryAuthorizationWait(untouched, { requestId: 9, expiresAt: EXPIRES_AT }), untouched);
  });

  it('7. cancel returns a fresh idle state', () => {
    const cancelled = cancelAuthorizationWait();
    assert.strictEqual(cancelled.phase, AUTHORIZATION_PHASES.IDLE);
    assert.strictEqual(cancelled.requestId, null);
  });

  it('8. countdown derives remaining seconds from expiresAt with a floor, never a ceiling', () => {
    assert.strictEqual(getRemainingSeconds(EXPIRES_AT, NOW), 30);
    assert.strictEqual(getRemainingSeconds(EXPIRES_AT, NOW + 500), 29);
    assert.strictEqual(getRemainingSeconds(EXPIRES_AT, NOW + 29_000), 1);
    assert.strictEqual(getRemainingSeconds(EXPIRES_AT, NOW + 29_500), 0);
    assert.strictEqual(getRemainingSeconds(EXPIRES_AT, NOW + 30_000), 0);
    assert.strictEqual(getRemainingSeconds(EXPIRES_AT, NOW + 90_000), 0);
    assert.strictEqual(getRemainingSeconds(null, NOW), 0);

    assert.strictEqual(isAuthorizationExpired(EXPIRES_AT, NOW), false);
    assert.strictEqual(isAuthorizationExpired(EXPIRES_AT, NOW + 29_500), true);
    assert.strictEqual(isAuthorizationExpired(EXPIRES_AT, NOW + 30_000), true);
  });

  it('9. exports the exact user-facing strings from the spec', () => {
    assert.strictEqual(AUTHORIZATION_STRINGS.waiting, 'Esperando autorización remota...');
    assert.strictEqual(AUTHORIZATION_STRINGS.localAuthorization, 'Autorización Local');
    assert.strictEqual(AUTHORIZATION_STRINGS.rejected, 'Solicitud rechazada.');
    assert.strictEqual(AUTHORIZATION_STRINGS.expired, 'Expirada');
    assert.strictEqual(AUTHORIZATION_STRINGS.invalidCredentials, 'Credenciales inválidas o sin privilegios para autorizar.');
    assert.strictEqual(AUTHORIZATION_STRINGS.retry, 'Reintentar');
    assert.strictEqual(AUTHORIZATION_STRINGS.cancel, 'Cancelar');
  });

  it('10. settles the caller immediately on rejection with reason and resolver, keeping the ack open', () => {
    const rejected = applyAuthorizationResolution(startWaiting(), {
      approved: false,
      reason: 'Monto fuera de política',
      resolvedByName: 'Admin Uno',
    });

    assert.deepStrictEqual(
      getAuthorizationSettlement(rejected, AUTHORIZATION_SETTLEMENTS.REJECTION),
      {
        ok: false,
        outcome: 'rejected',
        reason: 'Monto fuera de política',
        resolvedByName: 'Admin Uno',
      }
    );

    const rejectedWithoutReason = applyAuthorizationResolution(startWaiting(), { approved: false });
    assert.deepStrictEqual(
      getAuthorizationSettlement(rejectedWithoutReason, AUTHORIZATION_SETTLEMENTS.REJECTION),
      { ok: false, outcome: 'rejected', reason: null, resolvedByName: null }
    );

    // El cierre posterior del acuse no vuelve a liquidar la promesa.
    assert.strictEqual(getAuthorizationSettlement(rejected, AUTHORIZATION_SETTLEMENTS.MANUAL_CANCEL), null);
    assert.strictEqual(getAuthorizationSettlement(rejected, AUTHORIZATION_SETTLEMENTS.EXPIRED_DISMISSAL), null);
  });

  it('11. expiry keeps the caller pending while a retry starts a new request that can reach granted', () => {
    const expired = applyAuthorizationExpiry(startWaiting());

    // Desestimar la expirada sin reintentar liquida expired.
    assert.deepStrictEqual(
      getAuthorizationSettlement(expired, AUTHORIZATION_SETTLEMENTS.EXPIRED_DISMISSAL),
      { ok: false, outcome: 'expired' }
    );

    // Reintentar no liquida: vuelve a waiting y la promesa del caller sigue viva.
    const retried = retryAuthorizationWait(expired, {
      requestId: 8,
      expiresAt: EXPIRES_AT,
      context: null,
      deduplicated: false,
    });
    assert.strictEqual(retried.phase, AUTHORIZATION_PHASES.WAITING);
    assert.strictEqual(getAuthorizationSettlement(retried, AUTHORIZATION_SETTLEMENTS.EXPIRED_DISMISSAL), null);

    // El reintento exitoso alcanza el outcome granted por la via de aprobacion de siempre.
    const granted = applyAuthorizationResolution(retried, { approved: true, token: 'retry-token' });
    assert.strictEqual(granted.phase, AUTHORIZATION_PHASES.GRANTED);
    assert.strictEqual(granted.token, 'retry-token');
  });

  it('12. manual cancel settles cancelled and is distinguishable from rejection and expiry', () => {
    const cancelled = getAuthorizationSettlement(startWaiting(), AUTHORIZATION_SETTLEMENTS.MANUAL_CANCEL);

    assert.deepStrictEqual(cancelled, { ok: false, cancelled: true });
    assert.ok(!('outcome' in cancelled));
    assert.notDeepStrictEqual(cancelled, getAuthorizationSettlement(
      applyAuthorizationResolution(startWaiting(), { approved: false }),
      AUTHORIZATION_SETTLEMENTS.REJECTION
    ));

    // Triggers cruzados no liquidan: la fase manda.
    assert.strictEqual(getAuthorizationSettlement(startWaiting(), AUTHORIZATION_SETTLEMENTS.REJECTION), null);
    assert.strictEqual(
      getAuthorizationSettlement(applyAuthorizationExpiry(startWaiting()), AUTHORIZATION_SETTLEMENTS.MANUAL_CANCEL),
      null
    );
    assert.strictEqual(getAuthorizationSettlement(applyAuthorizationResolution(startWaiting(), { approved: false }), AUTHORIZATION_SETTLEMENTS.EXPIRED_DISMISSAL), null);
    assert.strictEqual(getAuthorizationSettlement(null, AUTHORIZATION_SETTLEMENTS.MANUAL_CANCEL), null);
  });

  it('12b. closes a granted wait whose execution failed (WPF parity: Cancelar sigue disponible)', () => {
    const granted = applyAuthorizationResolution(startWaiting(), { approved: true, token: 'tok-1', resolutionMode: 'Remote' });
    assert.strictEqual(granted.phase, AUTHORIZATION_PHASES.GRANTED);
    assert.deepStrictEqual(
      getAuthorizationSettlement(granted, AUTHORIZATION_SETTLEMENTS.MANUAL_CANCEL),
      { ok: false, cancelled: true }
    );

    const local = applyAuthorizationResolution(startWaiting(), { approved: true, token: 'tok-2', resolutionMode: 'Local' });
    assert.strictEqual(local.phase, AUTHORIZATION_PHASES.LOCAL);
    assert.deepStrictEqual(
      getAuthorizationSettlement(local, AUTHORIZATION_SETTLEMENTS.MANUAL_CANCEL),
      { ok: false, cancelled: true }
    );

    // La concesion vigente no se liquida por otros triggers.
    assert.strictEqual(getAuthorizationSettlement(granted, AUTHORIZATION_SETTLEMENTS.REJECTION), null);
    assert.strictEqual(getAuthorizationSettlement(granted, AUTHORIZATION_SETTLEMENTS.EXPIRED_DISMISSAL), null);
  });

  it('13. only a waiting request with an id is cancellable on the server', () => {
    const waiting = startWaiting();
    assert.strictEqual(isAuthorizationPending(waiting), true);

    assert.strictEqual(isAuthorizationPending(applyAuthorizationExpiry(waiting)), false);
    assert.strictEqual(isAuthorizationPending(applyAuthorizationResolution(waiting, { approved: false })), false);
    assert.strictEqual(isAuthorizationPending(applyAuthorizationResolution(waiting, { approved: true, token: 't' })), false);
    assert.strictEqual(isAuthorizationPending(createAuthorizationFlowState()), false);
    assert.strictEqual(
      isAuthorizationPending(startAuthorizationWait(createAuthorizationFlowState(), { requestId: null, expiresAt: EXPIRES_AT })),
      false
    );
    assert.strictEqual(isAuthorizationPending(null), false);
  });
});

describe('authorizationFlow status polling fallback (residual 3, 8.188)', () => {
  function createFakeTimers() {
    const scheduled = [];
    return {
      scheduled,
      setIntervalFn: (callback, intervalMs) => {
        const handle = { callback, intervalMs, cleared: false };
        scheduled.push(handle);
        return handle;
      },
      clearIntervalFn: (handle) => {
        handle.cleared = true;
      },
    };
  }

  it('14. recovers the status on each tick only while the hub socket is down', () => {
    const timers = createFakeTimers();
    let connected = false;
    let recoveries = 0;
    const poller = createAuthorizationStatusPoller({
      isHubConnected: () => connected,
      recover: () => { recoveries += 1; },
      setIntervalFn: timers.setIntervalFn,
      clearIntervalFn: timers.clearIntervalFn,
    });

    poller.start();
    assert.strictEqual(poller.isRunning(), true);
    assert.strictEqual(timers.scheduled.length, 1);
    assert.strictEqual(timers.scheduled[0].intervalMs, AUTHORIZATION_STATUS_POLL_INTERVAL_MS);

    timers.scheduled[0].callback();
    assert.strictEqual(recoveries, 1, 'sin socket vivo el estado se recupera por REST');

    connected = true;
    timers.scheduled[0].callback();
    assert.strictEqual(recoveries, 1, 'con el socket vivo manda el push de SignalR');
  });

  it('15. start is idempotent and stop clears the timer', () => {
    const timers = createFakeTimers();
    const poller = createAuthorizationStatusPoller({
      isHubConnected: () => false,
      recover: () => {},
      setIntervalFn: timers.setIntervalFn,
      clearIntervalFn: timers.clearIntervalFn,
    });

    poller.start();
    poller.start();
    assert.strictEqual(timers.scheduled.length, 1, 'la espera no acumula intervalos');

    poller.stop();
    assert.strictEqual(timers.scheduled[0].cleared, true);
    assert.strictEqual(poller.isRunning(), false);

    poller.stop();
    assert.strictEqual(timers.scheduled.length, 1, 'stop sin timer no crea ni limpia nada');
  });

  it('16. the poller is injectable and interval-bounded for the 60s wait window', () => {
    assert.strictEqual(AUTHORIZATION_STATUS_POLL_INTERVAL_MS, 1000);

    const timers = createFakeTimers();
    const poller = createAuthorizationStatusPoller({
      intervalMs: 500,
      isHubConnected: () => false,
      recover: () => {},
      setIntervalFn: timers.setIntervalFn,
      clearIntervalFn: timers.clearIntervalFn,
    });

    poller.start();
    assert.strictEqual(timers.scheduled[0].intervalMs, 500);
  });
});

// Frente 1 (rediseño bimonetario): el contexto de precio manual viaja al modal de espera y al
// supervisor. Los campos de comparación son opcionales; la moneda faltante se deriva de la tasa
// vigente con la misma precisión del flujo de precio manual (USD 4dp, Bs.S techo 2dp).
describe('manual price authorization context — bimonetary wiring', () => {
  const MANUAL_CONTEXT = {
    actionType: 'ManualPriceOverride',
    saleId: 445,
    productId: 5,
    productName: 'Café molido',
    quantity: 2,
    customUnitPriceUsd: 1.5,
    customUnitPriceLocal: 60,
    terminal: 'Caja-Web-01',
  };

  it('1. derives the missing local prices from USD × rate with the commercial 2-decimal ceiling', () => {
    const normalized = normalizeManualPriceAuthorizationContext({
      ...MANUAL_CONTEXT,
      basePriceUsd: 2,
      newPriceUsd: 1.5,
      exchangeRate: 40.005,
    });

    assert.strictEqual(normalized.basePriceLocal, 80.01);
    assert.strictEqual(normalized.newPriceLocal, 60.01);
    assert.strictEqual(normalized.exchangeRate, 40.005);
  });

  it('2. derives the missing USD prices from local ÷ rate with 4 decimals', () => {
    const normalized = normalizeManualPriceAuthorizationContext({
      ...MANUAL_CONTEXT,
      customUnitPriceUsd: null,
      customUnitPriceLocal: null,
      basePriceLocal: 79.99,
      newPriceLocal: 60.01,
      exchangeRate: 40,
    });

    assert.strictEqual(normalized.basePriceUsd, 1.9998);
    // 60.01 / 40 = 1.50025 exactly (decimal midpoint) -> AwayFromZero 4dp = 1.5003;
    // the old binary Math.round gave 1.5002 from 15002.499999999998.
    assert.strictEqual(normalized.newPriceUsd, 1.5003);
  });

  it('3. leaves invalid or missing prices as null, never NaN, undefined or a fake 0.00', () => {
    const normalized = normalizeManualPriceAuthorizationContext({
      ...MANUAL_CONTEXT,
      customUnitPriceUsd: undefined,
      customUnitPriceLocal: null,
      basePriceUsd: 'abc',
      basePriceLocal: 0,
      newPriceUsd: -2,
      newPriceLocal: Number.NaN,
      exchangeRate: 'n/a',
    });

    for (const key of ['basePriceUsd', 'basePriceLocal', 'newPriceUsd', 'newPriceLocal', 'exchangeRate']) {
      assert.strictEqual(normalized[key], null, `${key} must stay null`);
    }
    assert.strictEqual(normalized.customUnitPriceUsd, undefined, 'the legacy custom price is not rewritten');
    assert.strictEqual(normalized.customUnitPriceLocal, null);
  });

  it('4. falls back to customUnitPrice* for newPrice* and preserves the legacy fields', () => {
    const normalized = normalizeManualPriceAuthorizationContext({
      ...MANUAL_CONTEXT,
      exchangeRate: 40,
    });

    assert.strictEqual(normalized.newPriceUsd, 1.5);
    assert.strictEqual(normalized.newPriceLocal, 60);
    assert.strictEqual(normalized.customUnitPriceUsd, 1.5);
    assert.strictEqual(normalized.customUnitPriceLocal, 60);
    assert.strictEqual(normalized.basePriceUsd, null);
    assert.strictEqual(normalized.basePriceLocal, null);
  });

  it('5. merges the product data supplied by the modal (name, sku and base prices)', () => {
    const normalized = normalizeManualPriceAuthorizationContext(
      {
        actionType: 'ManualPriceOverride',
        saleId: 445,
        productId: 5,
        quantity: 2,
        customUnitPriceUsd: 1.5,
        customUnitPriceLocal: null,
        terminal: 'Caja-Web-01',
      },
      {
        product: { name: 'Café molido', sku: 'CAF-1' },
        basePriceUsd: 2,
        basePriceLocal: null,
        newPriceUsd: 1.5,
        newPriceLocal: null,
        exchangeRate: 40,
      },
    );

    assert.strictEqual(normalized.productName, 'Café molido');
    assert.strictEqual(normalized.sku, 'CAF-1');
    assert.strictEqual(normalized.basePriceUsd, 2);
    assert.strictEqual(normalized.basePriceLocal, 80);
    assert.strictEqual(normalized.newPriceUsd, 1.5);
    assert.strictEqual(normalized.newPriceLocal, 60);
  });

  it('6. leaves non-manual authorization contexts untouched', () => {
    const pettyCash = {
      actionType: 4,
      pettyCashSessionId: 42,
      pettyCashAmountBsS: 1825,
      pettyCashAmountUsd: 50,
      terminal: 'Caja-Web-01',
    };

    assert.strictEqual(normalizeManualPriceAuthorizationContext(pettyCash), pettyCash);
  });

  it('7. keeps the legacy seven-key hub payload even with the enriched context', () => {
    const normalized = normalizeManualPriceAuthorizationContext({
      ...MANUAL_CONTEXT,
      basePriceUsd: 2,
      exchangeRate: 40,
    });
    const payload = buildAuthorizationRequestPayload(normalized);

    assert.deepStrictEqual(
      Object.keys(payload).sort(),
      ['customUnitPriceLocal', 'customUnitPriceUsd', 'productId', 'productName', 'quantity', 'saleId', 'terminal'].sort(),
    );
    assert.strictEqual(payload.basePriceUsd, undefined);
    assert.strictEqual(payload.newPriceUsd, undefined);
  });

  it('8. derives the display prices directly without mutating the source context', () => {
    const context = { customUnitPriceUsd: 3, customUnitPriceLocal: null, exchangeRate: 10 };
    const prices = deriveManualPriceAuthorizationPrices(context);

    assert.strictEqual(prices.newPriceUsd, 3);
    assert.strictEqual(prices.newPriceLocal, 30);
    assert.strictEqual(context.newPriceLocal, undefined);
  });
});