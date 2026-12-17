import { defineConfig } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const webDir = fileURLToPath(new URL('.', import.meta.url));
const artifactsWeb = resolve(webDir, '..', 'artifacts', 'pilot-e2e', 'web');

function resolveLanHost() {
  if (process.env.PILOT_LAN_IP) return process.env.PILOT_LAN_IP;
  try {
    const state = JSON.parse(readFileSync(resolve(webDir, '..', 'artifacts', 'pilot-e2e', 'state.json'), 'utf8'));
    return new URL(state.apiBase).hostname;
  } catch {
    return '192.168.1.36';
  }
}
const defaultWebUrl = `http://${resolveLanHost()}:5173`;

export default defineConfig({
  testDir: './e2e',
  testMatch: /pilot-counter-script\.spec\.js/,
  globalSetup: './e2e/pilot.global-setup.js',
  timeout: 240_000,
  expect: { timeout: 15_000 },
  fullyParallel: false,
  workers: 1,
  retries: 0,
  reporter: [
    ['list'],
    ['json', { outputFile: resolve(artifactsWeb, 'playwright-report.json') }],
    ['html', { open: 'never', outputFolder: resolve(artifactsWeb, 'playwright-html') }],
  ],
  outputDir: resolve(artifactsWeb, 'test-results'),
  use: {
    baseURL: process.env.PILOT_WEB_URL || defaultWebUrl,
    trace: 'on',
    screenshot: 'on',
    video: 'on',
    viewport: { width: 390, height: 844 },
    deviceScaleFactor: 2,
    isMobile: true,
    hasTouch: true,
    ignoreHTTPSErrors: true,
    actionTimeout: 20_000,
    navigationTimeout: 30_000,
  },
});
