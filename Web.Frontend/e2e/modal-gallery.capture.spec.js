import { test, expect } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { MODAL_GALLERY_ITEMS } from '../src/dev/modalGalleryCatalog.js';

/**
 * Captura la galería dev de modales web. Se salta en la suite E2E normal:
 *   $env:CAPTURE_WEB_MODALS='1'
 *   npx playwright test e2e/modal-gallery.capture.spec.js
 */

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '..', '..');
const outputDir = process.env.MODAL_GALLERY_OUTPUT
  ? path.resolve(process.env.MODAL_GALLERY_OUTPUT)
  : path.join(repoRoot, 'artifacts', 'web-modales');

test.use({
  viewport: { width: 1440, height: 900 },
  deviceScaleFactor: 1.25,
});

test.skip(!process.env.CAPTURE_WEB_MODALS, 'Solo se ejecuta con CAPTURE_WEB_MODALS=1.');

test('captura todos los modales web', async ({ page }) => {
  test.setTimeout(10 * 60 * 1000);
  if (process.env.MODAL_GALLERY_KEEP !== '1') {
    fs.rmSync(outputDir, { recursive: true, force: true });
  }
  fs.mkdirSync(outputDir, { recursive: true });

  const filter = (process.env.MODAL_GALLERY_FILTER || '').trim().toLowerCase();
  const items = filter
    ? MODAL_GALLERY_ITEMS.filter((item) => item.slug.includes(filter))
    : MODAL_GALLERY_ITEMS;

  const captured = [];
  const failed = [];

  for (let index = 0; index < items.length; index += 1) {
    const item = items[index];
    const catalogIndex = MODAL_GALLERY_ITEMS.findIndex((entry) => entry.slug === item.slug);
    const prefix = String(catalogIndex + 1).padStart(2, '0');
    const file = `${prefix}-${item.slug}.png`;
    const target = path.join(outputDir, file);

    try {
      await page.goto(`/modal-gallery.html?modal=${encodeURIComponent(item.slug)}`, {
        waitUntil: 'domcontentloaded',
      });

      let modal = page.locator(
        '.modal-container, .modal-content, .success-modal, .srm-container, .an-panel'
      ).first();
      if ((await modal.count()) === 0) {
        modal = page.locator('[role="dialog"]').first();
      }

      await expect(modal).toBeVisible({ timeout: 12000 });
      await modal.evaluate((element) => {
        element.scrollTop = 0;
        element.style.maxHeight = 'none';
        element.style.height = 'auto';
        element.style.overflow = 'visible';
        for (const node of element.querySelectorAll('.modal-body, .cxc-pay-body')) {
          node.scrollTop = 0;
          node.style.maxHeight = 'none';
          node.style.height = 'auto';
          node.style.overflow = 'visible';
          for (const child of node.children) child.style.flexShrink = '0';
        }
      });
      await page.waitForTimeout(500);
      await modal.screenshot({ path: target, animations: 'disabled' });
      captured.push({ file, title: item.title });
      console.log(`OK   ${item.slug}`);
    } catch (error) {
      failed.push({ slug: item.slug, message: error.message });
      console.log(`FAIL ${item.slug}: ${error.message}`);
    }
  }

  const lines = [
    '# Modales web — React POS',
    '',
    'Capturas de la galería dev (`/modal-gallery.html?modal=<slug>`) con datos de ejemplo y API mockeada.',
    '',
    '| # | Archivo | Modal |',
    '| --- | --- | --- |',
  ];
  captured.forEach((entry, index) => {
    lines.push(`| ${index + 1} | \`${entry.file}\` | ${entry.title} |`);
  });

  if (failed.length > 0) {
    lines.push('', '## No capturados', '');
    for (const failure of failed) {
      lines.push(`- \`${failure.slug}\`: ${failure.message}`);
    }
  }

  fs.writeFileSync(path.join(outputDir, 'README.md'), `${lines.join('\n')}\n`, 'utf8');
  expect(failed, `Modales no capturados:\n${failed.map((f) => `${f.slug}: ${f.message}`).join('\n')}`).toEqual([]);
});
