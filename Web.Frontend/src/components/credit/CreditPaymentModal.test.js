// 14B/S1: la ruta de captura del abono CxC parsea "1.500"/"12.345,67" como miles y convierte
// al USD del contrato con el mismo helper puro que usa el modal.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import CreditPaymentModal, { resolveSinglePaymentUsd, resolveTypedPaymentEquivalent } from './CreditPaymentModal.jsx';
import { creditPaymentOriginTotals } from './creditLogic';

describe('CreditPaymentModal amount path [14B/S1]', () => {
  it('1. parses thousands formats in USD input', () => {
    assert.strictEqual(resolveSinglePaymentUsd('1.500', 'USD', 0), 1500);
    assert.strictEqual(resolveSinglePaymentUsd('12.345,67', 'USD', 0), 12345.67);
    assert.strictEqual(resolveSinglePaymentUsd('1,50', 'USD', 0), 1.5);
  });

  it('2. converts the parsed local amount with the day rate at the canonical 4dp', () => {
    assert.strictEqual(resolveSinglePaymentUsd('1.500', 'VES', 2), 750);
    assert.strictEqual(resolveSinglePaymentUsd('12.345,67', 'VES', 10), 1234.567);
  });

  it('3. returns 0 for blank/invalid input', () => {
    assert.strictEqual(resolveSinglePaymentUsd('', 'USD', 0), 0);
    assert.strictEqual(resolveSinglePaymentUsd('abc', 'USD', 0), 0);
  });

  it('4. keeps the local-origin leg exact and derives the remaining Bs.S from local totals', () => {
    const amountUSD = resolveSinglePaymentUsd('550,00', 'VES', 938.41, 19.5);
    const totals = creditPaymentOriginTotals([{ amountUSD, amountLocal: 550 }], 938.41, 19.5);

    assert.strictEqual(amountUSD, 0.5861); // pierna USD exacta 4dp, nunca el derivado 0,59
    assert.deepStrictEqual(totals, { totalUSD: 0.5861, totalBsS: 550, remainingBsS: 17749 });
    assert.notStrictEqual(totals.totalBsS, 553.66); // 0,59 × 938,41: reconstrucción prohibida
  });

  it('5. sums mixed legs by origin: local exact plus USD projection per leg', () => {
    const totals = creditPaymentOriginTotals(
      [
        { amountUSD: 10, amountLocal: 0 },
        { amountUSD: 0.3197, amountLocal: 300 },
      ],
      938.41,
      19.5
    );

    assert.strictEqual(totals.totalUSD, 10.3197);
    assert.strictEqual(totals.totalBsS, 9684.1);
    assert.strictEqual(totals.remainingBsS, 8614.9);
  });

  it('6. anchors the live equivalent to the typed amount, never to applied mixed totals', () => {
    assert.deepStrictEqual(
      resolveTypedPaymentEquivalent('550,00', 'VES', 938.41),
      { amountUSD: 0.5861, amountLocal: 550 }
    );
    assert.deepStrictEqual(
      resolveTypedPaymentEquivalent('19,50', 'USD', 938.41),
      { amountUSD: 19.5, amountLocal: 18299 }
    );
    assert.strictEqual(resolveTypedPaymentEquivalent('0,00', 'USD', 938.41), null);
    assert.strictEqual(resolveTypedPaymentEquivalent('0,00', 'VES', 938.41), null);
  });

  it('7. totals the local pocket leg by origin: exact 550 Bs.S and 0.5861 USD, never usd*tasa', () => {
    // Misma aritmética del bolsillo local del modal: 550 / 938,41 redondeado a 4dp.
    const pocketUsd = Math.round((550 / 938.41) * 10000) / 10000;
    const totals = creditPaymentOriginTotals([{ amountUSD: pocketUsd, amountLocal: 550 }], 938.41, 19.5);

    assert.strictEqual(pocketUsd, 0.5861);
    assert.strictEqual(totals.totalUSD, 0.5861);
    assert.strictEqual(totals.totalBsS, 550);
    assert.strictEqual(totals.remainingBsS, 17749);
    assert.notStrictEqual(totals.totalBsS, Math.round(0.59 * 938.41 * 100) / 100); // 553,66
  });

  it('8. renders the zero typed-equivalent indicator as ≈ 0,00, never the 0,59-derived pocket value', () => {
    const html = renderToString(React.createElement(CreditPaymentModal, {
      isOpen: true,
      customerId: 7,
      customerName: 'Ana Pérez',
      todayRate: 938.41,
      onClose: () => {},
    })).replace(/<!--[\s\S]*?-->/g, '');

    assert.match(html, /Equivalente USD/);
    assert.match(html, /≈ \$ 0,00/);
    assert.doesNotMatch(html, /0,59/);
    assert.doesNotMatch(html, /553,66/);
  });
});
