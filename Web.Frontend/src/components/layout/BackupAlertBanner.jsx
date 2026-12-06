import { useEffect, useState } from 'react';
import { AlertTriangle } from 'lucide-react';
import { useAuth } from '../../context/AuthContext';
import { normalizeRole } from '../../navigation/roleViews';
import { backupsApi, buildBackupAlertSummary } from '../../services/backupsApi';
import '../settings/BackupsSection.css';

export default function BackupAlertBanner({ onNavigate }) {
  const { user, isAuthenticated } = useAuth();
  const isAdmin = isAuthenticated && normalizeRole(user?.role) === 'Admin';
  const [summary, setSummary] = useState({ hasAlerts: false, severity: 'ok', message: '' });

  useEffect(() => {
    if (!isAdmin) {
      setSummary({ hasAlerts: false, severity: 'ok', message: '' });
      return undefined;
    }

    const controller = new AbortController();
    backupsApi
      .getOverview({ page: 1, pageSize: 1 }, controller.signal)
      .then((data) => setSummary(buildBackupAlertSummary(data)))
      .catch(() => {
        // Silencioso: no interrumpir el shell si el endpoint falla temporalmente.
      });

    return () => controller.abort();
  }, [isAdmin]);

  if (!isAdmin || !summary.hasAlerts) {
    return null;
  }

  const handleGoToBackups = () => {
    try {
      sessionStorage.setItem('pos_settings_section', 'system');
    } catch {
      // ignore
    }
    onNavigate?.('settings');
  };

  return (
    <div
      role="status"
      className={`backup-alert-banner ${summary.severity === 'error' ? 'backup-alert-banner--error' : ''}`}
      data-testid="admin-backup-alert-banner"
    >
      <div className="backup-alert-banner__copy">
        <AlertTriangle size={16} aria-hidden="true" />
        <span className="backup-alert-banner__text">{summary.message}</span>
      </div>
      <button type="button" className="backup-alert-banner__btn" onClick={handleGoToBackups}>
        Ir a Respaldos
      </button>
    </div>
  );
}
