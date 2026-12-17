import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
export const artifactsDir = join(repoRoot, 'artifacts', 'pilot-e2e');
export const statePath = join(artifactsDir, 'state.json');

export function ensureDir(path) {
  mkdirSync(path, { recursive: true });
  return path;
}

export function readDotEnv() {
  const envPath = join(repoRoot, '.env');
  const values = {};
  if (!existsSync(envPath)) return values;
  for (const rawLine of readFileSync(envPath, 'utf8').split(/\r?\n/)) {
    const line = rawLine.trim();
    if (!line || line.startsWith('#')) continue;
    const idx = line.indexOf('=');
    if (idx <= 0) continue;
    values[line.slice(0, idx).trim()] = line.slice(idx + 1).trim().replace(/^"|"$/g, '');
  }
  return values;
}

export function resolvePgBin() {
  if (process.env.PILOT_PG_BIN) return process.env.PILOT_PG_BIN;
  const base = 'C:\\Program Files\\PostgreSQL';
  for (const version of ['18', '17', '16']) {
    const candidate = join(base, version, 'bin');
    if (existsSync(join(candidate, 'psql.exe'))) return candidate;
  }
  return 'C:\\Program Files\\PostgreSQL\\18\\bin';
}

export function psql(sql, { db = process.env.PILOT_DB || 'commandcenter_pilot_e2e', tuplesOnly = true } = {}) {
  const env = { ...process.env };
  if (!env.PGPASSWORD) {
    const dotenv = readDotEnv();
    if (dotenv.DB_PASSWORD) env.PGPASSWORD = dotenv.DB_PASSWORD;
  }
  if (!env.PGPASSWORD && process.env.PILOT_DB_PASSWORD) env.PGPASSWORD = process.env.PILOT_DB_PASSWORD;
  const args = [
    '-U', process.env.PILOT_PG_USER || 'postgres',
    '-h', process.env.PILOT_PG_HOST || 'localhost',
    '-p', String(process.env.PILOT_PG_PORT || 5432),
    '-d', db,
    '-v', 'ON_ERROR_STOP=1',
    ...(tuplesOnly ? ['-t', '-A'] : []),
    '-c', sql,
  ];
  const result = spawnSync(join(resolvePgBin(), 'psql.exe'), args, {
    env,
    encoding: 'utf8',
    maxBuffer: 32 * 1024 * 1024,
  });
  if (result.status !== 0) {
    throw new Error(`psql failed (${result.status}) on db=${db}: ${result.stderr || result.stdout}`);
  }
  return (result.stdout || '').trim();
}

export function loadState() {
  if (!existsSync(statePath)) return {};
  return JSON.parse(readFileSync(statePath, 'utf8'));
}

export function saveState(patch) {
  ensureDir(artifactsDir);
  const current = loadState();
  const next = { ...current, ...patch };
  writeFileSync(statePath, JSON.stringify(next, null, 2), 'utf8');
  return next;
}

export const apiLog = [];

export async function apiRequest(apiBase, method, path, {
  token = null,
  body = undefined,
  idempotencyKey = null,
  headers = {},
  expect = [200, 201, 202, 204],
  allowStatuses = null,
  raw = false,
  log = true,
} = {}) {
  const url = `${apiBase.replace(/\/$/, '')}${path.startsWith('/') ? path : `/${path}`}`;
  const finalHeaders = {
    'X-Client-Version': '1.0.0',
    'X-Client-Platform': 'Desktop',
    Accept: 'application/json',
    ...headers,
  };
  if (body !== undefined) finalHeaders['Content-Type'] = 'application/json';
  if (token) finalHeaders.Authorization = `Bearer ${token}`;
  if (idempotencyKey) finalHeaders['Idempotency-Key'] = idempotencyKey;

  const started = Date.now();
  const response = await fetch(url, {
    method,
    headers: finalHeaders,
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const durationMs = Date.now() - started;
  const contentType = response.headers.get('content-type') || '';
  const buffer = raw ? Buffer.from(await response.arrayBuffer()) : null;
  const text = raw ? null : await response.text();
  let parsed = null;
  if (!raw && text) {
    try { parsed = JSON.parse(text); } catch { parsed = text; }
  }
  const entry = {
    at: new Date().toISOString(),
    method,
    path,
    status: response.status,
    durationMs,
    ...(log ? { requestBody: redact(body), responsePreview: redact(parsed ?? text) } : {}),
  };
  apiLog.push(entry);

  const accepted = allowStatuses ?? expect;
  if (!accepted.includes(response.status)) {
    const detail = raw ? `<${buffer?.length ?? 0} bytes>` : (text || '').slice(0, 900);
    throw new Error(`${method} ${path} -> HTTP ${response.status} (expected ${accepted.join('/')}): ${detail}`);
  }

  return { status: response.status, data: parsed, text, bytes: buffer, contentType, headers: response.headers };
}

function redact(value) {
  if (value === null || value === undefined) return value;
  if (Array.isArray(value)) return value.map(redact);
  if (typeof value === 'object') {
    const clone = {};
    for (const [k, v] of Object.entries(value)) {
      if (/password|token|secret/i.test(k)) clone[k] = '***';
      else clone[k] = redact(v);
    }
    return clone;
  }
  if (typeof value === 'string') {
    return value.length > 400 ? `${value.slice(0, 400)}...` : value;
  }
  return value;
}

export function extractLoginToken(data) {
  if (!data || typeof data !== 'object') return null;
  return data.token || data.Token || null;
}

export function delay(ms) {
  return new Promise((resolveFn) => setTimeout(resolveFn, ms));
}
