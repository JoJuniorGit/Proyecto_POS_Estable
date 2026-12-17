import { readFileSync, writeFileSync, mkdirSync, existsSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

export const repoRoot = join(dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
export const artifactsDir = join(repoRoot, 'artifacts', 'pilot-e2e');
export const webArtifactsDir = join(artifactsDir, 'web');

export function ensureWebDir() {
  mkdirSync(webArtifactsDir, { recursive: true });
  return webArtifactsDir;
}

export function loadState() {
  return JSON.parse(readFileSync(join(artifactsDir, 'state.json'), 'utf8'));
}

export function writeWebEvidence(name, payload) {
  ensureWebDir();
  const target = join(webArtifactsDir, name);
  writeFileSync(target, JSON.stringify(payload, null, 2), 'utf8');
  return target;
}

export function appendWebStep(step) {
  ensureWebDir();
  const target = join(webArtifactsDir, 'web-steps.jsonl');
  const line = JSON.stringify({ at: new Date().toISOString(), ...step });
  writeFileSync(target, `${line}\n`, { flag: 'a' });
}

export function parseEsNumber(text) {
  if (text === null || text === undefined) return null;
  const raw = String(text);
  const match = raw.match(/-?\d[\d.,]*/);
  if (!match) return null;
  let digits = match[0];
  const lastDot = digits.lastIndexOf('.');
  const lastComma = digits.lastIndexOf(',');
  if (lastDot >= 0 && lastComma >= 0) {
    if (lastComma > lastDot) {
      digits = digits.replace(/\./g, '').replace(',', '.');
    } else {
      digits = digits.replace(/,/g, '');
    }
  } else if (lastComma >= 0) {
    digits = digits.replace(/\./g, '').replace(',', '.');
  } else if (lastDot >= 0) {
    const decimals = digits.length - lastDot - 1;
    if (decimals === 3 && /^\d{1,3}(\.\d{3})+$/.test(digits)) {
      digits = digits.replace(/\./g, '');
    }
  }
  const value = Number(digits);
  return Number.isFinite(value) ? value : null;
}

export function near(actual, expected, tolerance = 0.02) {
  return actual !== null && Math.abs(actual - expected) <= tolerance;
}

export function existingFile(path) {
  return existsSync(path);
}
