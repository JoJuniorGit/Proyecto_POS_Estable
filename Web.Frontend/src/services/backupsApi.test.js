import test from 'node:test';
import assert from 'node:assert/strict';
import { api } from './api.js';
import { backupsApi, buildBackupAlertSummary, formatBackupBytes } from './backupsApi.js';

test('buildBackupAlertSummary returns ok when alerts list is empty', () => {
  const res = buildBackupAlertSummary({ isHealthy: true, alerts: [] });
  assert.equal(res.hasAlerts, false);
  assert.equal(res.severity, 'ok');
  assert.equal(res.message, '');
});

test('buildBackupAlertSummary flags error severity when BackupOverdue is present', () => {
  const res = buildBackupAlertSummary({
    isHealthy: false,
    alerts: [
      { code: 'BackupOverdue', severity: 'Error', message: 'Sin respaldo en 50h' },
      { code: 'RestoreVerifyOverdue', severity: 'Warning', message: 'Sin verificación en 12 días' },
    ],
  });
  assert.equal(res.hasAlerts, true);
  assert.equal(res.severity, 'error');
  assert.match(res.message, /50h/);
  assert.match(res.message, /12 días/);
});

test('formatBackupBytes formats human readable sizes', () => {
  assert.equal(formatBackupBytes(0), '0 B');
  assert.equal(formatBackupBytes(512), '512 B');
  assert.equal(formatBackupBytes(2048), '2.0 KB');
  assert.equal(formatBackupBytes(5 * 1024 * 1024), '5.0 MB');
});

test('backupsApi calls expected admin endpoints', async () => {
  const calls = [];
  const origGet = api.get;
  const origPut = api.put;
  const origPost = api.post;
  const origGetBlob = api.getBlob;

  api.get = async (url) => { calls.push(['GET', url]); return { alerts: [] }; };
  api.put = async (url, body) => { calls.push(['PUT', url, body]); return body; };
  api.post = async (url) => { calls.push(['POST', url]); return { status: 'Succeeded' }; };
  api.getBlob = async (url) => { calls.push(['BLOB', url]); return new Blob(['ok']); };

  try {
    await backupsApi.getOverview({ page: 2, pageSize: 10, includeDiskFallback: true });
    await backupsApi.updateSettings({ retentionDays: 90 });
    await backupsApi.runManualBackup();
    await backupsApi.verifyLatestBackup();
    await backupsApi.downloadBackupBlob(42);

    assert.deepEqual(calls[0], ['GET', '/api/admin/backups?page=2&pageSize=10&includeDiskFallback=true']);
    assert.deepEqual(calls[1], ['PUT', '/api/admin/backups/settings', { retentionDays: 90 }]);
    assert.deepEqual(calls[2], ['POST', '/api/admin/backups/run']);
    assert.deepEqual(calls[3], ['POST', '/api/admin/backups/verify-latest']);
    assert.deepEqual(calls[4], ['BLOB', '/api/admin/backups/42/download']);
  } finally {
    api.get = origGet;
    api.put = origPut;
    api.post = origPost;
    api.getBlob = origGetBlob;
  }
});
