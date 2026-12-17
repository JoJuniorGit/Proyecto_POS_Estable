import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  buildCheckoutPreviewRequest,
  computeCheckoutGate,
  isUsdCheckoutPayment,
  mapCheckoutPaymentToPayload,
  resolvePreviewFailureError,
} from './CheckoutModal.jsx';
import { buildPaymentFormEntry, resolvePaymentMethodCurrencyMode } from './PaymentForm.jsx';
import { ApiError } from '../../services/api.js';
import { resolveCreditPocketProfile } from '../credit/creditLogic.js';

const baseGateInput = {
  preview: { isFullyPaid: true, roundingAdjustment: 0.35 },
  previewSignature: 'sig-a',
  currentSignature: 'sig-a',
  previewFailed: false,
  hasValidPayments: true,
  isOverrideSale: false,
  isDefaultCust: false,
  isPendingPickup: false,
};

describe('CheckoutModal preview gate [8.5-WEB1]', () => {
  it('1. No preview -> finalize blocked and no fiscal adjustment fallback', () => {
    const gate = computeCheckoutGate({ ...baseGateInput, preview: null, previewSignature: null });

    assert.strictEqual(gate.isPreviewFresh, false);
    assert.strictEqual(gate.isFullLiquidation, false);
    assert.strictEqual(gate.canFinalize, false);
    assert.strictEqual(gate.roundingAdjustment, null);
  });

  it('2. Stale preview signature (payments mutated after request) -> blocked', () => {
    const gate = computeCheckoutGate({ ...baseGateInput, previewSignature: 'sig-old', currentSignature: 'sig-new' });

    assert.strictEqual(gate.isPreviewFresh, false);
    assert.strictEqual(gate.isFullLiquidation, false);
    assert.strictEqual(gate.canFinalize, false);
    assert.strictEqual(gate.roundingAdjustment, null);
  });

  it('3. Preview failed -> blocked even with matching signature', () => {
    const gate = computeCheckoutGate({ ...baseGateInput, previewFailed: true });

    assert.strictEqual(gate.canFinalize, false);
    assert.strictEqual(gate.roundingAdjustment, null);
  });

  it('4. Matching preview + full liquidation -> enabled with authoritative rounding adjustment', () => {
    const gate = computeCheckoutGate(baseGateInput);

    assert.strictEqual(gate.isPreviewFresh, true);
    assert.strictEqual(gate.isFullLiquidation, true);
    assert.strictEqual(gate.canFinalize, true);
    assert.strictEqual(gate.roundingAdjustment, 0.35);
  });

  it('5. Matching preview + not fully paid on a normal sale -> blocked', () => {
    const gate = computeCheckoutGate({ ...baseGateInput, preview: { isFullyPaid: false, roundingAdjustment: 0 } });

    assert.strictEqual(gate.isPreviewFresh, true);
    assert.strictEqual(gate.canFinalize, false);
  });

  it('6. Matching preview + partial advance on an open account -> enabled', () => {
    const gate = computeCheckoutGate({
      ...baseGateInput,
      isOverrideSale: true,
      preview: { isFullyPaid: false, roundingAdjustment: 0 },
    });

    assert.strictEqual(gate.canFinalize, true);
  });

  it('7. Custody pickup requires full liquidation and a real customer', () => {
    const withoutCustomer = computeCheckoutGate({ ...baseGateInput, isPendingPickup: true, isDefaultCust: true });
    assert.strictEqual(withoutCustomer.canFinalize, false);
    assert.strictEqual(withoutCustomer.isCustodyAllowed, false);

    const allowed = computeCheckoutGate({ ...baseGateInput, isPendingPickup: true, isDefaultCust: false });
    assert.strictEqual(allowed.isCustodyAllowed, true);
    assert.strictEqual(allowed.canFinalize, true);
  });

  it('8. buildCheckoutPreviewRequest merges previous payments (open account) with current payments', () => {
    const request = buildCheckoutPreviewRequest({
      saleId: 42,
      exchangeRate: 50,
      payments: [{ methodId: 1, amountUsd: 10, amountBsS: 500, reference: 'REF-1' }],
      overrideSale: { payments: [{ paymentMethodId: 2, amount: 3, amountBsS: 150 }] },
    });

    assert.strictEqual(request.saleId, 42);
    assert.strictEqual(request.exchangeRate, 50);
    assert.deepStrictEqual(request.payments, [
      { paymentMethodId: 2, amount: 3, amountBsS: 150 },
      { paymentMethodId: 1, amount: 0, amountBsS: 500, amountLocal: 500, referenceNumber: 'REF-1' },
    ]);
  });

  it('9. The preview signature changes whenever payments change (invalidation)', () => {
    const build = (amountUsd) => JSON.stringify(buildCheckoutPreviewRequest({
      saleId: 1,
      exchangeRate: 50,
      payments: [{ methodId: 1, amountUsd, amountBsS: amountUsd * 50 }],
      overrideSale: null,
    }));

    assert.notStrictEqual(build(10), build(20));
    assert.strictEqual(build(10), build(10));
  });

  it('10. Local and USD payments captured at rate 700 send only their native leg when completed at rate 720', () => {
    const dualUsdVes = {
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      primaryCurrencySymbol: '$',
      secondaryCurrencyCode: 'VES',
      secondaryCurrencySymbol: 'Bs.S',
    };

    const localMethod = { id: 2, name: 'Pago Móvil', isCash: false, currency: 'VES' };
    const usdMethod = { id: 3, name: 'Zelle USD', isCash: false, currency: 'USD' };

    assert.strictEqual(resolvePaymentMethodCurrencyMode(localMethod, dualUsdVes).isUsdMethod, false);
    assert.strictEqual(resolvePaymentMethodCurrencyMode(usdMethod, dualUsdVes).isUsdMethod, true);

    const localEntry = buildPaymentFormEntry({
      selectedMethod: localMethod,
      parsedCents: 700000, // 7000.00 Bs.S at rate 700
      exchangeRate: 700,
      reference: 'PM-700',
      profile: dualUsdVes,
      uid: 'local-1',
    });
    const usdEntry = buildPaymentFormEntry({
      selectedMethod: usdMethod,
      parsedCents: 1000, // $10.00 USD at rate 700
      exchangeRate: 700,
      reference: 'ZL-700',
      profile: dualUsdVes,
      uid: 'usd-1',
    });

    assert.strictEqual(localEntry.currency, 'VES');
    assert.strictEqual(usdEntry.currency, 'USD');
    assert.strictEqual(isUsdCheckoutPayment(localEntry), false);
    assert.strictEqual(isUsdCheckoutPayment(usdEntry), true);

    // Rate updates from 700 to 720 before preview/finalization: only native legs cross the wire.
    const previewAt720 = buildCheckoutPreviewRequest({
      saleId: 91,
      exchangeRate: 720,
      payments: [localEntry, usdEntry],
      overrideSale: null,
    });

    assert.deepStrictEqual(previewAt720.payments, [
      { paymentMethodId: 2, amount: 0, amountBsS: 7000, amountLocal: 7000, referenceNumber: 'PM-700' },
      { paymentMethodId: 3, amount: 10, amountBsS: 0, amountLocal: 0, referenceNumber: 'ZL-700' },
    ]);
  });

  it('11. HTTP 400/422 preview errors surface the real server validation message instead of connection error', () => {
    const err400 = new ApiError('La tasa de cambio 2000 fue rechazada.', 400, {
      message: 'La tasa de cambio 2000 fue rechazada.',
    });
    assert.deepStrictEqual(resolvePreviewFailureError(err400), {
      isBusinessError: true,
      message: 'La tasa de cambio 2000 fue rechazada.',
    });

    const err422 = new ApiError('Error 422: Unprocessable Entity', 422, {
      errors: { payments: ['El monto excede el saldo permitido.'] },
    });
    assert.deepStrictEqual(resolvePreviewFailureError(err422), {
      isBusinessError: true,
      message: 'El monto excede el saldo permitido.',
    });

    const networkErr = new ApiError('Conexión interrumpida', 0, null);
    networkErr.isNetworkError = true;
    assert.deepStrictEqual(resolvePreviewFailureError(networkErr), {
      isBusinessError: false,
      message: null,
    });

    const __dirname = path.dirname(fileURLToPath(import.meta.url));
    const source = fs.readFileSync(path.resolve(__dirname, 'CheckoutModal.jsx'), 'utf-8');
    assert.match(source, /const\s*\{\s*message\s*\}\s*=\s*resolvePreviewFailureError\(err\)/);
    assert.match(source, /const previewBusinessError = previewFailed && previewError \? previewError : null;/);
    assert.match(source, /const displayError = error \|\| pendingPickupError \|\| previewBusinessError;/);
  });

  it('12. Dual USD/COP customer credit pocket sends customerCreditCurrency COP with local leg only', () => {
    const pocket = resolveCreditPocketProfile(
      {
        isDual: true,
        primaryCurrencyCode: 'USD',
        primaryCurrencySymbol: '$',
        localCurrencyCode: 'COP',
        localCurrencySymbol: 'COP',
      },
      {
        mode: 'Dual',
        primaryCurrencyCode: 'USD',
        primaryCurrencySymbol: '$',
        secondaryCurrencyCode: 'COP',
        secondaryCurrencySymbol: 'COP',
      }
    );

    const payload = mapCheckoutPaymentToPayload({
      isCustomerCredit: true,
      customerCreditCurrency: pocket.localCurrencyCode,
      methodId: 0,
      amountUsd: 5,
      amountBsS: 20000,
      reference: null,
    });

    assert.deepStrictEqual(payload, {
      paymentMethodId: 0,
      customerCreditCurrency: 'COP',
      amount: 0,
      amountBsS: 20000,
      amountLocal: 20000,
      referenceNumber: null,
    });
  });

  it('14. physical cash decimal tenders are accepted and keep the native leg in the preview request', () => {
    const dualUsdVes = {
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      primaryCurrencySymbol: '$',
      secondaryCurrencyCode: 'VES',
      secondaryCurrencySymbol: 'Bs.S',
    };
    const cashMethod = { id: 1, name: 'Efectivo Bs.S', isCash: true, currency: 'VES' };
    const entry = buildPaymentFormEntry({
      selectedMethod: cashMethod,
      parsedCents: 1501,
      exchangeRate: 50,
      profile: dualUsdVes,
      uid: 'cash-dec-1',
    });

    assert.strictEqual(entry.amountBsS, 15.01);
    assert.strictEqual(entry.currency, 'VES');

    const previewRequest = buildCheckoutPreviewRequest({
      saleId: 7,
      exchangeRate: 50,
      payments: [entry],
      overrideSale: null,
    });

    assert.deepStrictEqual(previewRequest.payments, [
      { paymentMethodId: 1, amount: 0, amountBsS: 15.01, amountLocal: 15.01, referenceNumber: null },
    ]);
  });

  it('13. trims padded references and maps blank references to null before posting', () => {
    const padded = mapCheckoutPaymentToPayload({
      methodId: 2,
      amountUsd: 0,
      amountBsS: 500,
      reference: '  REF-123  ',
    });
    const blank = mapCheckoutPaymentToPayload({
      methodId: 2,
      amountUsd: 0,
      amountBsS: 500,
      reference: '   ',
    });

    assert.strictEqual(padded.referenceNumber, 'REF-123');
    assert.strictEqual(blank.referenceNumber, null);
  });
});
