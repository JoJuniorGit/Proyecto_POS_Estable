import test from 'node:test';
import assert from 'node:assert/strict';
import { api, apiFetch } from './api.js';
import {
  backupsApi,
  buildBackupAlertSummary,
  extractBackupErrorMessage,
  extractBackupLogFromError,
  formatBackupBytes,
} from './backupsApi.js';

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

test('apiFetch with retryOn503: false and noRetry: true does not auto-retry 503 or transient TypeError', async () => {
  const originalFetch = globalThis.fetch;
  let fetchCalls = 0;

  try {
    globalThis.fetch = async () => {
      fetchCalls += 1;
      return {
        ok: false,
        status: 503,
        statusText: 'Service Unavailable',
        headers: { get: () => 'application/json' },
        text: async () => JSON.stringify({ detail: 'Respaldo fallido' }),
      };
    };

    await assert.rejects(
      () => apiFetch('/api/admin/backups/run', {
        method: 'POST',
        headers: { 'Idempotency-Key': 'backup-1' },
        retryOn503: false,
        noRetry: true,
      }),
      (err) => err.status === 503 && err.message === 'Respaldo fallido'
    );
    assert.equal(fetchCalls, 1);

    fetchCalls = 0;
    await assert.rejects(
      () => apiFetch('/api/admin/backups', { method: 'GET', retryOn503: false }),
      (err) => err.status === 503
    );
    assert.equal(fetchCalls, 1);

    fetchCalls = 0;
    globalThis.fetch = async () => {
      fetchCalls += 1;
      throw new TypeError('Network dropped');
    };
    await assert.rejects(
      () => apiFetch('/api/admin/backups/run', {
        method: 'POST',
        headers: { 'Idempotency-Key': 'backup-2' },
        noRetry: true,
      }),
      (err) => err.isNetworkError === true
    );
    assert.equal(fetchCalls, 1);
  } finally {
    globalThis.fetch = originalFetch;
  }
});

test('backupsApi.runManualBackup and verifyLatestBackup handle 503 with backupLog once without retry', async () => {
  const originalFetch = globalThis.fetch;
  const seenCalls = [];

  try {
    globalThis.fetch = async (url, init) => {
      seenCalls.push({ url, method: init?.method });
      const isVerify = String(url).endsWith('/verify-latest');
      const payload = isVerify
        ? {
            status: 503,
            detail: 'Detalle genérico verify',
            backupLog: { id: 8, status: 'Failed', errorSummary: 'pg_restore devolvió código 1' },
          }
        : {
            status: 503,
            detail: 'Detalle genérico run',
            backupLog: { id: 7, status: 'Failed', errorSummary: 'pg_dump sin espacio en disco' },
          };
      return {
        ok: false,
        status: 503,
        statusText: 'Service Unavailable',
        headers: { get: () => 'application/json' },
        text: async () => JSON.stringify(payload),
      };
    };

    await assert.rejects(
      () => backupsApi.runManualBackup(),
      (err) => {
        assert.equal(err.status, 503);
        assert.equal(err.message, 'pg_dump sin espacio en disco');
        assert.equal(err.backupLog?.id, 7);
        assert.equal(extractBackupLogFromError(err)?.errorSummary, 'pg_dump sin espacio en disco');
        return true;
      }
    );

    await assert.rejects(
      () => backupsApi.verifyLatestBackup(),
      (err) => {
        assert.equal(err.status, 503);
        assert.equal(err.message, 'pg_restore devolvió código 1');
        assert.equal(err.backupLog?.id, 8);
        return true;
      }
    );

    assert.equal(seenCalls.length, 2);
  } finally {
    globalThis.fetch = originalFetch;
  }
});

test('extractBackupErrorMessage handles PascalCase backupLog and fallback cleanly', () => {
  const pascalErr = { body: { BackupLog: { ErrorSummary: 'Fallo desde PascalCase' } } };
  assert.equal(extractBackupErrorMessage(pascalErr, 'Fallback'), 'Fallo desde PascalCase');
  assert.equal(extractBackupErrorMessage({ body: {} }, 'Fallback limpio'), 'Fallback limpio');
});
