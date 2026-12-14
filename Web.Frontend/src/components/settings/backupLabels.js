// Presentation boundary for the backup enums: the API keeps English values, the UI speaks Spanish.
// Mirrors Desktop.Client.Core/Formatting/BackupDisplayFormatter so both clients read the same.

const STATUS_LABELS = {
  Succeeded: 'Completada',
  Failed: 'No completada',
  Running: 'En curso',
};

const OPERATION_TYPE_LABELS = {
  ScheduledBackup: 'Automática',
  CatchUpBackup: 'Automática (al iniciar)',
  ManualBackup: 'Manual',
  WeeklyRestoreVerify: 'Verificación semanal',
  ManualRestoreVerify: 'Verificación manual',
};

const DAY_LABELS = {
  Sunday: 'Domingo',
  Monday: 'Lunes',
  Tuesday: 'Martes',
  Wednesday: 'Miércoles',
  Thursday: 'Jueves',
  Friday: 'Viernes',
  Saturday: 'Sábado',
};

export const VERIFY_DAY_OPTIONS = Object.freeze(
  Object.entries(DAY_LABELS).map(([value, label]) => ({ value, label }))
);

export function statusLabel(status) {
  return STATUS_LABELS[String(status ?? '').trim()] ?? 'Desconocido';
}

export function operationTypeLabel(operationType) {
  return OPERATION_TYPE_LABELS[String(operationType ?? '').trim()] ?? 'Otra operación';
}

export function dayOfWeekLabel(dayOfWeek) {
  return DAY_LABELS[String(dayOfWeek ?? '').trim()] ?? '—';
}
