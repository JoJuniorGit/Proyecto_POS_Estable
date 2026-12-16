import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CheckoutModal, {
  CheckoutBalanceCard,
  buildCheckoutAttemptSignature,
  isConfirmedCheckoutRejection,
  resolveCheckoutAttempt,
  resolveCheckoutChangeDue,
  shouldSwitchCreditToCash,
} from './CheckoutModal.jsx';
import { createCheckoutKeyHolder, createIdempotentAttemptHolder } from '../../utils/idempotency.js';
import { CartProvider } from '../../context/CartContext';
import { ExchangeRateProvider } from '../../context/ExchangeRateContext';
import { AuthProvider } from '../../context/AuthContext';

const profileStore = new Map();
let cachedSale = null;

globalThis.window = {
  localStorage: {
    getItem(key) {
      return profileStore.has(key) ? profileStore.get(key) : null;
    },
    setItem(key, value) {
      profileStore.set(key, value);
    },
    removeItem(key) {
      profileStore.delete(key);
    },
  },
};
globalThis.sessionStorage = {
  getItem(key) {
    if (key === 'active_pos_sale_cache') {
      return cachedSale ? JSON.stringify(cachedSale) : null;
    }
    return null;
  },
  setItem() {},
  removeItem() {},
  clear() {},
};

function setProfile(profile) {
  profileStore.set('monetary_profile_client', JSON.stringify(profile));
}

function clearProfile() {
  profileStore.delete('monetary_profile_client');
}

const pendingSale = {
  id: 31,
  status: 'Pending',
  items: [],
  subtotal: 6.3,
  totalUSD: 6.3,
  totalBsS: 315.35,
  appliedRate: 50,
  effectiveTotalUSD: 7.5,
};

function renderCheckout() {
  cachedSale = pendingSale;
  return renderToString(
    <AuthProvider>
      <ExchangeRateProvider>
        <CartProvider>
          <CheckoutModal isOpen onClose={() => {}} onSuccess={() => {}} />
        </CartProvider>
      </ExchangeRateProvider>
    </AuthProvider>
  ).replace(/<!-- -->/g, '');
}

describe('CheckoutModal Idempotency-Key Lifecycle [8.2-CR1 / 8.6-B4]', () => {
  it('1. Generates a stable key for the current checkout attempt (retries share the SAME key)', () => {
    const holder = createCheckoutKeyHolder();
    const keyAttempt1 = holder.getOrCreateKey();
    assert.ok(keyAttempt1 && keyAttempt1.length > 0, 'a key must be generated lazily');

    // Network retry of the SAME attempt -> MUST retain exact same key!
    const keyRetry = holder.getOrCreateKey();
    assert.strictEqual(keyRetry, keyAttempt1, 'Retrying same attempt must preserve Idempotency-Key');
  });

  it('2. Resets the key on discard/completion so a fresh attempt gets a brand new key', () => {
    const holder = createCheckoutKeyHolder();
    const keyAttempt1 = holder.getOrCreateKey();

    holder.reset();
    const keyAfterReset = holder.getOrCreateKey();
    assert.notStrictEqual(keyAfterReset, null, 'a fresh key must be generated after reset');
    assert.notStrictEqual(keyAfterReset, keyAttempt1, 'Fresh attempt must generate a new Idempotency-Key');
  });

  it('3. Uses crypto.randomUUID when available (RFC 4122 collision-free keys)', () => {
    let called = 0;
    const holder = createCheckoutKeyHolder(() => {
      called++;
      return '00000000-0000-4000-8000-000000000000';
    });
    assert.strictEqual(holder.getOrCreateKey(), '00000000-0000-4000-8000-000000000000');
    assert.strictEqual(called, 1, 'crypto UUID must be generated only once per attempt');
    holder.reset();
    holder.getOrCreateKey();
    assert.strictEqual(called, 2, 'after reset a NEW uuid must be generated');
  });
});

describe('CheckoutModal 13A.4/13A.5 wiring — fingerprint, reconciliation and sync lock', () => {
  const __dirname = path.dirname(fileURLToPath(import.meta.url));
  const source = fs.readFileSync(path.resolve(__dirname, 'CheckoutModal.jsx'), 'utf-8');

  it('4. the attempt signature ignores a live rate tick and rotates when payments/rounding/pickup change', () => {
    const payments = [{ paymentMethodId: 1, amount: 10 }];
    const base = { kind: 'complete-sale', saleId: 31, exchangeRate: 50, roundingAdjustment: 0, payments };

    const first = buildCheckoutAttemptSignature(base);
    const retry = buildCheckoutAttemptSignature({ ...base });
    const rateTick = buildCheckoutAttemptSignature({ ...base, exchangeRate: 57.25 });
    const editedPayments = buildCheckoutAttemptSignature({ ...base, payments: [{ paymentMethodId: 1, amount: 12 }] });
    const editedRounding = buildCheckoutAttemptSignature({ ...base, roundingAdjustment: 0.25 });
    const pickup = buildCheckoutAttemptSignature({ ...base, isPendingPickup: true });

    assert.strictEqual(first, retry);
    assert.strictEqual(first, rateTick);
    assert.notStrictEqual(first, editedPayments);
    assert.notStrictEqual(first, editedRounding);
    assert.notStrictEqual(first, pickup);

    const holder = createIdempotentAttemptHolder();
    const key = holder.getKey(first);
    assert.strictEqual(holder.getKey(retry), key);
    assert.strictEqual(holder.getKey(rateTick), key);
    const editedKey = holder.getKey(editedPayments);
    assert.notStrictEqual(editedKey, key);
    const roundingKey = holder.getKey(editedRounding);
    assert.notStrictEqual(roundingKey, editedKey);
    assert.notStrictEqual(holder.getKey(pickup), roundingKey);
  });

  it('5. the component uses the shared holder, resets on close/sale change and exposes the sync lock', () => {
    assert.match(source, /createIdempotentAttemptHolder\(\)/);
    assert.match(source, /checkoutKeyHolderRef\.current\.getKey\(attemptSignature\)/);
    assert.match(source, /if \(!isOpen\) \{\s*checkoutKeyHolderRef\.current\.reset\(\);/);
    assert.match(source, /checkoutSaleIdRef\.current !== saleId[\s\S]{0,120}checkoutKeyHolderRef\.current\.reset\(\)/);
    assert.match(source, /const submitLockRef = useRef\(false\)/);
    assert.match(source, /if \(submitLockRef\.current\) return;\s*submitLockRef\.current = true;/);
  });

  it('6. checkout and returns bridge startWait and reconcile uncertain outcomes via GET sale', () => {
    assert.match(source, /startWait: authCtx\?\.startWait/);
    assert.match(source, /completeCreditSaleWithAuthorization\(/);
    assert.match(source, /getSale\(activeSale\.id\)/);
    assert.match(source, /getSale\(saleId\)/);
    assert.match(source, /isUncertainRequestError\(err\)/);
    assert.match(source, /idempotencyKey,/);
  });
});

describe('CheckoutModal frozen checkout attempt snapshot [#3]', () => {
  const __dirname = path.dirname(fileURLToPath(import.meta.url));
  const source = fs.readFileSync(path.resolve(__dirname, 'CheckoutModal.jsx'), 'utf-8');
  const payments = [
    { paymentMethodId: 1, amount: 10, amountBsS: 0, amountLocal: 0, referenceNumber: 'REF-USD-1' },
    { paymentMethodId: 3, amount: 0, amountBsS: 500, amountLocal: 500, referenceNumber: null },
  ];

  it('1. reuses the frozen idempotency key and payload snapshot after a live BCV rate tick', () => {
    let seq = 0;
    const holder = createIdempotentAttemptHolder(() => `checkout-key-${++seq}`);
    const intent = { kind: 'complete-sale', saleId: 31, roundingAdjustment: 2.5, isPendingPickup: true, payments };
    const signature = buildCheckoutAttemptSignature({ ...intent, exchangeRate: 50 });
    const idempotencyKey = holder.getKey(signature);
    const first = resolveCheckoutAttempt(null, {
      signature,
      idempotencyKey,
      exchangeRate: 50,
      payments,
      roundingAdjustment: 2.5,
      isPendingPickup: true,
    });

    assert.strictEqual(first.idempotencyKey, 'checkout-key-1');
    assert.strictEqual(first.payloadSnapshot.exchangeRate, 50);
    assert.strictEqual(first.payloadSnapshot.roundingAdjustment, 2.5);
    assert.strictEqual(first.payloadSnapshot.isPendingPickup, true);
    assert.deepStrictEqual(first.payloadSnapshot.payments, payments);

    const tickedPayments = payments.map((payment) => ({ ...payment }));
    const retrySignature = buildCheckoutAttemptSignature({ ...intent, payments: tickedPayments, exchangeRate: 58.75 });
    assert.strictEqual(retrySignature, signature);
    const retryKey = holder.getKey(retrySignature);
    assert.strictEqual(retryKey, idempotencyKey);

    const retry = resolveCheckoutAttempt(first, {
      signature: retrySignature,
      idempotencyKey: retryKey,
      exchangeRate: 58.75,
      payments: tickedPayments,
      roundingAdjustment: 2.5,
      isPendingPickup: true,
    });
    assert.strictEqual(retry, first);
    assert.strictEqual(retry.idempotencyKey, idempotencyKey);
    assert.strictEqual(retry.payloadSnapshot.exchangeRate, 50);
    assert.deepStrictEqual(retry.payloadSnapshot.payments, payments);

    tickedPayments[0].amount = 999;
    assert.strictEqual(retry.payloadSnapshot.payments[0].amount, 10);
  });

  it('2. rotates key and snapshot on explicit payment, rounding or pickup edits and after close reset', () => {
    let seq = 0;
    const holder = createIdempotentAttemptHolder(() => `checkout-key-${++seq}`);
    const baseIntent = { kind: 'complete-sale', saleId: 31, roundingAdjustment: 0, isPendingPickup: false, payments };
    const baseSignature = buildCheckoutAttemptSignature({ ...baseIntent, exchangeRate: 50 });
    const baseKey = holder.getKey(baseSignature);
    const first = resolveCheckoutAttempt(null, {
      signature: baseSignature,
      idempotencyKey: baseKey,
      exchangeRate: 50,
      payments,
      roundingAdjustment: 0,
      isPendingPickup: false,
    });

    const editedPayments = [{ ...payments[0], amount: 25 }, payments[1]];
    const paymentSignature = buildCheckoutAttemptSignature({ ...baseIntent, payments: editedPayments, exchangeRate: 60 });
    const paymentKey = holder.getKey(paymentSignature);
    const paymentAttempt = resolveCheckoutAttempt(first, {
      signature: paymentSignature,
      idempotencyKey: paymentKey,
      exchangeRate: 60,
      payments: editedPayments,
      roundingAdjustment: 0,
      isPendingPickup: false,
    });
    assert.notStrictEqual(paymentKey, baseKey);
    assert.notStrictEqual(paymentAttempt.idempotencyKey, first.idempotencyKey);
    assert.strictEqual(paymentAttempt.payloadSnapshot.exchangeRate, 60);
    assert.strictEqual(paymentAttempt.payloadSnapshot.payments[0].amount, 25);

    const roundingIntent = { ...baseIntent, payments: editedPayments, roundingAdjustment: 1.25 };
    const roundingSignature = buildCheckoutAttemptSignature({ ...roundingIntent, exchangeRate: 60 });
    const roundingKey = holder.getKey(roundingSignature);
    const roundingAttempt = resolveCheckoutAttempt(paymentAttempt, {
      signature: roundingSignature,
      idempotencyKey: roundingKey,
      exchangeRate: 60,
      payments: editedPayments,
      roundingAdjustment: 1.25,
      isPendingPickup: false,
    });
    assert.notStrictEqual(roundingKey, paymentKey);
    assert.strictEqual(roundingAttempt.payloadSnapshot.roundingAdjustment, 1.25);

    const pickupIntent = { ...roundingIntent, isPendingPickup: true };
    const pickupSignature = buildCheckoutAttemptSignature({ ...pickupIntent, exchangeRate: 60 });
    const pickupKey = holder.getKey(pickupSignature);
    const pickupAttempt = resolveCheckoutAttempt(roundingAttempt, {
      signature: pickupSignature,
      idempotencyKey: pickupKey,
      exchangeRate: 60,
      payments: editedPayments,
      roundingAdjustment: 1.25,
      isPendingPickup: true,
    });
    assert.notStrictEqual(pickupKey, roundingKey);
    assert.strictEqual(pickupAttempt.payloadSnapshot.isPendingPickup, true);

    // Cierre del modal (holder reset): el mismo intento estrena clave y snapshot con tasa viva.
    holder.reset();
    const freshKey = holder.getKey(pickupSignature);
    assert.notStrictEqual(freshKey, pickupKey);
    const afterClose = resolveCheckoutAttempt(pickupAttempt, {
      signature: pickupSignature,
      idempotencyKey: freshKey,
      exchangeRate: 61.5,
      payments: editedPayments,
      roundingAdjustment: 1.25,
      isPendingPickup: true,
    });
    assert.notStrictEqual(afterClose.idempotencyKey, pickupAttempt.idempotencyKey);
    assert.strictEqual(afterClose.payloadSnapshot.exchangeRate, 61.5);
  });

  it('3. classifies confirmed 4xx rejections and freezes/resets the attempt for credit and cash paths', () => {
    assert.strictEqual(isConfirmedCheckoutRejection({ status: 400 }), true);
    assert.strictEqual(isConfirmedCheckoutRejection({ status: 409 }), true);
    assert.strictEqual(isConfirmedCheckoutRejection({ status: 422 }), true);
    assert.strictEqual(isConfirmedCheckoutRejection({ status: 0, isNetworkError: true }), false);
    assert.strictEqual(isConfirmedCheckoutRejection({ status: 503 }), false);
    assert.strictEqual(
      isConfirmedCheckoutRejection(Object.assign(new Error('timeout'), { name: 'TimeoutError' })),
      false
    );

    assert.match(source, /resolveCheckoutAttempt\(checkoutAttemptRef\.current,/);
    assert.match(source, /checkoutAttemptRef\.current = checkoutAttempt;/);
    assert.match(source, /checkoutAttemptRef\.current = null;/);
    assert.match(source, /exchangeRate: frozenAttempt\.exchangeRate,\s*\n\s*payments: frozenAttempt\.payments,/);
    assert.match(
      source,
      /completeSale\(\s*\n\s*activeSale\.id,\s*\n\s*frozenAttempt\.exchangeRate,\s*\n\s*frozenAttempt\.payments,/
    );
    assert.match(
      source,
      /onCompleteSale\(\s*\n\s*frozenAttempt\.payments,\s*\n\s*frozenAttempt\.roundingAdjustment,\s*\n\s*frozenAttempt\.isPendingPickup,\s*\n\s*idempotencyKey,\s*\n\s*isFullLiquidation,\s*\n\s*frozenAttempt\.exchangeRate\s*\n\s*\);/
    );
    assert.match(
      source,
      /if \(!isOpen\) \{\s*\n\s*checkoutKeyHolderRef\.current\.reset\(\);\s*\n\s*checkoutAttemptRef\.current = null;/
    );
    assert.match(
      source,
      /checkoutSaleIdRef\.current !== saleId\) \{\s*\n\s*checkoutSaleIdRef\.current = saleId;\s*\n\s*checkoutKeyHolderRef\.current\.reset\(\);\s*\n\s*checkoutAttemptRef\.current = null;/
    );
    assert.match(
      source,
      /if \(isConfirmedCheckoutRejection\(err\)\) \{\s*\n\s*checkoutKeyHolderRef\.current\.reset\(\);\s*\n\s*checkoutAttemptRef\.current = null;/
    );
  });
});

describe('CheckoutModal monetary profile labels [8.211-T4b2b1]', () => {
  beforeEach(() => {
    clearProfile();
    cachedSale = null;
  });

  it('1. Single COP shows the primary total and hides the USD reference line', () => {
    setProfile({
      mode: 'Single',
      primaryCurrencyCode: 'COP',
      primaryCurrencySymbol: 'COP',
      secondaryCurrencyCode: null,
      secondaryCurrencySymbol: null,
      isConfigured: true,
    });

    const html = renderCheckout();

    assert.match(html, /chk-font-total">COP 315,35/);
    assert.doesNotMatch(html, /Ref:/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('2. Dual USD/COP keeps the COP total and the primary USD reference', () => {
    setProfile({
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      primaryCurrencySymbol: '$',
      secondaryCurrencyCode: 'COP',
      secondaryCurrencySymbol: 'COP',
      isConfigured: true,
    });

    const html = renderCheckout();

    assert.match(html, /chk-font-total">COP 315,35/);
    assert.match(html, /Ref: \$ 7,50 USD/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('3. Dual USD/VES keeps Bs.S and the primary USD reference', () => {
    setProfile({
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      primaryCurrencySymbol: '$',
      secondaryCurrencyCode: 'VES',
      secondaryCurrencySymbol: 'Bs.S',
      isConfigured: true,
    });

    const html = renderCheckout();

    assert.match(html, /chk-font-total">Bs\.S 315,35/);
    assert.match(html, /Ref: \$ 7,50 USD/);
  });
});

describe('checkout credit auto-switch', () => {
  it('switches credit to cash only when the payment fully covers the sale', () => {
    assert.strictEqual(shouldSwitchCreditToCash({ isCreditMode: true, isFullLiquidation: true }), true);
    assert.strictEqual(shouldSwitchCreditToCash({ isCreditMode: true, isFullLiquidation: false }), false);
    assert.strictEqual(shouldSwitchCreditToCash({ isCreditMode: false, isFullLiquidation: true }), false);
    assert.strictEqual(shouldSwitchCreditToCash(), false);
  });
});

describe('CheckoutModal Contado / Crédito / Custodia SSR controls', () => {
  beforeEach(() => {
    clearProfile();
    cachedSale = null;
  });

  it('renders Contado/Crédito segmented toggle and Custodia checkbox in cash mode', () => {
    const html = renderCheckout();

    assert.match(html, /aria-label="Modalidad de cobro"/);
    assert.match(html, /Contado<\/button>/);
    assert.match(html, /Crédito \(CxC\)<\/button>/);
    assert.match(html, /Mercancía en Custodia \(Pendiente por Retirar\)/);
    assert.match(html, /chk-pickup-checkbox/);
  });
});

describe('CheckoutModal 01 micro-details', () => {
  const __dirname = path.dirname(fileURLToPath(import.meta.url));

  beforeEach(() => {
    clearProfile();
    cachedSale = null;
  });

  it('autofocuses only the main amount input, never the pocket Máx input', () => {
    const html = renderCheckout();
    const source = fs.readFileSync(path.resolve(__dirname, 'CheckoutModal.jsx'), 'utf-8');

    assert.strictEqual((html.match(/data-autofocus/g) || []).length, 1);
    assert.match(html, /id="pf-amount"[^>]*data-autofocus/);
    assert.doesNotMatch(source, /chk-pocket-input[\s\S]{0,200}data-autofocus/);
  });

  it('keeps the custody checkbox a fixed 16x16 square', () => {
    const css = fs.readFileSync(path.resolve(__dirname, 'CheckoutModal.css'), 'utf-8');
    const rule = css.match(/:root \.chk-pickup-checkbox \{([^}]*appearance[^}]*)\}/);

    assert.ok(rule, 'the custody checkbox geometry rule must exist');
    for (const declaration of [
      'width: 16px',
      'height: 16px',
      'min-width: 16px',
      'min-height: 16px',
      'flex: 0 0 16px',
      'aspect-ratio: 1 / 1',
      'padding: 0',
      'box-sizing: border-box',
    ]) {
      assert.ok(rule[1].includes(declaration), `checkbox rule must include "${declaration}"`);
    }
  });

  it('keeps the active segmented button white in dark mode', () => {
    const css = fs.readFileSync(path.resolve(__dirname, 'CheckoutModal.css'), 'utf-8');
    const lightActive = css.match(/\.chk-seg-btn\.is-active \{([^}]*)\}/);
    const darkActive = css.match(/:root\[data-theme="dark"\] \.chk-seg-btn\.is-active \{([^}]*)\}/);

    assert.ok(lightActive, 'the light active segmented rule must exist');
    assert.match(lightActive[1], /color: #FFFFFF/);
    assert.ok(darkActive, 'the dark active segmented override must exist');
    assert.match(darkActive[1], /color: #FFFFFF/);
  });
});

describe('CheckoutModal canonical change due [Task #4]', () => {
  const formatPrimaryUsd = (amount) => `$ ${Number(amount).toFixed(2).replace('.', ',')}`;
  const formatSecondaryBs = (amount) => `Bs.S ${Number(amount).toFixed(2).replace('.', ',')}`;
  const formatSingleCop = (amount) => `COP ${Number(amount).toFixed(2).replace('.', ',')}`;

  it('derives change due only from a fresh regular cash preview', () => {
    const preview = { changeDueBsS: 250, changeDueUSD: 5 };

    assert.deepStrictEqual(
      resolveCheckoutChangeDue({
        preview,
        hasFreshPreview: true,
        isExchangeMode: false,
        overrideSale: null,
        effectiveCreditMode: false,
      }),
      { changeDueBsS: 250, changeDueUsd: 5, hasChangeDue: true }
    );

    assert.deepStrictEqual(
      resolveCheckoutChangeDue({
        preview,
        hasFreshPreview: false,
        isExchangeMode: false,
        overrideSale: null,
        effectiveCreditMode: false,
      }),
      { changeDueBsS: 0, changeDueUsd: 0, hasChangeDue: false }
    );

    assert.deepStrictEqual(
      resolveCheckoutChangeDue({
        preview: { changeDueBsS: 0, changeDueUSD: 0 },
        hasFreshPreview: true,
        isExchangeMode: false,
        overrideSale: null,
        effectiveCreditMode: false,
      }),
      { changeDueBsS: 0, changeDueUsd: 0, hasChangeDue: false }
    );

    for (const flags of [
      { isExchangeMode: true, overrideSale: null, effectiveCreditMode: false },
      { isExchangeMode: false, overrideSale: { id: 9 }, effectiveCreditMode: false },
      { isExchangeMode: false, overrideSale: null, effectiveCreditMode: true },
    ]) {
      assert.strictEqual(
        resolveCheckoutChangeDue({ preview, hasFreshPreview: true, ...flags }).hasChangeDue,
        false
      );
    }
  });

  it('renders change due with Ref in Dual mode on overpayment', () => {
    const derived = resolveCheckoutChangeDue({
      preview: { changeDueBsS: 250, changeDueUSD: 5 },
      hasFreshPreview: true,
      isExchangeMode: false,
      overrideSale: null,
      effectiveCreditMode: false,
    });
    const html = renderToString(
      <CheckoutBalanceCard
        displayTotalBsS={1000}
        effectiveTotalUsd={20}
        paidBsS={1250}
        paidUsd={25}
        remainingBsS={0}
        effectiveRemainingUsd={0}
        hasRemaining={false}
        changeDueBsS={derived.changeDueBsS}
        changeDueUsd={derived.changeDueUsd}
        hasChangeDue={derived.hasChangeDue}
        isDual
        primaryCurrencyCode="USD"
        formatPrimary={formatPrimaryUsd}
        formatSecondary={formatSecondaryBs}
      />
    ).replace(/<!-- -->/g, '');

    assert.match(html, /data-testid="checkout-change-due"/);
    assert.match(html, /Vuelto a entregar/);
    assert.match(html, /Bs\.S 250,00/);
    assert.match(html, /Ref: \$ 5,00 USD/);
  });

  it('renders change due without Ref in Single mode and hides when 0 or stale', () => {
    const derived = resolveCheckoutChangeDue({
      preview: { changeDueBsS: 0, changeDueUSD: 5 },
      hasFreshPreview: true,
      isExchangeMode: false,
      overrideSale: null,
      effectiveCreditMode: false,
    });
    const singleHtml = renderToString(
      <CheckoutBalanceCard
        displayTotalBsS={15}
        effectiveTotalUsd={15}
        paidBsS={20}
        paidUsd={20}
        remainingBsS={0}
        effectiveRemainingUsd={0}
        hasRemaining={false}
        changeDueBsS={derived.changeDueBsS}
        changeDueUsd={derived.changeDueUsd}
        hasChangeDue={derived.hasChangeDue}
        isDual={false}
        primaryCurrencyCode="COP"
        formatPrimary={formatSingleCop}
        formatSecondary={formatSingleCop}
      />
    ).replace(/<!-- -->/g, '');

    assert.match(singleHtml, /data-testid="checkout-change-due"/);
    assert.match(singleHtml, /COP 5,00/);
    assert.doesNotMatch(singleHtml, /Ref:/);

    const zeroDerived = resolveCheckoutChangeDue({
      preview: { changeDueBsS: 0, changeDueUSD: 0 },
      hasFreshPreview: true,
      isExchangeMode: false,
      overrideSale: null,
      effectiveCreditMode: false,
    });
    const zeroHtml = renderToString(
      <CheckoutBalanceCard
        changeDueBsS={zeroDerived.changeDueBsS}
        changeDueUsd={zeroDerived.changeDueUsd}
        hasChangeDue={zeroDerived.hasChangeDue}
        isDual
        primaryCurrencyCode="USD"
        formatPrimary={formatPrimaryUsd}
        formatSecondary={formatSecondaryBs}
      />
    );
    assert.doesNotMatch(zeroHtml, /data-testid="checkout-change-due"/);

    const staleDerived = resolveCheckoutChangeDue({
      preview: { changeDueBsS: 250, changeDueUSD: 5 },
      hasFreshPreview: false,
      isExchangeMode: false,
      overrideSale: null,
      effectiveCreditMode: false,
    });
    const staleHtml = renderToString(
      <CheckoutBalanceCard
        changeDueBsS={staleDerived.changeDueBsS}
        changeDueUsd={staleDerived.changeDueUsd}
        hasChangeDue={staleDerived.hasChangeDue}
        isDual
        primaryCurrencyCode="USD"
        formatPrimary={formatPrimaryUsd}
        formatSecondary={formatSecondaryBs}
      />
    );
    assert.doesNotMatch(staleHtml, /data-testid="checkout-change-due"/);
  });
});
