import { api } from './api.js';

export function extractBackupLogFromError(error) {
  return error?.backupLog ?? error?.body?.backupLog ?? error?.body?.BackupLog ?? null;
}

export function extractBackupErrorMessage(error, fallback = 'No se pudo completar la operación de respaldo.') {
  const backupLog = extractBackupLogFromError(error);
  const candidates = [
    backupLog?.errorSummary,
    backupLog?.ErrorSummary,
    error?.body?.detail,
    error?.body?.Detail,
    error?.body?.message,
    error?.body?.Message,
    error?.body?.title,
    error?.body?.Title,
    error?.message,
  ];
  const match = candidates.find((candidate) => typeof candidate === 'string' && candidate.trim().length > 0);
  return match ? match.trim() : fallback;
}

async function executeBackupCommand(endpoint, fallbackMessage) {
  try {
    return await api.post(endpoint, null, { retryOn503: false, noRetry: true });
  } catch (err) {
    const backupLog = extractBackupLogFromError(err);
    const message = extractBackupErrorMessage(err, fallbackMessage);
    if (err && typeof err === 'object') {
      if (backupLog && !err.backupLog) {
        err.backupLog = backupLog;
      }
      if (message && err.message !== message) {
        err.message = message;
      }
    }
    throw err;
  }
}

export const backupsApi = {
  getOverview({ page = 1, pageSize = 15, includeDiskFallback = false } = {}, signal) {
    const params = new URLSearchParams({
      page: String(page),
      pageSize: String(pageSize),
      includeDiskFallback: String(Boolean(includeDiskFallback)),
    });
    return api.get(`/api/admin/backups?${params.toString()}`, signal);
  },

  updateSettings(payload) {
    return api.put('/api/admin/backups/settings', payload);
  },

  runManualBackup() {
    return executeBackupCommand('/api/admin/backups/run', 'No se pudo ejecutar el respaldo manual.');
  },

  verifyLatestBackup() {
    return executeBackupCommand('/api/admin/backups/verify-latest', 'No se pudo verificar la restauración.');
  },

  downloadBackupBlob(id) {
    return api.getBlob(`/api/admin/backups/${encodeURIComponent(String(id))}/download`);
  },
};

export function buildBackupAlertSummary(overview) {
  const alerts = Array.isArray(overview?.alerts) ? overview.alerts : [];
  if (alerts.length === 0) {
    return { hasAlerts: false, severity: 'ok', message: '', alerts: [] };
  }

  const hasError = alerts.some((a) => String(a?.severity || '').toLowerCase() === 'error');
  const message = alerts.map((a) => a?.message).filter(Boolean).join(' · ');
  return {
    hasAlerts: true,
    severity: hasError ? 'error' : 'warning',
    message,
    alerts,
  };
}

export function formatBackupBytes(bytes) {
  const num = Number(bytes || 0);
  if (!Number.isFinite(num) || num <= 0) return '0 B';
  if (num < 1024) return `${num} B`;
  if (num < 1024 * 1024) return `${(num / 1024).toFixed(1)} KB`;
  if (num < 1024 * 1024 * 1024) return `${(num / (1024 * 1024)).toFixed(1)} MB`;
  return `${(num / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}
