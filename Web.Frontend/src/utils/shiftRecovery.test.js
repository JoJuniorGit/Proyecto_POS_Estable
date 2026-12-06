import { describe, it } from 'node:test';
import assert from 'node:assert';
import { isRecoveredShiftReport, shouldRecoverClosedShift } from './shiftRecovery.js';

const NOW = new Date(2026, 11, 5, 15, 0, 0);
const USER = { id: 4, name: 'Admin Test', cedula: 'V-12345678' };

describe('shouldRecoverClosedShift decision table (13A / S13)', () => {
  it('1. Recovers on an explicit duplicate-close message even when it arrives as 400', () => {
    assert.strictEqual(shouldRecoverClosedShift('El turno ya fue cerrado', 400), true);
    assert.strictEqual(shouldRecoverClosedShift('TURNO CERRADO', undefined), true);
    assert.strictEqual(shouldRecoverClosedShift('El cierre ya fue registrado', 400), true);
  });

  it('2. NEVER recovers on a generic 400 validation error', () => {
    assert.strictEqual(shouldRecoverClosedShift('Solicitud inválida', 400), false);
    assert.strictEqual(shouldRecoverClosedShift('El desglose contiene métodos de pago duplicados.', 400), false);
    assert.strictEqual(shouldRecoverClosedShift('', 400), false);
  });

  it('3. Recovers on HTTP 409 conflict or an explicit duplicate-close code', () => {
    assert.strictEqual(shouldRecoverClosedShift('', 409), true);
    assert.strictEqual(shouldRecoverClosedShift('', 400, 'shift_already_closed'), true);
  });

  it('4. Does not recover for other statuses or messages', () => {
    assert.strictEqual(shouldRecoverClosedShift('Error interno', 500), false);
    assert.strictEqual(shouldRecoverClosedShift('No autorizado', 401), false);
    assert.strictEqual(shouldRecoverClosedShift('Error 503: Service Unavailable', 503), false);
  });
});

describe('isRecoveredShiftReport — validates current date, user and baseline', () => {
  it('5. accepts a report closed today for the logged-in user with a newer shift id', () => {
    const report = {
      shiftId: 12,
      closedAt: new Date(2026, 11, 5, 14, 55),
      cashierName: 'Admin Test',
      cashierCedula: 'V-12345678',
    };
    assert.strictEqual(isRecoveredShiftReport(report, { user: USER, now: NOW, baselineShiftId: 11 }), true);
  });

  it('6. rejects a Z from an old shift/date', () => {
    const old = {
      shiftId: 12,
      closedAt: new Date(2026, 11, 4, 22, 0),
      cashierName: 'Admin Test',
      cashierCedula: 'V-12345678',
    };
    assert.strictEqual(isRecoveredShiftReport(old, { user: USER, now: NOW, baselineShiftId: 11 }), false);
  });

  it('7. rejects a report that belongs to another user', () => {
    const other = {
      shiftId: 12,
      closedAt: new Date(2026, 11, 5, 14, 55),
      cashierName: 'Otra Cajera',
      cashierCedula: 'V-99999999',
    };
    assert.strictEqual(isRecoveredShiftReport(other, { user: USER, now: NOW, baselineShiftId: 11 }), false);
  });

  it('8. rejects a report that is not newer than the screen baseline', () => {
    const same = {
      shiftId: 11,
      closedAt: new Date(2026, 11, 5, 14, 55),
      cashierName: 'Admin Test',
      cashierCedula: 'V-12345678',
    };
    assert.strictEqual(isRecoveredShiftReport(same, { user: USER, now: NOW, baselineShiftId: 11 }), false);
  });

  it('9. fails closed on missing report, id, date or user', () => {
    assert.strictEqual(isRecoveredShiftReport(null, { user: USER, now: NOW }), false);
    assert.strictEqual(isRecoveredShiftReport({ closedAt: NOW.toISOString() }, { user: USER, now: NOW }), false);
    assert.strictEqual(isRecoveredShiftReport({ shiftId: 1 }, { user: USER, now: NOW }), false);
    assert.strictEqual(isRecoveredShiftReport({ shiftId: 1, closedAt: NOW.toISOString() }, {}), false);
  });
});
