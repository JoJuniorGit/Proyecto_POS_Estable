import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  EMPTY_SHIFT_OPERATIONAL_LOCKS,
  SHIFT_LOCK_MESSAGES,
  SHIFT_OPERATIONAL_LOCKS_EVENT,
  mergeShiftOperationalLocksEvent,
  resolveShiftOperationalLockFlags,
  subscribeToShiftOperationalLocks,
} from './useShiftOperationalLocks.js';

describe('useShiftOperationalLocks helpers [S9/S11]', () => {
  it('1. exposes the exact operational lock messages', () => {
    assert.strictEqual(
      SHIFT_LOCK_MESSAGES.cashLocked,
      'Las operaciones en efectivo están bloqueadas en este turno desde la sección de Cierre.'
    );
    assert.strictEqual(
      SHIFT_LOCK_MESSAGES.salesLocked,
      'Las ventas están cerradas temporalmente en este turno desde la sección de Cierre.'
    );
    assert.strictEqual(SHIFT_LOCK_MESSAGES.unlockReasonRequired, 'Debe indicar un motivo para desbloquear manualmente antes del cierre.');
    assert.strictEqual(SHIFT_LOCK_MESSAGES.unlockAdminOnly, 'Solo un Administrador puede desbloquear antes del cierre');
    assert.match(SHIFT_LOCK_MESSAGES.autoUnlockHelp, /Cierre Diario/);
  });

  it('2. derives independent capability flags for unlocked, cash-locked, sales-locked and both', () => {
    const unlocked = resolveShiftOperationalLockFlags(EMPTY_SHIFT_OPERATIONAL_LOCKS);
    assert.strictEqual(unlocked.isSalesLocked, false);
    assert.strictEqual(unlocked.isCashOperationsLocked, false);
    assert.strictEqual(unlocked.canAcceptElectronicPayments, true);
    assert.strictEqual(unlocked.canAcceptCashPayments, true);

    const cashOnly = resolveShiftOperationalLockFlags({ sessionId: 4, isCashOperationsLocked: true, isSalesLocked: false });
    assert.strictEqual(cashOnly.cashLockedMessage, SHIFT_LOCK_MESSAGES.cashLocked);
    assert.strictEqual(cashOnly.salesLockedMessage, null);
    assert.strictEqual(cashOnly.canAcceptElectronicPayments, true);
    assert.strictEqual(cashOnly.canAcceptCashPayments, false);

    const salesOnly = resolveShiftOperationalLockFlags({ sessionId: 4, isSalesLocked: true });
    assert.strictEqual(salesOnly.canAcceptElectronicPayments, false);
    assert.strictEqual(salesOnly.canAcceptCashPayments, false);
    assert.strictEqual(salesOnly.salesLockedMessage, SHIFT_LOCK_MESSAGES.salesLocked);

    const both = resolveShiftOperationalLockFlags({ sessionId: 4, isSalesLocked: true, isCashOperationsLocked: true });
    assert.strictEqual(both.canAcceptElectronicPayments, false);
    assert.strictEqual(both.canAcceptCashPayments, false);
  });

  it('3. merges the lightweight SignalR detail preserving metadata until the refresh arrives', () => {
    const previous = {
      sessionId: 9,
      isCashOperationsLocked: false,
      cashLockedByName: 'Admin',
      isSalesLocked: false,
      salesLockedByName: null,
    };
    const merged = mergeShiftOperationalLocksEvent(previous, {
      sessionId: 9,
      isCashOperationsLocked: true,
      isSalesLocked: true,
    });
    assert.strictEqual(merged.sessionId, 9);
    assert.strictEqual(merged.isCashOperationsLocked, true);
    assert.strictEqual(merged.isSalesLocked, true);
    assert.strictEqual(merged.cashLockedByName, 'Admin');
  });

  it('4. subscribes to the window event and removes the same listener on cleanup', () => {
    const listeners = [];
    const removed = [];
    const target = {
      addEventListener: (name, handler) => listeners.push({ name, handler }),
      removeEventListener: (name, handler) => removed.push({ name, handler }),
    };
    const received = [];
    const unsubscribe = subscribeToShiftOperationalLocks((detail) => received.push(detail), target);

    assert.strictEqual(listeners.length, 1);
    assert.strictEqual(listeners[0].name, SHIFT_OPERATIONAL_LOCKS_EVENT);
    assert.strictEqual(SHIFT_OPERATIONAL_LOCKS_EVENT, 'onShiftOperationalLocksChanged');

    listeners[0].handler({ detail: { sessionId: 5, isCashOperationsLocked: true, isSalesLocked: false } });
    assert.deepStrictEqual(received, [{ sessionId: 5, isCashOperationsLocked: true, isSalesLocked: false }]);

    unsubscribe();
    assert.strictEqual(removed.length, 1);
    assert.strictEqual(removed[0].name, SHIFT_OPERATIONAL_LOCKS_EVENT);
    assert.strictEqual(removed[0].handler, listeners[0].handler);

    unsubscribe();
    assert.strictEqual(removed.length, 1, 'cleanup must be idempotent');
  });
});
