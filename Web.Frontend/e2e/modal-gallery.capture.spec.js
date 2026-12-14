import { test, expect } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { MODAL_GALLERY_ITEMS } from '../src/dev/modalGalleryCatalog.js';
import { THEME_STORAGE_KEY, THEME_VALUES } from '../src/utils/crossTabStateSync.js';

/**
 * Captura la galería dev de modales web. Se salta en la suite E2E normal:
 *   $env:CAPTURE_WEB_MODALS='1'
 *   $env:MODAL_GALLERY_THEMES='light,dark'
 *   npx playwright test e2e/modal-gallery.capture.spec.js
 */

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '..', '..');
const outputDir = process.env.MODAL_GALLERY_OUTPUT
  ? path.resolve(process.env.MODAL_GALLERY_OUTPUT)
  : path.join(repoRoot, 'artifacts', 'web-modales');

const requestedThemes = (process.env.MODAL_GALLERY_THEMES || 'light,dark')
  .split(',')
  .map((value) => value.trim().toLowerCase())
  .filter((value) => THEME_VALUES.includes(value));
const themes = requestedThemes.length > 0 ? requestedThemes : ['dark'];

function parseRgb(value) {
  const match = String(value).match(/rgba?\(([\d.]+),\s*([\d.]+),\s*([\d.]+)/);
  return match ? [Number(match[1]), Number(match[2]), Number(match[3])] : null;
}

function luminance(rgb) {
  const [r, g, b] = rgb.map((channel) => {
    const c = channel / 255;
    return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrastRatio(foreground, background) {
  const l1 = luminance(foreground);
  const l2 = luminance(background);
  const [hi, lo] = l1 > l2 ? [l1, l2] : [l2, l1];
  return (hi + 0.05) / (lo + 0.05);
}

test.use({
  viewport: { width: 1440, height: 900 },
  deviceScaleFactor: 1.25,
});

test.skip(!process.env.CAPTURE_WEB_MODALS, 'Solo se ejecuta con CAPTURE_WEB_MODALS=1.');

test('captura todos los modales web en ambos temas', async ({ page }) => {
  test.setTimeout(10 * 60 * 1000);
  if (process.env.MODAL_GALLERY_KEEP !== '1') {
    fs.rmSync(outputDir, { recursive: true, force: true });
  }
  fs.mkdirSync(outputDir, { recursive: true });

  const filters = (process.env.MODAL_GALLERY_FILTER || '')
    .split(',')
    .map((value) => value.trim().toLowerCase())
    .filter(Boolean);
  const items = filters.length > 0
    ? MODAL_GALLERY_ITEMS.filter((item) => filters.some((value) => item.slug.includes(value)))
    : MODAL_GALLERY_ITEMS;

  const captured = [];
  const failed = [];

  for (const theme of themes) {
    const themeDir = path.join(outputDir, theme);
    fs.mkdirSync(themeDir, { recursive: true });
    await page.addInitScript(([key, value]) => {
      localStorage.setItem(key, value);
    }, [THEME_STORAGE_KEY, theme]);

    for (let index = 0; index < items.length; index += 1) {
      const item = items[index];
      const catalogIndex = MODAL_GALLERY_ITEMS.findIndex((entry) => entry.slug === item.slug);
      const prefix = String(catalogIndex + 1).padStart(2, '0');
      const file = `${prefix}-${item.slug}.png`;
      const target = path.join(themeDir, file);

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

        const activeElement = await page.evaluate(() => {
          const element = document.activeElement;
          return {
            tag: element?.tagName || '',
            id: element?.id || '',
            className: typeof element?.className === 'string' ? element.className : '',
            role: element?.getAttribute?.('role') || '',
          };
        });
        console.log(`FOCUS ${theme} ${item.slug} ${JSON.stringify(activeElement)}`);

        const cta = modal.locator('.modal-footer button[type="submit"], .mp-footer button[type="submit"]').last();
        if ((await cta.count()) > 0) {
          const colors = await cta.evaluate((element) => {
            const style = getComputedStyle(element);
            return {
              color: style.color,
              backgroundColor: style.backgroundColor,
              disabled: element.disabled,
              fontSize: style.fontSize,
            };
          });
          const foreground = parseRgb(colors.color);
          const background = parseRgb(colors.backgroundColor);
          const ratio = foreground && background ? contrastRatio(foreground, background) : null;
          console.log(
            `CTA ${theme} ${item.slug} bg=${colors.backgroundColor} fg=${colors.color} `
            + `ratio=${ratio ? ratio.toFixed(2) : 'n/a'} disabled=${colors.disabled} size=${colors.fontSize}`
          );
        }

        await modal.screenshot({ path: target, animations: 'disabled' });
        captured.push({ file: `${theme}/${file}`, title: item.title, theme });
        console.log(`OK   ${theme} ${item.slug}`);
      } catch (error) {
        failed.push({ slug: `${theme}/${item.slug}`, message: error.message });
        console.log(`FAIL ${theme} ${item.slug}: ${error.message}`);
      }
    }
  }

  const lines = [
    '# Modales web — React POS',
    '',
    'Capturas de la galería dev (`/modal-gallery.html?modal=<slug>`) con datos de ejemplo y API mockeada.',
    '',
    '| # | Archivo | Modal | Tema |',
    '| --- | --- | --- | --- |',
  ];
  captured.forEach((entry, index) => {
    lines.push(`| ${index + 1} | \`${entry.file}\` | ${entry.title} | ${entry.theme} |`);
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
