import { chromium } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { resolve } from 'node:path';

// Warms the Vite dev server module transform cache and the browser HTTP/DNS path to the LAN
// host, so the measured initial load in block 2.1 reflects serving time rather than one-time
// cold compilation on the dev server.
export default async function globalSetup(config) {
  let fallback = 'http://127.0.0.1:5173';
  try {
    const webDir = fileURLToPath(new URL('.', import.meta.url));
    const state = JSON.parse(readFileSync(resolve(webDir, '..', '..', 'artifacts', 'pilot-e2e', 'state.json'), 'utf8'));
    fallback = `http://${new URL(state.apiBase).hostname}:5173`;
  } catch { /* ignore */ }
  const baseURL = process.env.PILOT_WEB_URL || config.projects?.[0]?.use?.baseURL || fallback;
  const browser = await chromium.launch();
  try {
    const context = await browser.newContext({ ignoreHTTPSErrors: true });
    const page = await context.newPage();
    for (const suffix of ['/', '/src/main.jsx', '/src/pages/LoginPage.jsx']) {
      await page.goto(`${baseURL.replace(/\/$/, '')}${suffix}`, { waitUntil: 'domcontentloaded', timeout: 60_000 }).catch(() => {});
    }
    await page.waitForTimeout(500);
    await context.close();
  } finally {
    await browser.close();
  }
}
