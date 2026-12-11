import { test, expect } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { THEME_STORAGE_KEY } from '../src/utils/crossTabStateSync';

/**
 * Captura todas las secciones y subsecciones del cliente web (React POS).
 * Corre la app real contra los fixtures dev de la galería (/?mock-api=1).
 *
 *   $env:CAPTURE_WEB_VIEWS='1'
 *   npx playwright test e2e/views.capture.spec.js --project=chromium
 *
 * Variables:
 *   VIEWS_OUTPUT  carpeta de salida (default artifacts/vistas-web)
 *   VIEWS_FILTER  filtra slugs por substring separados por coma
 *   VIEWS_THEME   tema a capturar: light (default) o dark
 *   VIEWS_KEEP=1  no limpia la carpeta de salida
 */

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '..', '..');
const outputDir = process.env.VIEWS_OUTPUT
  ? path.resolve(process.env.VIEWS_OUTPUT)
  : path.join(repoRoot, 'artifacts', 'vistas-web');
const captureTheme = (process.env.VIEWS_THEME || 'light').toLowerCase() === 'dark' ? 'dark' : 'light';

/**
 * Una entrada por superficie visible. `tab` selecciona la subsección ARIA antes de capturar.
 * El orden define el prefijo numérico del archivo.
 */
const TARGETS = [
  { slug: 'pos', title: 'Punto de Venta', hash: 'pos' },
  { slug: 'pedidos-guardados', title: 'Pedidos Guardados', hash: 'pending' },
  { slug: 'retiros-pendientes', title: 'Retiros Pendientes', hash: 'pickups' },
  { slug: 'cuentas-por-cobrar-pendientes', title: 'Cuentas por Cobrar — Deudas Pendientes', hash: 'credit', tab: /^Deudas Pendientes/ },
  { slug: 'cuentas-por-cobrar-pagadas', title: 'Cuentas por Cobrar — Deudas Pagadas', hash: 'credit', tab: /^Deudas Pagadas/ },
  { slug: 'cuentas-por-cobrar-anticipos', title: 'Cuentas por Cobrar — Anticipos / Saldo', hash: 'credit', tab: /^Anticipos/ },
  { slug: 'catalogo', title: 'Catálogo', hash: 'catalog' },
  { slug: 'conteo-fisico', title: 'Conteo Físico', hash: 'stock-count' },
  { slug: 'historial-ventas', title: 'Historial de Ventas', hash: 'history' },
  { slug: 'caja', title: 'Caja — Movimientos', hash: 'register', button: /^Movimientos de caja/ },
  { slug: 'caja-chica', title: 'Caja — Caja Chica', hash: 'register', button: /^Caja chica/ },
  { slug: 'cierre-diario', title: 'Cierre Diario', hash: 'closing' },
  { slug: 'rentabilidad', title: 'Rentabilidad', hash: 'profitability' },
  { slug: 'salud-inventario-productos', title: 'Salud de Inventario — Productos', hash: 'inventory-health', tab: /^Productos/ },
  { slug: 'salud-inventario-categorias', title: 'Salud de Inventario — Categorías', hash: 'inventory-health', tab: /^Categorias/ },
  { slug: 'configuracion-moneda', title: 'Configuración — Moneda, Tasas y Formato', hash: 'settings', tab: /Moneda, Tasas y Formato/ },
  { slug: 'configuracion-pagos', title: 'Configuración — Métodos de Pago y Caja', hash: 'settings', tab: /Métodos de Pago y Caja/ },
  { slug: 'configuracion-inventario', title: 'Configuración — Inventario y Reglas de Venta', hash: 'settings', tab: /Inventario y Reglas de Venta/ },
  { slug: 'configuracion-red', title: 'Configuración — Conectividad y Red Local', hash: 'settings', tab: /Conectividad y Red Local/ },
  { slug: 'configuracion-sistema', title: 'Configuración — Sistema y Mantenimiento', hash: 'settings', tab: /Sistema y Mantenimiento/ },
  { slug: 'tasa-cambio', title: 'Tasa de Cambio', hash: 'exchange' },
];

test.use({
  viewport: { width: 1440, height: 900 },
  deviceScaleFactor: 1.25,
});

test.skip(!process.env.CAPTURE_WEB_VIEWS, 'Solo se ejecuta con CAPTURE_WEB_VIEWS=1.');

const debug = (...args) => {
  if (process.env.VIEWS_DEBUG === '1') console.log('DBG ', ...args);
};

function selectedTargets() {
  const filters = (process.env.VIEWS_FILTER || '')
    .split(',')
    .map((value) => value.trim().toLowerCase())
    .filter(Boolean);
  return filters.length > 0
    ? TARGETS.filter((target) => filters.some((value) => target.slug.includes(value)))
    : TARGETS;
}

async function login(page) {
  debug('goto login');
  await page.goto('/?mock-api=1', { waitUntil: 'domcontentloaded' });
  debug('login page loaded');

  const username = page.locator('input[placeholder^="Usuario"]');
  if (await username.isVisible({ timeout: 5000 }).catch(() => false)) {
    debug('login form visible');
    await page.screenshot({
      path: path.join(outputDir, '00-login.png'),
      animations: 'disabled',
    });
    await username.fill('admin');
    await page.locator('input[placeholder^="Contraseña"], input[type="password"]').first().fill('Admin123*');
    await page.locator('button.login-btn').first().click();
    debug('login submitted');
  }

  await expect(page.locator('.pos-page')).toBeVisible({ timeout: 15000 });
  debug('POS ready');
}

async function navigate(page, hash) {
  const current = await page.evaluate(() => window.location.hash.replace('#', ''));
  if (current !== hash) {
    await page.evaluate((next) => {
      window.location.hash = next;
    }, hash);
  }

  const ready = await expect(page.locator('.app-content'))
    .toBeVisible({ timeout: 8000 })
    .then(() => true)
    .catch(() => false);
  if (ready) {
    await page.waitForTimeout(300);
    return;
  }

  // A view crashed the React tree (ErrorBoundary replaces the shell). Reload restores the
  // session from sessionStorage and lets the next target run.
  await page.goto(`/?mock-api=1#${hash}`, { waitUntil: 'domcontentloaded' });
  await expect(page.locator('.app-content')).toBeVisible({ timeout: 15000 });
  await page.waitForTimeout(400);
}

/** Cierra diálogos transitorios que el arranque del POS puede abrir (guarda de carrito, recuperación). */
async function dismissTransientDialogs(page) {
  for (const name of ['Continuar en POS', /Descartar/i]) {
    const button = page.getByRole('button', { name }).first();
    if (await button.isVisible({ timeout: 250 }).catch(() => false)) {
      await button.click().catch(() => {});
      await page.waitForTimeout(250);
    }
  }
}

/**
 * Expande scrollers internos (tablas con scroll propio) para que fullPage no recorte filas.
 * Solo toca contenedores altos con overflow real; el layout de la página se conserva.
 */
async function expandScrollContainers(page) {
  await page.evaluate(() => {
    for (const element of document.querySelectorAll('*')) {
      const style = getComputedStyle(element);
      if (!/(auto|scroll)/.test(style.overflowY)) continue;
      if (element.clientHeight < 240) continue;
      if (element.scrollHeight <= element.clientHeight + 4) continue;
      element.style.overflowY = 'visible';
      element.style.maxHeight = 'none';
      element.style.height = 'auto';
    }
    window.dispatchEvent(new Event('resize'));
  });
}

test('captura todas las secciones web', async ({ page }) => {
  test.setTimeout(15 * 60 * 1000);
  if (process.env.VIEWS_KEEP !== '1') {
    fs.rmSync(outputDir, { recursive: true, force: true });
  }
  fs.mkdirSync(outputDir, { recursive: true });

  await page.addInitScript(([key, value]) => {
    localStorage.setItem(key, value);
  }, [THEME_STORAGE_KEY, captureTheme]);

  const consoleErrors = [];
  // El mock dev no expone hubs SignalR; el fallo de negociación es esperado y no afecta la vista.
  const benignErrors = [
    /Failed to complete negotiation with the server/i,
    /Failed to start the connection/i,
  ];
  page.on('pageerror', (error) => consoleErrors.push(error.message));
  page.on('console', (message) => {
    if (message.type() !== 'error') return;
    const text = message.text();
    if (!benignErrors.some((pattern) => pattern.test(text))) consoleErrors.push(text);
  });

  await login(page);

  const captured = [];
  const failed = [];
  const targets = selectedTargets();

  for (let index = 0; index < targets.length; index += 1) {
    const target = targets[index];
    const prefix = String(index + 1).padStart(2, '0');
    const file = `${prefix}-${target.slug}.png`;
    const previousErrors = consoleErrors.length;

    try {
      debug(target.slug, 'navigate');
      await navigate(page, target.hash);
      if (target.tab) {
        debug(target.slug, 'click tab');
        await page.getByRole('tab', { name: target.tab }).first().click({ timeout: 10000 });
        await page.waitForTimeout(600);
      }
      if (target.button) {
        debug(target.slug, 'click button');
        await page.getByRole('button', { name: target.button }).first().click({ timeout: 10000 });
        await page.waitForTimeout(800);
      }

      debug(target.slug, 'wait fonts');
      await page.evaluate(() => document.fonts.ready);
      await page.waitForTimeout(500);
      debug(target.slug, 'dismiss dialogs');
      await dismissTransientDialogs(page);
      debug(target.slug, 'expand scroll');
      await expandScrollContainers(page);
      await page.waitForTimeout(250);
      debug(target.slug, 'screenshot');
      await page.screenshot({
        path: path.join(outputDir, file),
        fullPage: true,
        animations: 'disabled',
      });
      debug(target.slug, 'screenshot done');

      captured.push({ file, title: target.title });
      const newErrors = consoleErrors.slice(previousErrors);
      console.log(`OK   ${target.slug}${newErrors.length ? ` (errores consola: ${newErrors.length})` : ''}`);
      for (const error of newErrors) console.log(`ERR  ${target.slug}: ${error}`);
    } catch (error) {
      failed.push({ slug: target.slug, message: error.message });
      console.log(`FAIL ${target.slug}: ${error.message}`);
    }
  }

  const lines = [
    '# Vistas web — React POS',
    '',
    `Capturas full-page de todas las secciones y subsecciones del cliente web, con fixtures dev (\`/?mock-api=1\`), tema ${captureTheme} y viewport 1440×900.`,
    '',
    '| # | Archivo | Sección |',
    '| --- | --- | --- |',
  ];
  if (fs.existsSync(path.join(outputDir, '00-login.png'))) {
    lines.push('| 0 | `00-login.png` | Inicio de sesión |');
  }
  captured.forEach((entry, index) => {
    lines.push(`| ${index + 1} | \`${entry.file}\` | ${entry.title} |`);
  });

  if (failed.length > 0) {
    lines.push('', '## No capturadas', '');
    for (const failure of failed) {
      lines.push(`- \`${failure.slug}\`: ${failure.message}`);
    }
  }

  fs.writeFileSync(path.join(outputDir, 'README.md'), `${lines.join('\n')}\n`, 'utf8');
  expect(failed, `Vistas no capturadas:\n${failed.map((f) => `${f.slug}: ${f.message}`).join('\n')}`).toEqual([]);
});
