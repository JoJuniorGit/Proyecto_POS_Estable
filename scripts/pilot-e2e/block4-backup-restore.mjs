// Block 4.2: trigger the official manual backup through the real admin API, verify the dump file,
// restore it with pg_restore into an isolated database and compare exact row counts for the
// required tables against the source E2E database.
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import {
  apiRequest,
  artifactsDir,
  ensureDir,
  extractLoginToken,
  loadState,
  psql,
  readDotEnv,
  repoRoot,
  resolvePgBin,
} from './lib.mjs';

const state = loadState();
const apiBase = state.apiBase;
const sourceDb = state.db || 'commandcenter_pilot_e2e';
const restoreDb = 'commandcenter_pilot_restore_check';
const backupDir = ensureDir(process.env.PILOT_BACKUP_DIR || join(artifactsDir, 'backup'));
const TABLES = ['Sales', 'SalePayments', 'SalesReturns', 'CashTransactions', 'Products'];

function log(message) {
  console.log(`[block4-backup] ${message}`);
}

function pgEnv() {
  const env = { ...process.env };
  if (!env.PGPASSWORD) {
    const dotenv = readDotEnv();
    if (dotenv.DB_PASSWORD) env.PGPASSWORD = dotenv.DB_PASSWORD;
  }
  return env;
}

function sha256File(path) {
  return createHash('sha256').update(readFileSync(path)).digest('hex');
}

function tableCounts(db) {
  const selects = TABLES.map((t) => `SELECT '${t}=' || COUNT(*) FROM "${t}"`).join(' UNION ALL ');
  const raw = psql(selects, { db });
  const counts = {};
  for (const line of raw.split(/\r?\n/)) {
    const idx = line.indexOf('=');
    if (idx > 0) counts[line.slice(0, idx)] = Number(line.slice(idx + 1));
  }
  return counts;
}

async function main() {
  const login = await apiRequest(apiBase, 'POST', '/api/auth/login', {
    body: { Cedula: state.adminLogin.cedula, Password: state.adminLogin.password },
  });
  const token = extractLoginToken(login.data);
  if (!token) throw new Error('Admin login token missing');

  const overview = await apiRequest(apiBase, 'GET', '/api/admin/backups', { token });
  log(`backup directory configured: ${overview.data?.backupDirectory}`);

  const run = await apiRequest(apiBase, 'POST', '/api/admin/backups/run', {
    token,
    body: undefined,
  });
  const backup = run.data || {};
  log(`backup status=${backup.status} fileName=${backup.fileName} bytes=${backup.fileSizeBytes} sha256=${backup.sha256Hash}`);

  const filePath = join(backupDir, backup.fileName || '');
  const fileExists = Boolean(backup.fileName) && existsSync(filePath);
  const fileSize = fileExists ? statSync(filePath).size : 0;
  const actualHash = fileExists ? sha256File(filePath) : null;
  const hashMatches = Boolean(actualHash && backup.sha256Hash && actualHash.toLowerCase() === String(backup.sha256Hash).toLowerCase());
  log(`dump exists=${fileExists} size=${fileSize} hashMatches=${hashMatches}`);

  // Real pg_restore into isolated restore-check DB.
  const pgBin = resolvePgBin();
  const pgRestore = join(pgBin, 'pg_restore.exe');
  const env = pgEnv();
  psql(`DROP DATABASE IF EXISTS "${restoreDb}" WITH (FORCE);`, { db: 'postgres' });
  psql(`CREATE DATABASE "${restoreDb}";`, { db: 'postgres' });
  const restoreArgs = [
    '-U', process.env.PILOT_PG_USER || 'postgres',
    '-h', process.env.PILOT_PG_HOST || 'localhost',
    '-p', String(process.env.PILOT_PG_PORT || 5432),
    '-d', restoreDb,
    '--no-owner',
    '--no-privileges',
    '--exit-on-error',
    filePath,
  ];
  const restoreRun = spawnSync(pgRestore, restoreArgs, { env, encoding: 'utf8', timeout: 180000 });
  log(`pg_restore exit=${restoreRun.status} stderr=${(restoreRun.stderr || '').trim().slice(0, 300)}`);

  const sourceCounts = tableCounts(sourceDb);
  const restoredCounts = tableCounts(restoreDb);
  const comparison = TABLES.map((table) => ({
    table,
    source: sourceCounts[table] ?? null,
    restored: restoredCounts[table] ?? null,
    match: sourceCounts[table] === restoredCounts[table] && sourceCounts[table] !== undefined,
  }));
  const countsMatch = comparison.every((row) => row.match);
  const restoreOk = restoreRun.status === 0 && countsMatch;

  const summary = {
    generatedAt: new Date().toISOString(),
    passed: Boolean(backup.status === 'Succeeded' && fileExists && fileSize > 0 && hashMatches && restoreOk),
    backupApi: {
      endpoint: '/api/admin/backups/run',
      httpStatus: run.status,
      backupLog: backup,
    },
    backupDirectory: backupDir,
    dumpFile: { path: filePath, exists: fileExists, sizeBytes: fileSize, sha256: actualHash, sha256MatchesApi: hashMatches },
    restore: {
      database: restoreDb,
      command: `${pgRestore} ${restoreArgs.join(' ')}`,
      exitCode: restoreRun.status,
      stderrTail: (restoreRun.stderr || '').trim().split(/\r?\n/).slice(-8),
      succeeded: restoreRun.status === 0,
    },
    rowCounts: { sourceDb, restoreDb, tables: comparison, countsMatch },
    teardown: 'Orchestrator drops commandcenter_pilot_restore_check and commandcenter_pilot_e2e at final teardown.',
    manualHardwareNotes: [
      'Real server/router UPS behavior and static IP/DHCP reservation are physical infrastructure checks: MANUAL_HARDWARE.',
    ],
  };
  writeFileSync(join(artifactsDir, 'block4-backup-restore.json'), JSON.stringify(summary, null, 2), 'utf8');
  log(`summary passed=${summary.passed} countsMatch=${countsMatch}`);
  return summary.passed ? 0 : 1;
}

main().then((code) => process.exit(code)).catch((err) => {
  console.error(`[block4-backup] FAILED: ${err.stack || err}`);
  process.exit(1);
});
