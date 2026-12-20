// Multi-leg Change (S4/S7): disparo del modal desde CheckoutModal, congelamiento de changeLegs
// en el intento idempotente y wiring del payload al cierre de venta.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  buildCheckoutAttemptSignature,
  resolveAutoBsSChangeEnabled,
  resolveCheckoutAttempt,
  shouldOpenCheckoutChangeDistribution,
} from './CheckoutModal.jsx';
import { createIdempotentAttemptHolder } from '../../utils/idempotency.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'CheckoutModal.jsx'), 'utf-8');

const METHODS = [
  { id: 1, name: 'Efectivo Bs.S', isCash: true, currency: 'VES', isActive: true },
  { id: 2, name: 'Pago Móvil', isCash: false, currency: 'VES', requiresReference: true, isActive: true },
  { id: 3, name: 'Efectivo USD', isCash: true, currency: 'USD', isActive: true },
];

describe('CheckoutModal multi-leg change trigger [S4/S7]', () => {
  it('1. resolveAutoBsSChangeEnabled always returns false (auto local change removed)', () => {
    assert.strictEqual(resolveAutoBsSChangeEnabled(null), false);
    assert.strictEqual(resolveAutoBsSChangeEnabled({}), false);
    assert.strictEqual(resolveAutoBsSChangeEnabled({ autoBsSChangeEnabled: undefined }), false);
    assert.strictEqual(resolveAutoBsSChangeEnabled({ autoBsSChangeEnabled: true }), false);
    assert.strictEqual(resolveAutoBsSChangeEnabled({ autoBsSChangeEnabled: false }), false);
  });

  it('2. Bs.S-only payments open the modal whenever change is due', () => {
    assert.strictEqual(
      shouldOpenCheckoutChangeDistribution({
        preview: { autoBsSChangeEnabled: true },
        hasChangeDue: true,
        payments: [{ methodId: 1, currency: 'VES', amountBsS: 500, amountUsd: 10 }],
        methods: METHODS,
        localCurrencyCode: 'VES',
      }),
      true
    );
  });

  it('3. payments with USD open the modal even with auto enabled', () => {
    assert.strictEqual(
      shouldOpenCheckoutChangeDistribution({
        preview: { autoBsSChangeEnabled: true },
        hasChangeDue: true,
        payments: [
          { methodId: 1, currency: 'VES', amountBsS: 500, amountUsd: 10 },
          { methodId: 3, currency: 'USD', amountUsd: 5, amountBsS: 0 },
        ],
        methods: METHODS,
        localCurrencyCode: 'VES',
      }),
      true
    );
    assert.strictEqual(
      shouldOpenCheckoutChangeDistribution({
        preview: {},
        hasChangeDue: true,
        payments: [{ customerCreditCurrency: 'USD', amountUsd: 5 }],
        methods: METHODS,
        localCurrencyCode: 'VES',
      }),
      true
    );
  });

  it('4. auto disabled opens the modal even for Bs.S-only payments', () => {
    assert.strictEqual(
      shouldOpenCheckoutChangeDistribution({
        preview: { autoBsSChangeEnabled: false },
        hasChangeDue: true,
        payments: [{ methodId: 1, currency: 'VES', amountBsS: 500, amountUsd: 10 }],
        methods: METHODS,
        localCurrencyCode: 'VES',
      }),
      true
    );
  });

  it('5. no change due keeps the modal closed in every configuration', () => {
    assert.strictEqual(
      shouldOpenCheckoutChangeDistribution({
        preview: { autoBsSChangeEnabled: false },
        hasChangeDue: false,
        payments: [{ methodId: 3, currency: 'USD', amountUsd: 5 }],
        methods: METHODS,
        localCurrencyCode: 'VES',
      }),
      false
    );
  });
});

describe('CheckoutModal changeLegs idempotency snapshot [S7]', () => {
  const payments = [{ paymentMethodId: 1, amount: 0, amountBsS: 9000, amountLocal: 9000, referenceNumber: null }];
  const changeLegs = [
    { paymentMethodId: 3, amount: 0.5 },
    { paymentMethodId: 2, amount: 4230, referenceNumber: 'PM-12345' },
  ];
  const baseIntent = {
    kind: 'complete-sale',
    saleId: 31,
    roundingAdjustment: 0,
    isPendingPickup: false,
    payments,
    changeLegs,
  };

  it('1. rotates key and signature when changeLegs change and keeps them stable on retry', () => {
    const signature = buildCheckoutAttemptSignature(baseIntent);
    const retry = buildCheckoutAttemptSignature({ ...baseIntent, changeLegs: changeLegs.map((leg) => ({ ...leg })) });
    const edited = buildCheckoutAttemptSignature({
      ...baseIntent,
      changeLegs: [{ paymentMethodId: 1, amount: 8460 }],
    });

    assert.strictEqual(signature, retry);
    assert.notStrictEqual(signature, edited);

    const holder = createIdempotentAttemptHolder();
    const key = holder.getKey(signature);
    assert.strictEqual(holder.getKey(retry), key);
    assert.notStrictEqual(holder.getKey(edited), key);
  });

  it('2. freezes changeLegs in the payload snapshot across retries and rotates on explicit edits', () => {
    const holder = createIdempotentAttemptHolder();
    const signature = buildCheckoutAttemptSignature(baseIntent);
    const key = holder.getKey(signature);
    const first = resolveCheckoutAttempt(null, {
      signature,
      idempotencyKey: key,
      exchangeRate: 8460,
      payments,
      roundingAdjustment: 0,
      isPendingPickup: false,
      changeLegs,
    });

    assert.deepStrictEqual(first.payloadSnapshot.changeLegs, changeLegs);
    changeLegs[0].amount = 999;
    assert.strictEqual(first.payloadSnapshot.changeLegs[0].amount, 0.5);

    const retry = resolveCheckoutAttempt(first, {
      signature,
      idempotencyKey: key,
      exchangeRate: 8500,
      payments,
      roundingAdjustment: 0,
      isPendingPickup: false,
      changeLegs: changeLegs.map((leg) => ({ ...leg })),
    });
    assert.strictEqual(retry, first);
    assert.strictEqual(retry.payloadSnapshot.changeLegs[0].amount, 0.5);

    const editedLegs = [{ paymentMethodId: 1, amount: 8460 }];
    const editedSignature = buildCheckoutAttemptSignature({ ...baseIntent, changeLegs: editedLegs });
    const editedKey = holder.getKey(editedSignature);
    const edited = resolveCheckoutAttempt(first, {
      signature: editedSignature,
      idempotencyKey: editedKey,
      exchangeRate: 8460,
      payments,
      roundingAdjustment: 0,
      isPendingPickup: false,
      changeLegs: editedLegs,
    });
    assert.notStrictEqual(editedKey, key);
    assert.notStrictEqual(edited.idempotencyKey, first.idempotencyKey);
    assert.deepStrictEqual(edited.payloadSnapshot.changeLegs, editedLegs);
  });
});

describe('CheckoutModal multi-leg change wiring [S7]', () => {
  it('1. opens the modal only when required and bypasses it for auto Bs.S-only sales', () => {
    assert.match(source, /<ChangeDistributionModal\s*\n\s*isOpen=\{changeDistributionOpen\}/);
    assert.match(source, /onClose=\{handleCancelChangeDistribution\}/);
    assert.match(source, /onConfirm=\{handleConfirmChangeDistribution\}/);
    assert.match(
      source,
      /if \(shouldOpenCheckoutChangeDistribution\(\{\s*\n\s*preview,\s*\n\s*hasChangeDue,\s*\n\s*payments,\s*\n\s*methods,\s*\n\s*localCurrencyCode,\s*\n\s*\}\)\) \{\s*\n\s*setChangeDistributionOpen\(true\);\s*\n\s*return;\s*\n\s*\}/
    );
    assert.match(source, /await completeCashSale\(\[\]\);/);
  });

  it('2. confirming passes changeLegs into the frozen completeSale call and cancelling aborts', () => {
    assert.match(
      source,
      /setIsProcessing\(true\);\s*\n\s*setError\(null\);\s*\n\s*const result = await completeCashSale\(changeLegs\);\s*\n\s*if \(!result\?\.ok\) \{\s*\n\s*throw new Error\([^\n]*\);\s*\n\s*\}\s*\n\s*setChangeDistributionOpen\(false\);/
    );
    assert.match(
      source,
      /const handleCancelChangeDistribution = \(\) => \{\s*\n\s*if \(isProcessing\) return;\s*\n\s*setChangeDistributionOpen\(false\);\s*\n\s*\};/
    );
    assert.match(
      source,
      /completeSale\(\s*\n\s*activeSale\.id,\s*\n\s*frozenAttempt\.exchangeRate,\s*\n\s*frozenAttempt\.payments,\s*\n\s*frozenAttempt\.roundingAdjustment,\s*\n\s*user\?\.id,\s*\n\s*frozenAttempt\.isPendingPickup,\s*\n\s*idempotencyKey,\s*\n\s*frozenAttempt\.changeLegs\s*\n\s*\);/
    );
    assert.match(source, /changeLegs: normalizedChangeLegs,/);
  });
});
