import { api } from './api.js';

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
    return api.post('/api/admin/backups/run', null);
  },

  verifyLatestBackup() {
    return api.post('/api/admin/backups/verify-latest', null);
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
