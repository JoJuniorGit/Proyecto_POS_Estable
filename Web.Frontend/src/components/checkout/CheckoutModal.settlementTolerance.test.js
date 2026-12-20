// Block A Web UX: physical Bs.S rounding residual renders as a neutral adjustment badge instead
// of a red remaining-balance warning next to an enabled finalize button.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import { CheckoutBalanceCard, computeCheckoutGate } from './CheckoutModal.jsx';

const formatPrimaryUsd = (amount) => `$ ${Number(amount).toFixed(2).replace('.', ',')}`;
const formatSecondaryBs = (amount) => `Bs.S ${Number(amount).toFixed(2).replace('.', ',')}`;

function renderBalanceCard(overrides = {}) {
  return renderToString(
    <CheckoutBalanceCard
      displayTotalBsS={763}
      effectiveTotalUsd={0.81}
      paidBsS={762}
      paidUsd={0.81}
      remainingBsS={0}
      effectiveRemainingUsd={0}
      hasRemaining={false}
      changeDueBsS={0}
      changeDueUsd={0}
      hasChangeDue={false}
      isFullyPaid
      roundingAdjustment={-1}
      cashBsSSettlementToleranceBsS={1}
      isDual
      primaryCurrencyCode="USD"
      formatPrimary={formatPrimaryUsd}
      formatSecondary={formatSecondaryBs}
      {...overrides}
    />
  ).replace(/<!-- -->/g, '');
}

describe('Checkout settlement tolerance UX (Block A)', () => {
  it('1. physical Bs.S rounding residual renders neutral adjustment badge, not red remaining warning', () => {
    const html = renderBalanceCard({
      paidBsS: 762.5,
      remainingBsS: 0.5,
      hasRemaining: true,
      roundingAdjustment: -0.5,
    });

    assert.match(html, /Ajuste por impago tolerado: -Bs\.S 0,50/);
    assert.match(html, /data-testid="checkout-cash-rounding-adjustment"/);
    assert.doesNotMatch(html, /chk-tone-danger/);
    assert.doesNotMatch(html, /Restante tras cobro<\/span><div class="chk-balance-values chk-tone-danger"/);
  });

  it('1b. overpayment retained without change renders neutral positive adjustment badge using saleOverpaymentToleranceBsS', () => {
    const html = renderBalanceCard({
      paidBsS: 764.5,
      remainingBsS: 0,
      hasRemaining: false,
      roundingAdjustment: 1.5,
      saleUnderpaymentToleranceBsS: 0.5,
      saleOverpaymentToleranceBsS: 2.0,
    });

    assert.match(html, /Sobrepago retenido \(sin vuelto\): \+Bs\.S 1,50/);
    assert.match(html, /data-testid="checkout-cash-rounding-adjustment"/);
  });

  it('2. electronic shortfall (not fully paid) keeps the red remaining banner and no rounding badge', () => {
    const html = renderBalanceCard({
      isFullyPaid: false,
      roundingAdjustment: 0,
      paidBsS: 762.5,
      remainingBsS: 0.5,
      hasRemaining: true,
    });

    assert.match(html, /chk-tone-danger/);
    assert.doesNotMatch(html, /checkout-cash-rounding-adjustment/);
    assert.doesNotMatch(html, /Ajuste por impago tolerado:/);
  });

  it('3. adjustment beyond the physical cash tolerance is not shown as a valid rounding badge', () => {
    const html = renderBalanceCard({
      roundingAdjustment: -2,
      remainingBsS: 2,
      hasRemaining: true,
    });

    assert.doesNotMatch(html, /checkout-cash-rounding-adjustment/);
    assert.match(html, /chk-tone-danger/);
  });

  it('4. preview gate finalizes only when server marks isFullyPaid (strict coverage)', () => {
    const base = {
      previewSignature: 'sig',
      currentSignature: 'sig',
      previewFailed: false,
      hasValidPayments: true,
      isOverrideSale: false,
      isDefaultCust: false,
      isPendingPickup: false,
    };
    const rejected = computeCheckoutGate({
      ...base,
      preview: { isFullyPaid: false, roundingAdjustment: -0.5 },
    });
    assert.strictEqual(rejected.canFinalize, false);

    const accepted = computeCheckoutGate({
      ...base,
      preview: { isFullyPaid: true, roundingAdjustment: -0.5 },
    });
    assert.strictEqual(accepted.canFinalize, true);
    assert.strictEqual(accepted.roundingAdjustment, -0.5);
  });
});
