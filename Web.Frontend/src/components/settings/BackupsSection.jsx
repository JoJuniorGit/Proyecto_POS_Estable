import { useCallback, useEffect, useState } from 'react';
import { AlertTriangle, Database, Download, Loader2, Play, ShieldCheck } from 'lucide-react';
import { sanitizeIntegerInput } from '../../utils/inputSanitizers';
import {
  backupsApi,
  buildBackupAlertSummary,
  extractBackupErrorMessage,
  formatBackupBytes,
} from '../../services/backupsApi';
import './BackupsSection.css';
import {
  VERIFY_DAY_OPTIONS,
  operationTypeLabel,
  statusLabel,
} from './backupLabels';

const INTERVAL_OPTIONS = [6, 12, 24];

const DEFAULT_FORM = {
  enabled: true,
  directory: 'C:\\ProgramData\\CommandCenterPOS\\Backups',
  intervalHours: 24,
  preferredLocalTime: '23:30',
  retentionDays: 90,
  weeklyVerifyDayOfWeek: 'Sunday',
  weeklyVerifyLocalTime: '03:00',
};

const TIME_VALUE_PATTERN = /^([01]\d|2[0-3]):[0-5]\d$/;

export function isBackupScheduleValid(form) {
  if (!form) return false;
  const retention = Number(form.retentionDays);
  return String(form.directory || '').trim().length > 0
    && INTERVAL_OPTIONS.includes(Number(form.intervalHours))
    && TIME_VALUE_PATTERN.test(String(form.preferredLocalTime || ''))
    && Number.isInteger(retention)
    && retention >= 7
    && retention <= 3650
    && VERIFY_DAY_OPTIONS.some((day) => day.value === form.weeklyVerifyDayOfWeek)
    && TIME_VALUE_PATTERN.test(String(form.weeklyVerifyLocalTime || ''));
}

export function hasBackupFormChanges(form, savedForm) {
  if (!form || !savedForm) return false;
  return Object.keys(DEFAULT_FORM).some(
    (key) => String(form[key]) !== String(savedForm[key]),
  );
}

export function hasBackupToVerify(overview) {
  if (!overview) return false;
  if (overview.lastSuccessfulBackupUtc) return true;
  const history = Array.isArray(overview.history) ? overview.history : [];
  return history.some((row) => Boolean(row?.canDownload));
}

function formatDate(utcStr) {
  if (!utcStr) return '—';
  const d = new Date(utcStr);
  if (Number.isNaN(d.getTime())) return '—';
  return d.toLocaleString('es-VE', { dateStyle: 'short', timeStyle: 'short' });
}

export default function BackupsSection({ isAdmin }) {
  const [overview, setOverview] = useState(null);
  const [form, setForm] = useState(DEFAULT_FORM);
  const [savedForm, setSavedForm] = useState(DEFAULT_FORM);
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState('');
  const [error, setError] = useState('');

  const loadOverview = useCallback(async (signal, { suppressError = false } = {}) => {
    if (!isAdmin) return;
    try {
      const data = await backupsApi.getOverview({ page: 1, pageSize: 12 }, signal);
      setOverview(data);
      const nextForm = {
        enabled: Boolean(data.enabled),
        directory: data.backupDirectory || '',
        intervalHours: Number(data.intervalHours || 24),
        preferredLocalTime: data.preferredLocalTime || '23:30',
        retentionDays: Number(data.retentionDays || 90),
        weeklyVerifyDayOfWeek: data.weeklyVerifyDayOfWeek || 'Sunday',
        weeklyVerifyLocalTime: data.weeklyVerifyLocalTime || '03:00',
      };
      setForm(nextForm);
      setSavedForm(nextForm);
    } catch (err) {
      if (err?.name !== 'AbortError' && !suppressError) {
        setError(err?.message || 'No se pudo cargar el estado de respaldos.');
      }
    }
  }, [isAdmin]);

  useEffect(() => {
    const controller = new AbortController();
    loadOverview(controller.signal);
    return () => controller.abort();
  }, [loadOverview]);

  if (!isAdmin) return null;

  const handleSave = async (e) => {
    e.preventDefault();
    if (!isBackupScheduleValid(form) || !hasBackupFormChanges(form, savedForm)) return;
    setBusy(true);
    setError('');
    setFeedback('');
    try {
      await backupsApi.updateSettings(form);
      await loadOverview();
      setFeedback('Configuración de respaldos guardada.');
    } catch (err) {
      setError(err?.message || 'No se pudo guardar la configuración.');
    } finally {
      setBusy(false);
    }
  };

  const handleRunBackup = async () => {
    setBusy(true);
    setError('');
    setFeedback('');
    try {
      const res = await backupsApi.runManualBackup();
      await loadOverview();
      if (res?.status === 'Succeeded') {
        setFeedback(`Respaldo completado: ${res.fileName}`);
      } else {
        setError(res?.errorSummary || 'El respaldo manual falló.');
      }
    } catch (err) {
      setError(extractBackupErrorMessage(err, 'No se pudo ejecutar el respaldo.'));
      await loadOverview(undefined, { suppressError: true });
    } finally {
      setBusy(false);
    }
  };

  const handleVerify = async () => {
    if (!hasBackupToVerify(overview)) return;
    setBusy(true);
    setError('');
    setFeedback('');
    try {
      const res = await backupsApi.verifyLatestBackup();
      await loadOverview();
      if (res?.status === 'Succeeded') {
        setFeedback(`Restauración verificada (${res.verifiedMigrationId || 'OK'}).`);
      } else {
        setError(res?.errorSummary || 'La prueba de restauración falló.');
      }
    } catch (err) {
      setError(extractBackupErrorMessage(err, 'No se pudo ejecutar la verificación.'));
      await loadOverview(undefined, { suppressError: true });
    } finally {
      setBusy(false);
    }
  };

  const handleDownload = async (row) => {
    if (!row?.canDownload) return;
    setBusy(true);
    setError('');
    try {
      const blob = await backupsApi.downloadBackupBlob(row.id);
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = row.fileName || `backup_${row.id}.dump`;
      document.body.appendChild(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
    } catch (err) {
      setError(err?.message || 'No se pudo descargar el archivo.');
    } finally {
      setBusy(false);
    }
  };

  const history = Array.isArray(overview?.history) ? overview.history : [];
  const alertSummary = buildBackupAlertSummary(overview);
  const canSave = !busy && isBackupScheduleValid(form) && hasBackupFormChanges(form, savedForm);
  const canVerify = !busy && hasBackupToVerify(overview);

  return (
    <div className="set-card backup-section" data-testid="settings-backups-section">
      <div className="backup-header">
        <div className="set-critical-main">
          <span className="set-card-icon" aria-hidden="true">
            <Database size={18} />
          </span>
          <div>
            <h3 className="set-card-title">Respaldos de Base de Datos</h3>
            <p className="set-card-subtitle">
              Respaldo programado con prueba semanal automatizada de restauración.
            </p>
          </div>
        </div>
        <div className="backup-actions">
          <button type="button" className="ent-btn ent-btn-primary" onClick={handleRunBackup} disabled={busy}>
            {busy ? <Loader2 size={14} className="animate-spin" /> : <Play size={14} />}
            <span>Respaldar ahora</span>
          </button>
          <button
            type="button"
            className="ent-btn ent-btn-secondary"
            onClick={handleVerify}
            disabled={!canVerify}
            title={hasBackupToVerify(overview)
              ? 'Verifica la restauración del último respaldo disponible'
              : 'No hay respaldos disponibles para probar la restauración'}
          >
            <ShieldCheck size={14} />
            <span>Probar restauración</span>
          </button>
        </div>
      </div>

      {alertSummary.hasAlerts && (
        <div
          role="status"
          className={`backup-alert-banner ${alertSummary.severity === 'error' ? 'backup-alert-banner--error' : ''}`}
          data-testid="settings-backup-alert-banner"
        >
          <div className="backup-alert-banner__copy">
            <AlertTriangle size={16} aria-hidden="true" />
            <span className="backup-alert-banner__text">{alertSummary.message}</span>
          </div>
        </div>
      )}

      <div className="backup-metrics">
        <div className="backup-metric">
          <span className="backup-metric__label">Último Respaldo</span>
          <span className="backup-metric__value">{formatDate(overview?.lastSuccessfulBackupUtc)}</span>
        </div>
        <div className="backup-metric">
          <span className="backup-metric__label">Última Verificación</span>
          <span className="backup-metric__value">{formatDate(overview?.lastSuccessfulRestoreVerifyUtc)}</span>
        </div>
        <div className="backup-metric">
          <span className="backup-metric__label">Próxima Ejecución</span>
          <span className="backup-metric__value">
            {overview?.enabled ? formatDate(overview?.nextScheduledBackupUtc) : 'Desactivado'}
          </span>
        </div>
        <div className="backup-metric">
          <span className="backup-metric__label">Almacenamiento ({overview?.retentionDays ?? 90} días)</span>
          <span className="backup-metric__value">
            {overview?.totalFiles ?? 0} archivos · {formatBackupBytes(overview?.totalBytes)}
          </span>
        </div>
      </div>

      <form className="backup-form" onSubmit={handleSave}>
        <div className="backup-field">
          <label htmlFor="backup-dir">Carpeta de Respaldos</label>
          <input
            id="backup-dir"
            type="text"
            value={form.directory}
            placeholder="C:\ProgramData\CommandCenterPOS\Backups"
            onChange={(e) => setForm((f) => ({ ...f, directory: e.target.value }))}
            required
          />
        </div>
        <div className="backup-field">
          <label htmlFor="backup-interval">Cada (h)</label>
          <select
            id="backup-interval"
            className="ent-select"
            value={form.intervalHours}
            onChange={(e) => setForm((f) => ({ ...f, intervalHours: Number(e.target.value) }))}
          >
            {INTERVAL_OPTIONS.map((h) => (
              <option key={h} value={h}>{h}h</option>
            ))}
          </select>
        </div>
        <div className="backup-field">
          <label htmlFor="backup-time">Hora (VET)</label>
          <input
            id="backup-time"
            type="time"
            value={form.preferredLocalTime}
            onChange={(e) => setForm((f) => ({ ...f, preferredLocalTime: e.target.value }))}
            required
          />
        </div>
        <div className="backup-field">
          <label htmlFor="backup-day">Día Verificación</label>
          <select
            id="backup-day"
            className="ent-select"
            value={form.weeklyVerifyDayOfWeek}
            onChange={(e) => setForm((f) => ({ ...f, weeklyVerifyDayOfWeek: e.target.value }))}
          >
            {VERIFY_DAY_OPTIONS.map((day) => (
              <option key={day.value} value={day.value}>{day.label}</option>
            ))}
          </select>
        </div>
        <div className="backup-field">
          <label htmlFor="backup-ret">Retención (d)</label>
          <input
            id="backup-ret"
            type="text"
            inputMode="numeric"
            maxLength={4}
            value={form.retentionDays}
            onChange={(e) => {
              const cleaned = sanitizeIntegerInput(e.target.value, { maxLength: 4 });
              setForm((f) => ({ ...f, retentionDays: cleaned === '' ? '' : Number(cleaned) }));
            }}
            onPaste={(e) => {
              e.preventDefault();
              const cleaned = sanitizeIntegerInput(e.clipboardData?.getData('text') ?? '', { maxLength: 4 });
              setForm((f) => ({ ...f, retentionDays: cleaned === '' ? '' : Number(cleaned) }));
            }}
            required
          />
        </div>
        <button type="submit" className="ent-btn ent-btn-primary" disabled={!canSave}>
          Guardar
        </button>
      </form>

      {feedback && <p className="backup-feedback" role="status">{feedback}</p>}
      {error && <p className="backup-error" role="alert">{error}</p>}

      <div className="backup-table-wrap">
        <table className="backup-table">
          <thead>
            <tr>
              <th>Fecha</th>
              <th>Tipo</th>
              <th>Estado</th>
              <th>Tamaño</th>
              <th>Duración</th>
              <th>Verificación / Error</th>
              <th>Acción</th>
            </tr>
          </thead>
          <tbody>
            {history.length === 0 ? (
              <tr>
                <td colSpan={7}>Sin ejecuciones registradas.</td>
              </tr>
            ) : (
              history.map((row) => {
                const pillClass =
                  row.status === 'Succeeded'
                    ? 'backup-pill backup-pill--ok'
                    : row.status === 'Failed'
                      ? 'backup-pill backup-pill--err'
                      : 'backup-pill backup-pill--run';
                return (
                  <tr key={`${row.id}-${row.startedAtUtc}`}>
                    <td>{formatDate(row.startedAtUtc)}</td>
                    <td>{operationTypeLabel(row.operationType)}</td>
                    <td><span className={pillClass}>{statusLabel(row.status)}</span></td>
                    <td>{row.fileSizeBytes ? formatBackupBytes(row.fileSizeBytes) : '—'}</td>
                    <td>{row.durationMs != null ? `${row.durationMs} ms` : '—'}</td>
                    <td>{row.errorSummary || row.verifiedMigrationId || row.fileName || '—'}</td>
                    <td>
                      <button
                        type="button"
                        className="backup-dl-btn"
                        disabled={!row.canDownload || busy}
                        onClick={() => handleDownload(row)}
                      >
                        <Download size={13} />
                        <span>Descargar</span>
                      </button>
                    </td>
                  </tr>
                );
              })
            )}
          </tbody>
        </table>
      </div>
    </div>
  );
}
