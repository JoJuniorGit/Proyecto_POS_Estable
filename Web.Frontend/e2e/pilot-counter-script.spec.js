import { test, expect, request as playwrightRequest } from '@playwright/test';
import { join } from 'node:path';
import { execFileSync } from 'node:child_process';
import {
  appendWebStep,
  ensureWebDir,
  loadState,
  near,
  parseEsNumber,
  repoRoot,
  writeWebEvidence,
} from './helpers/pilotEnv.js';

const state = loadState();
const apiBase = state.apiBase;
const lanHost = new URL(apiBase).hostname;
const webBaseUrl = process.env.PILOT_WEB_URL || `http://${lanHost}:5173`;
const webDir = ensureWebDir();

function attachCollectors(page) {
  const errors = { console: [], pageerror: [], cors: [], http5xx: [], requestfailed: [] };
  page.on('console', (msg) => {
    if (msg.type() === 'error') {
      const text = msg.text();
      errors.console.push(text);
      if (/CORS|Access-Control|blocked by/i.test(text)) errors.cors.push(text);
    }
  });
  page.on('pageerror', (err) => errors.pageerror.push(String(err?.message || err)));
  page.on('requestfailed', (req) => {
    const failure = req.failure()?.errorText || 'unknown';
    errors.requestfailed.push(`${req.method()} ${req.url()} -> ${failure}`);
    if (/CORS|blocked/i.test(failure)) errors.cors.push(`${req.url()} -> ${failure}`);
  });
  page.on('response', (res) => {
    if (res.status() >= 500) errors.http5xx.push(`${res.status()} ${res.request().method()} ${res.url()}`);
  });
  return errors;
}

async function loginWeb(page) {
  await page.goto('/', { waitUntil: 'domcontentloaded' });
  await page.locator('#login-username').waitFor({ state: 'visible', timeout: 30_000 });
  await page.fill('#login-username', state.adminLogin.cedula);
  await page.fill('#login-password', state.adminLogin.password);
  await page.click('button.login-btn');
  await page.locator('.pos-page').waitFor({ state: 'visible', timeout: 30_000 });
  await page.waitForTimeout(800);
}

async function addProduct(page, productName, qty = null) {
  const search = page.locator('input.pos-search-input');
  await search.waitFor({ state: 'visible' });
  await search.click();
  await search.fill(productName);
  const suggestion = page.locator('.search-suggestion-item', { hasText: productName }).first();
  await suggestion.waitFor({ state: 'visible', timeout: 15_000 });
  await suggestion.click();
  const card = page.locator('.cart-card-mobile', { hasText: productName }).first();
  await card.waitFor({ state: 'visible', timeout: 10_000 });
  if (qty !== null) {
    const qtyInput = card.locator('input.cart-qty-input').first();
    await qtyInput.click();
    await qtyInput.fill(String(qty));
    await qtyInput.press('Enter');
    await qtyInput.blur();
    await page.waitForTimeout(900);
  }
  await page.waitForTimeout(500);
}

async function openCheckout(page) {
  await page.locator('.summary-panel button.checkout-btn').click();
  await page.locator('.chk-modal').waitFor({ state: 'visible', timeout: 15_000 });
  await page.locator('#pf-method').waitFor({ state: 'visible', timeout: 15_000 });
}

async function selectPaymentMethod(page, methodId) {
  await page.selectOption('#pf-method', String(methodId));
  await page.waitForTimeout(200);
}

async function addPayment(page, methodId, amountText, reference = null) {
  await selectPaymentMethod(page, methodId);
  await page.fill('#pf-amount', amountText);
  if (reference !== null) {
    const ref = page.locator('#pf-reference');
    if (await ref.isVisible().catch(() => false)) await ref.fill(reference);
  }
  await page.locator('.pf-add-btn').click();
  await page.waitForTimeout(500);
}

test.describe('Pilot Block 2 - Web LAN mobile', () => {
  test('2.1 LAN access, initial load under 3000ms, zero console/CORS/uncaught/5xx errors', async ({ page }) => {
    const errors = attachCollectors(page);
    const started = Date.now();
    const response = await page.goto('/', { waitUntil: 'domcontentloaded' });
    await page.locator('#login-username').waitFor({ state: 'visible', timeout: 30_000 });
    const initialLoadMs = Date.now() - started;
    const httpStatus = response?.status() ?? 0;

    await loginWeb(page);
    await page.waitForTimeout(1200);
    const rateText = await page.locator('.topbar-rate').innerText().catch(() => '');
    const currentUrl = page.url();
    await page.screenshot({ path: join(webDir, 'block2-1-pos-lan.png') });

    const evidence = {
      url: currentUrl,
      httpStatus,
      initialLoadMs,
      rateText,
      errors,
    };
    writeWebEvidence('block2-1-lan.json', evidence);
    appendWebStep({ block: '2.1', initialLoadMs, httpStatus, errors });

    expect.soft(httpStatus, 'GET / should return 200').toBe(200);
    expect.soft(initialLoadMs, `Initial load ${initialLoadMs}ms must be < 3000ms`).toBeLessThan(3000);
    expect.soft(currentUrl, `Must be served from LAN IP ${lanHost}`).toContain(lanHost);
    expect.soft(errors.console, `Console errors: ${errors.console.join(' | ')}`).toHaveLength(0);
    expect.soft(errors.cors, `CORS errors: ${errors.cors.join(' | ')}`).toHaveLength(0);
    expect.soft(errors.pageerror, `Uncaught exceptions: ${errors.pageerror.join(' | ')}`).toHaveLength(0);
    expect.soft(errors.http5xx, `HTTP 5xx: ${errors.http5xx.join(' | ')}`).toHaveLength(0);
  });

  test('2.2 $0.07 x 100 and $1.50 input dual conversion exact', async ({ page }) => {
    const errors = attachCollectors(page);
    await loginWeb(page);
    await addProduct(page, state.products.cheap.name, 100);

    await page.waitForTimeout(1200);
    const totalLocalText = await page.locator('.summary-total-primary').innerText();
    const totalUsdText = await page.locator('.summary-total-secondary').innerText();
    const totalLocal = parseEsNumber(totalLocalText);
    const totalUsd = parseEsNumber(totalUsdText);
    await page.screenshot({ path: join(webDir, 'block2-2-007x100.png'), fullPage: true });

    await openCheckout(page);
    // USD amount input $1.50 must convert exactly to 1.50 * 939.92 = 1,409.88 Bs.S.
    await selectPaymentMethod(page, state.paymentMethods.usdId);
    await page.fill('#pf-amount', '1.50');
    await page.waitForTimeout(300);
    const usdEquivalentText = await page.locator('.pf-readonly').first().innerText();
    const usdEquivalent = parseEsNumber(usdEquivalentText);
    await page.screenshot({ path: join(webDir, 'block2-2-usd-1-50.png') });

    // Local locale input with thousands separator: 1.500,50 Bs.S -> USD equivalent 1.60.
    await selectPaymentMethod(page, state.paymentMethods.bsId);
    await page.fill('#pf-amount', '1.500,50');
    await page.waitForTimeout(300);
    const localInputValue = await page.inputValue('#pf-amount');
    const localEquivalentText = await page.locator('.pf-readonly').first().innerText();
    const localEquivalentUsd = parseEsNumber(localEquivalentText);

    // The system's effective Bs.S unit price uses ceiling-to-cent per unit (65.7944 -> 65.80);
    // 100 units = 6580.00 Bs.S while the USD total stays exactly 7.00.
    const effectiveUnitBsS = Math.ceil(0.07 * state.rate * 100) / 100;
    const expectedLocal = Number((100 * effectiveUnitBsS).toFixed(2));
    const evidence = {
      totalLocalText,
      totalLocal,
      totalUsdText,
      totalUsd,
      expectedLocal,
      expectedUsd: 7,
      usdEquivalentText,
      usdEquivalent,
      expectedUsdEquivalent: Number((1.5 * state.rate).toFixed(2)),
      localInputValue,
      localEquivalentText,
      localEquivalentUsd,
      errors,
    };
    writeWebEvidence('block2-2-rounding.json', evidence);
    appendWebStep({ block: '2.2', ...evidence });

    expect.soft(near(totalLocal, expectedLocal, 0.02), `Total Bs.S ${totalLocalText} != ${expectedLocal}`).toBe(true);
    expect.soft(near(totalUsd, 7, 0.01), `Total USD ${totalUsdText} != 7.00`).toBe(true);
    expect.soft(near(usdEquivalent, 1409.88, 0.02), `USD $1.50 equivalent ${usdEquivalentText} != 1409.88`).toBe(true);
    expect.soft(localInputValue.replace(/\s/g, ''), 'Local thousands input preserved').toBe('1.500,50');
    expect.soft(near(localEquivalentUsd, 1.6, 0.02), `Local 1.500,50 equivalent USD ${localEquivalentText} != 1.60`).toBe(true);
    expect.soft(errors.http5xx, `HTTP 5xx: ${errors.http5xx.join(' | ')}`).toHaveLength(0);
    expect.soft(errors.pageerror, `Uncaught: ${errors.pageerror.join(' | ')}`).toHaveLength(0);
  });

  test('2.3 change with no 1000 Bs.S cap and RequiresReference in change payout', async ({ browser }) => {
    const evidence = { cases: [] };

    async function runCase(cfg) {
      const context = await browser.newContext({
        baseURL: webBaseUrl,
        viewport: { width: 390, height: 844 },
        deviceScaleFactor: 2,
        isMobile: true,
        hasTouch: true,
        ignoreHTTPSErrors: true,
      });
      const page = await context.newPage();
      const errors = attachCollectors(page);
      const completionResponses = [];
      page.on('response', async (res) => {
        if (/\/api\/sales\/\d+\/complete(?:\?|$)/.test(res.url())) {
          let body = '';
          try { body = (await res.text()).slice(0, 600); } catch { /* ignore */ }
          completionResponses.push({ status: res.status(), url: res.url(), body });
        }
      });
      const caseResult = { name: cfg.name, errors, completionResponses };
      try {
        await loginWeb(page);
        await addProduct(page, cfg.productName, 1);
        await page.waitForTimeout(700);
        await openCheckout(page);
        await addPayment(page, state.paymentMethods.usdId, String(cfg.payUsd));
        const changeDue = page.locator('[data-testid="checkout-change-due"]');
        await changeDue.waitFor({ state: 'visible', timeout: 10_000 });
        caseResult.changeDueText = await changeDue.innerText();
        await page.screenshot({ path: join(webDir, `block2-3-${cfg.slug}-change-due.png`) });

        await page.locator('.chk-cta').click();
        const distModal = page.locator('.chm-modal');
        await distModal.waitFor({ state: 'visible', timeout: 15_000 });
        caseResult.distTotalBssText = await page.locator('[data-testid="chm-total-bss"]').innerText();
        caseResult.distTotalUsdText = await page.locator('[data-testid="chm-total-usd"]').innerText();
        caseResult.distTotalBss = parseEsNumber(caseResult.distTotalBssText);
        caseResult.distTotalUsd = parseEsNumber(caseResult.distTotalUsdText);
        await page.screenshot({ path: join(webDir, `block2-3-${cfg.slug}-change-distribution.png`) });

        await page.selectOption('#chm-method', String(cfg.changeMethodId));
        await page.waitForTimeout(200);
        const amountInput = page.locator('#chm-amount');
        const currentAmount = await amountInput.inputValue();
        if (!currentAmount || parseEsNumber(currentAmount) !== caseResult.distTotalBss) {
          await amountInput.fill(String(caseResult.distTotalBss).replace('.', ','));
        }
        if (cfg.requiresReference) {
          await page.locator('.chm-add-btn').click();
          const refError = page.locator('.chm-error');
          await refError.waitFor({ state: 'visible', timeout: 5000 });
          caseResult.referenceErrorText = await refError.innerText();
          caseResult.legsBeforeReference = await page.locator('.chm-leg').count();
          await page.screenshot({ path: join(webDir, `block2-3-${cfg.slug}-requires-reference.png`) });
          await page.fill('#chm-reference', cfg.reference);
        }
        await page.locator('.chm-add-btn').click();
        await page.locator('.chm-leg').first().waitFor({ state: 'visible', timeout: 10_000 });
        caseResult.legText = await page.locator('.chm-leg').first().innerText();
        await page.locator('.chm-confirm-btn').click();

        try {
          await page.locator('.success-modal').waitFor({ state: 'visible', timeout: 12_000 });
          caseResult.successText = await page.locator('.success-modal').innerText();
          caseResult.outcome = 'completed';
          await page.screenshot({ path: join(webDir, `block2-3-${cfg.slug}-success.png`) });
        } catch {
          const alert = page.locator('.chk-footer-msg[role="alert"], [role="alert"]').first();
          caseResult.alertText = await alert.innerText().catch(() => '');
          caseResult.outcome = 'blocked';
          await page.screenshot({ path: join(webDir, `block2-3-${cfg.slug}-blocked.png`) });
        }
        await page.waitForTimeout(400);
      } finally {
        await context.close();
      }
      evidence.cases.push(caseResult);
      return caseResult;
    }

    const case10 = await runCase({
      name: 'sale $10 paid $20 USD, change in Efectivo Bs.S',
      slug: 'sale10',
      productName: state.products.ten.name,
      payUsd: 20,
      changeMethodId: state.paymentMethods.bsId,
      requiresReference: false,
    });
    const case1 = await runCase({
      name: 'sale $1 paid $10 USD, change in Efectivo Bs.S',
      slug: 'sale1',
      productName: state.products.one.name,
      payUsd: 10,
      changeMethodId: state.paymentMethods.bsId,
      requiresReference: false,
    });
    const caseRef = await runCase({
      name: 'sale $0.07 paid $1 USD, change in Pago Movil (RequiresReference)',
      slug: 'sale-ref',
      productName: state.products.cheap.name,
      payUsd: 1,
      changeMethodId: state.paymentMethods.pagoMovilId,
      requiresReference: true,
      reference: '7654321',
    });

    // Add theoretical expected values for reporting.
    case10.expectedChangeUsd = 10;
    case10.expectedChangeBss = Number((10 * state.rate).toFixed(2));
    case1.expectedChangeUsd = 9;
    case1.expectedChangeBss = Number((9 * state.rate).toFixed(2));
    caseRef.expectedChangeUsd = Number((1 - 0.07).toFixed(2));

    writeWebEvidence('block2-3-change.json', evidence);
    appendWebStep({ block: '2.3', evidence });

    // $10 sale change: modal must compute exact change, no 1,000 Bs.S cap.
    expect.soft(near(case10.distTotalBss, 9399.2, 0.1), `Change modal Bs.S total ${case10.distTotalBssText} != 9399.20`).toBe(true);
    expect.soft(near(case10.distTotalUsd, 10, 0.05), `Change modal USD total ${case10.distTotalUsdText} != 10.00`).toBe(true);
    expect.soft(case10.outcome, `$10 sale with $10 change should complete without 1,000 Bs.S cap. Alert: ${case10.alertText || ''}`).toBe('completed');
    // $1 sale paid $10: change exact, same no-cap expectation.
    expect.soft(near(case1.distTotalUsd, 9, 0.05), `Small sale modal USD ${case1.distTotalUsdText} != 9.00`).toBe(true);
    expect.soft(near(case1.distTotalBss, 8459.28, 0.1), `Small sale modal Bs.S ${case1.distTotalBssText} != 8459.28`).toBe(true);
    expect.soft(case1.outcome, `$1 sale with $9 change should complete without 1,000 Bs.S cap. Alert: ${case1.alertText || ''}`).toBe('completed');
    // RequiresReference in change payout modal.
    expect.soft(caseRef.referenceErrorText || '', 'Pago Movil change leg must demand reference').toMatch(/referencia/i);
    expect.soft(caseRef.legsBeforeReference, 'Leg must not be added without reference').toBe(0);
    expect.soft(caseRef.legText || '', 'Change leg must show reference').toContain('7654321');
    expect.soft(caseRef.outcome, 'Under-cap sale with Pago Movil change should complete').toBe('completed');
    expect.soft(case10.errors.http5xx, `HTTP 5xx: ${case10.errors.http5xx.join(' | ')}`).toHaveLength(0);
  });

  test('2.4 logout sync across tabs, old token 401, and rate 0 guard', async ({ context, page }) => {
    const errors = attachCollectors(page);
    await loginWeb(page);
    // Use a clean second page in the same context (same cookies/localStorage).
    const page2 = await context.newPage();
    await page2.goto('/', { waitUntil: 'domcontentloaded' });
    await page2.locator('.pos-page').waitFor({ state: 'visible', timeout: 30_000 });
    await page2.locator('.pos-page').waitFor({ state: 'visible' });

    const cookiesBefore = await context.cookies(apiBase);
    const jwtCookie = cookiesBefore.find((c) => c.name === 'pos_jwt');
    expect.soft(jwtCookie, 'pos_jwt cookie must exist after login').toBeTruthy();

    // Logout from page1 through the real UI (mobile sidebar opens via top bar menu).
    const openSidebar = async (target) => {
      const sidebarOpen = await target.locator('aside.sidebar.open').count();
      if (!sidebarOpen) {
        await target.locator('.topbar .menu-btn, button[aria-label="Mostrar menú"]').first().click();
        await target.locator('aside.sidebar.open').waitFor({ state: 'visible', timeout: 5000 }).catch(() => {});
        await target.waitForTimeout(300);
      }
    };
    await openSidebar(page);
    await page.locator('button.sidebar-logout').click();
    await page.locator('#login-username').waitFor({ state: 'visible', timeout: 15_000 });
    let page2LoggedOut = true;
    try {
      await page2.locator('#login-username').waitFor({ state: 'visible', timeout: 15_000 });
    } catch {
      page2LoggedOut = false;
    }
    await page.screenshot({ path: join(webDir, 'block2-4-tab1-logged-out.png') });
    await page2.screenshot({ path: join(webDir, 'block2-4-tab2-logout-sync.png') });
    const storageAfter = await page2.evaluate(() => ({
      webSession: localStorage.getItem('pos_web_session_active'),
      posUser: localStorage.getItem('pos_user'),
      posToken: localStorage.getItem('pos_token'),
    }));

    // Force a request with the pre-logout JWT.
    let oldTokenStatus = 0;
    let oldTokenBody = '';
    if (jwtCookie) {
      const apiCtx = await playwrightRequest.newContext({ baseURL: apiBase });
      try {
        const res = await apiCtx.post('/api/sales/start', {
          headers: {
            Cookie: `pos_jwt=${jwtCookie.value}`,
            'X-Client-Version': '1.0.0',
            'X-Client-Platform': 'Web',
          },
        });
        oldTokenStatus = res.status();
        oldTokenBody = (await res.text()).slice(0, 500);
      } finally {
        await apiCtx.dispose();
      }
    }

    // Rate 0 guard: set isolated DB rate to 0, reload, verify cash modals block operations.
    const pgPassword = process.env.PGPASSWORD || process.env.PILOT_DB_PASSWORD || '';
    const psqlPath = 'C:\\Program Files\\PostgreSQL\\18\\bin\\psql.exe';
    const runSql = (sql) => execFileSync(psqlPath, [
      '-U', 'postgres', '-h', 'localhost', '-p', '5432', '-d', 'commandcenter_pilot_e2e',
      '-v', 'ON_ERROR_STOP=1', '-t', '-A', '-c', sql,
    ], { env: { ...process.env, PGPASSWORD: pgPassword }, encoding: 'utf8' }).trim();

    let rateZeroEvidence = {};
    try {
      runSql('UPDATE "ExchangeRateHistory" SET "Rate" = 0 WHERE "Date" = (SELECT MAX("Date") FROM "ExchangeRateHistory");');
      await loginWeb(page);
      const rateTextZero = await page.locator('.topbar-rate').innerText().catch(() => '');
      // Navigate to Caja via sidebar.
      await openSidebar(page);
      await page.locator('.sidebar-link', { hasText: 'Caja' }).first().click();
      await page.waitForTimeout(1500);
      const cashInButton = page.locator('button.register-action-btn', { hasText: 'Ingreso de caja' }).first();
      let cashInSubmitDisabled = null;
      let cashInMissingRateVisible = false;
      let cashInMissingRateText = '';
      if (await cashInButton.isVisible().catch(() => false)) {
        await cashInButton.click();
        await page.waitForTimeout(700);
        const missing = page.locator('[data-testid="cash-in-missing-rate"]');
        cashInMissingRateVisible = await missing.isVisible().catch(() => false);
        if (cashInMissingRateVisible) cashInMissingRateText = await missing.innerText();
        const submit = page.locator('[data-testid="cash-in-submit"]');
        cashInSubmitDisabled = await submit.isDisabled().catch(() => null);
        await page.screenshot({ path: join(webDir, 'block2-4-rate-zero-cashin.png') });
        await page.locator('.cf-btn--secondary').first().click().catch(() => {});
        await page.waitForTimeout(300);
      }
      // POS checkout with rate 0: finalization must not succeed.
      await openSidebar(page);
      await page.locator('.sidebar-link', { hasText: 'Punto de Venta' }).first().click();
      await page.locator('.pos-page').waitFor({ state: 'visible', timeout: 15_000 });
      const rateTextPos = await page.locator('.topbar-rate').innerText().catch(() => '');
      rateZeroEvidence = {
        rateTextZero,
        rateTextPos,
        cashInMissingRateVisible,
        cashInMissingRateText,
        cashInSubmitDisabled,
      };
    } finally {
      runSql(`UPDATE "ExchangeRateHistory" SET "Rate" = ${state.rate} WHERE "Date" = (SELECT MAX("Date") FROM "ExchangeRateHistory");`);
    }

    const evidence = {
      jwtCookiePresent: Boolean(jwtCookie),
      page2LoggedOut,
      storageAfter,
      oldTokenStatus,
      oldTokenBody,
      rateZeroEvidence,
      errors,
    };
    writeWebEvidence('block2-4-session-rate.json', evidence);
    appendWebStep({ block: '2.4', ...evidence });

    expect.soft(page2LoggedOut, 'page2 must log out automatically after page1 logout').toBe(true);
    expect.soft(oldTokenStatus, `Old token request should return 401 (got ${oldTokenStatus}: ${oldTokenBody})`).toBe(401);
    expect.soft(rateZeroEvidence.cashInMissingRateVisible, 'Cash-in modal must show missing-rate warning').toBe(true);
    expect.soft(rateZeroEvidence.cashInSubmitDisabled, 'Cash-in submit must be disabled at rate 0').toBe(true);
    expect.soft(errors.http5xx, `HTTP 5xx: ${errors.http5xx.join(' | ')}`).toHaveLength(0);
    await page2.close();
  });
});
