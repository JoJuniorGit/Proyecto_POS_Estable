/**
 * 13A.3 / S13: recuperación del Reporte Z SOLO ante un cierre duplicado inequívoco.
 * Un 400 genérico de validación nunca debe disparar la recuperación (podría mostrar el Z de
 * un turno viejo). Acepta 409 o un mensaje/código que afirme que el cierre ya existe.
 */
const DUPLICATE_CLOSE_PATTERN = /\b(turno|cierre|caja)\b[^.]{0,80}\b(ya\s+)?(cerrad|registrad|existe)/i;
const DUPLICATE_CLOSE_CODES = new Set([
  'shift_already_closed',
  'shift-closed',
  'duplicate_close',
  'duplicate-close',
  'SHIFT_ALREADY_CLOSED',
]);

export function shouldRecoverClosedShift(message, status, code = null) {
  if (Number(status) === 409) return true;
  if (typeof code === 'string' && DUPLICATE_CLOSE_CODES.has(code)) return true;
  if (typeof message !== 'string') return false;
  return DUPLICATE_CLOSE_PATTERN.test(message);
}

function sameLocalDate(value, reference) {
  const date = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(date.getTime())) return false;
  return date.getFullYear() === reference.getFullYear()
    && date.getMonth() === reference.getMonth()
    && date.getDate() === reference.getDate();
}

function normalizeIdentity(value) {
  return typeof value === 'string' || typeof value === 'number'
    ? String(value).trim().toLowerCase()
    : '';
}

function reportBelongsToUser(report, user) {
  if (!report || !user) return false;
  const candidates = [user.name, user.cedula, user.id]
    .map(normalizeIdentity)
    .filter(Boolean);
  if (candidates.length === 0) return false;

  const reportFields = [report.cashierName, report.cashierCedula]
    .map(normalizeIdentity)
    .filter(Boolean);

  return reportFields.some((field) => candidates.some((candidate) => (
    field === candidate
    || (candidate.length >= 4 && field.includes(candidate))
    || (field.length >= 4 && candidate.includes(field))
  )));
}

/**
 * Valida que el reporte obtenido de GET /api/shifts/current/report corresponda al cierre de
 * HOY, al usuario en sesión y (si se conoce) a un cierre más nuevo que el baseline de la
 * pantalla. Falla cerrado ante cualquier dato faltante o inconsistente.
 */
export function isRecoveredShiftReport(report, { user = null, now = new Date(), baselineShiftId = null } = {}) {
  if (!report || typeof report !== 'object') return false;

  const shiftId = Number(report.shiftId ?? report.id);
  if (!Number.isInteger(shiftId) || shiftId <= 0) return false;

  if (!sameLocalDate(report.closedAt ?? report.createdAt, now)) return false;
  if (!reportBelongsToUser(report, user)) return false;

  const baseline = Number(baselineShiftId);
  if (Number.isInteger(baseline) && baseline > 0 && shiftId <= baseline) return false;

  return true;
}
