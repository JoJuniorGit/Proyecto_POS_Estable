// 14B/S3: el abono parcial de Pedidos Guardados conserva la moneda del saldo a favor y el
// monto primario, en paridad con CheckoutModal.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { buildPendingAbonoPayments } from './PendingOrdersPage.jsx';

describe('PendingOrdersPage partial-payment mapping [14B/S3]', () => {
  it('1. keeps customerCreditCurrency and emits amountUSD for a credit-balance payment', () => {
    const [mapped] = buildPendingAbonoPayments([
      {
        paymentMethodId: 0,
        customerCreditCurrency: 'USD',
        amount: 20,
        amountBsS: 730,
        referenceNumber: null,
      },
    ], 36.5);

    assert.strictEqual(mapped.paymentMethodId, 0);
    assert.strictEqual(mapped.customerCreditCurrency, 'USD');
    assert.strictEqual(mapped.amountUSD, 20);
    assert.ok(!('amount' in mapped));
    assert.strictEqual(mapped.amountBsS, 730);
    assert.strictEqual(mapped.exchangeRate, 36.5);
  });

  it('2. keeps the local currency variant and prefers explicit amountUSD over amount', () => {
    const [mapped] = buildPendingAbonoPayments([
      { paymentMethodId: 0, customerCreditCurrency: 'VES', amountUSD: 25, amount: 20, amountBsS: 730 },
    ], 36.5);

    assert.strictEqual(mapped.customerCreditCurrency, 'VES');
    assert.strictEqual(mapped.amountUSD, 25);
    assert.ok(!('amount' in mapped));
    assert.strictEqual(mapped.amountBsS, 730);
  });

  it('3. omits the credit currency for regular payments and applies safe defaults', () => {
    const [mapped] = buildPendingAbonoPayments([
      { paymentMethodId: 3, amountLocal: 99.5, referenceNumber: 'REF-1' },
    ], 40);

    assert.ok(!('customerCreditCurrency' in mapped));
    assert.strictEqual(mapped.amountUSD, 0);
    assert.ok(!('amount' in mapped));
    assert.strictEqual(mapped.amountBsS, 99.5);
    assert.strictEqual(mapped.referenceNumber, 'REF-1');
    assert.strictEqual(mapped.exchangeRate, 40);
  });

  it('4. tolerates null payment lists', () => {
    assert.deepStrictEqual(buildPendingAbonoPayments(null, 10), []);
  });

  it('5. trims padded references and maps blank references to null for deterministic partial payments', () => {
    const [padded] = buildPendingAbonoPayments([
      { paymentMethodId: 3, amountLocal: 99.5, referenceNumber: '  REF-123  ' },
    ], 40);
    const [blank] = buildPendingAbonoPayments([
      { paymentMethodId: 3, amountLocal: 99.5, referenceNumber: '   ' },
    ], 40);

    assert.strictEqual(padded.referenceNumber, 'REF-123');
    assert.strictEqual(blank.referenceNumber, null);
  });
});
