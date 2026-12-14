import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  VERIFY_DAY_OPTIONS,
  dayOfWeekLabel,
  operationTypeLabel,
  statusLabel,
} from './backupLabels';

describe('backup labels', () => {
  it('maps the backup status enum to Spanish, mirroring the WPF BackupDisplayFormatter', () => {
    assert.strictEqual(statusLabel('Succeeded'), 'Completada');
    assert.strictEqual(statusLabel('Failed'), 'No completada');
    assert.strictEqual(statusLabel('Running'), 'En curso');
    assert.strictEqual(statusLabel('Whatever'), 'Desconocido');
    assert.strictEqual(statusLabel(null), 'Desconocido');
  });

  it('maps the operation types to Spanish', () => {
    assert.strictEqual(operationTypeLabel('ScheduledBackup'), 'Automática');
    assert.strictEqual(operationTypeLabel('CatchUpBackup'), 'Automática (al iniciar)');
    assert.strictEqual(operationTypeLabel('ManualBackup'), 'Manual');
    assert.strictEqual(operationTypeLabel('WeeklyRestoreVerify'), 'Verificación semanal');
    assert.strictEqual(operationTypeLabel('ManualRestoreVerify'), 'Verificación manual');
    assert.strictEqual(operationTypeLabel('Nope'), 'Otra operación');
  });

  it('exposes the verify days with Spanish labels but English API values', () => {
    assert.deepStrictEqual(
      VERIFY_DAY_OPTIONS.map((day) => day.value),
      ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday']
    );
    assert.strictEqual(dayOfWeekLabel('Sunday'), 'Domingo');
    assert.strictEqual(dayOfWeekLabel('Wednesday'), 'Miércoles');
    assert.strictEqual(dayOfWeekLabel('Saturday'), 'Sábado');
    assert.strictEqual(dayOfWeekLabel(''), '—');
  });
});
