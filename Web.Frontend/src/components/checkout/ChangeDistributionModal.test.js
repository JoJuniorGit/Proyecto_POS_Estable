// Multi-leg Change (S1/S3/S4/S7): filtros de moneda del modal de vuelto, reparto multi-pierna
// USD + Bs.S, referencias obligatorias, decimales sin tope artificial y disparo auto vs manual.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import ChangeDistributionModal, {
  CHANGE_EXACT_TOLERANCE_BS_S,
  CHANGE_EXACT_TOLERANCE_USD,
  DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S,
  arePaymentsBsSOnly,
  buildChangeLegsPayload,
  convertChangeLegAmount,
  executeChangeDistributionSubmit,
  filterChangeMethods,
  parseChangeAmountText,
  removeChangeLeg,
  resolveChangeMethodCurrency,
  resolveChangeToleranceBsS,
  shouldOpenChangeDistribution,
  suggestChangeAmountText,
  summarizeChangeAssignment,
  validateChangeLeg,
} from './ChangeDistributionModal.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'ChangeDistributionModal.jsx'), 'utf-8');

const METHODS = [
  { id: 1, name: 'Efectivo Bs.S', isCash: true, currency: 'VES', isActive: true },
  { id: 2, name: 'Pago Móvil', isCash: false, currency: 'Bs.S', requiresReference: true, isActive: true },
  { id: 3, name: 'Efectivo USD', isCash: true, currency: 'USD', isActive: true },
  { id: 4, name: 'Zelle', isCash: false, currency: 'USD', requiresReference: true, isActive: true },
  { id: 5, name: 'Efectivo viejo USD', isCash: true, currency: 'USD', isActive: false },
  { id: 6, name: 'Pago Móvil eliminado', isCash: false, currency: 'VES', isDeleted: true },
];

const CASH_VES = METHODS[0];
const PAGO_MOVIL = METHODS[1];
const CASH_USD = METHODS[2];

function renderModal(overrides = {}) {
  return renderToString(
    <ChangeDistributionModal
      isOpen
      onClose={() => {}}
      onConfirm={() => {}}
      changeDueBsS={8460}
      changeDueUsd={1}
      exchangeRate={8460}
      methods={METHODS}
      payments={[{ methodId: 3, currency: 'USD', amountUsd: 10, amountBsS: 84600 }]}
      localCurrencyCode="VES"
      {...overrides}
    />
  ).replace(/<!-- -->/g, '');
}

describe('ChangeDistributionModal — currency filters (S3)', () => {
  const bssOnlyPayments = [{ methodId: 1, currency: 'VES', amountBsS: 500, amountUsd: 10 }];
  const mixedPayments = [
    { methodId: 1, currency: 'VES', amountBsS: 500, amountUsd: 10 },
    { methodId: 3, currency: 'USD', amountUsd: 5, amountBsS: 0 },
  ];

  it('1. Bs.S-only payments allow ONLY active local methods (cash + electronic, never USD)', () => {
    assert.strictEqual(arePaymentsBsSOnly(bssOnlyPayments, 'VES', METHODS), true);
    const methods = filterChangeMethods({ methods: METHODS, payments: bssOnlyPayments, localCurrencyCode: 'VES' });
    assert.deepStrictEqual(methods.map((method) => method.id), [1, 2]);
    assert.ok(methods.some((method) => method.name === 'Pago Móvil' && !method.isCash));
    assert.ok(!methods.some((method) => resolveChangeMethodCurrency(method) === 'USD'));
  });

  it('2. USD or mixed payments allow ALL active USD and Bs.S methods (cash + electronic)', () => {
    assert.strictEqual(arePaymentsBsSOnly(mixedPayments, 'VES', METHODS), false);
    const methods = filterChangeMethods({ methods: METHODS, payments: mixedPayments, localCurrencyCode: 'VES' });
    assert.deepStrictEqual(methods.map((method) => method.id), [1, 2, 3, 4]);
  });

  it('3. detects non-local tenders from explicit currency, method lookup and credit pocket', () => {
    assert.strictEqual(arePaymentsBsSOnly([{ customerCreditCurrency: 'USD', amountUsd: 3 }], 'VES', METHODS), false);
    assert.strictEqual(arePaymentsBsSOnly([{ methodId: 3, amountUsd: 5, amountBsS: 0 }], 'VES', METHODS), false);
    assert.strictEqual(arePaymentsBsSOnly([{ methodId: 2, amountBsS: 100, amountUsd: 2 }], 'VES', METHODS), true);
    assert.strictEqual(arePaymentsBsSOnly([{ currency: 'COP', amountBsS: 100 }], 'VES', []), false);
  });

  it('4. skips inactive or deleted methods even when their currency would be allowed', () => {
    const methods = filterChangeMethods({
      methods: METHODS,
      paymentsAreBsSOnly: false,
      localCurrencyCode: 'VES',
    });
    assert.ok(!methods.some((method) => method.id === 5 || method.id === 6));
    assert.ok(methods.every((method) => method.isActive !== false && method.isDeleted !== true));
  });
});

describe('ChangeDistributionModal — AllowForChange filter (S12/S17)', () => {
  const FLAGGED = [
    { id: 1, name: 'Efectivo Bs.S', isCash: true, currency: 'VES', isActive: true, allowForChange: true },
    { id: 2, name: 'Tarjeta', isCash: false, currency: 'VES', isActive: true, allowForChange: false },
    { id: 3, name: 'Legacy sin campo', isCash: false, currency: 'VES', isActive: true },
    { id: 4, name: 'Efectivo USD', isCash: true, currency: 'USD', isActive: true, allowForChange: true },
    { id: 5, name: 'Inactivo', isCash: false, currency: 'VES', isActive: false, allowForChange: true },
  ];

  it('1. excludes allowForChange:false and keeps methods without the field (legacy = true)', () => {
    const methods = filterChangeMethods({
      methods: FLAGGED,
      paymentsAreBsSOnly: true,
      localCurrencyCode: 'VES',
    });
    assert.deepStrictEqual(methods.map((method) => method.id), [1, 3]);
  });

  it('2. preserves the cash lock for physical methods alongside the new flag', () => {
    const methods = filterChangeMethods({
      methods: FLAGGED,
      paymentsAreBsSOnly: true,
      localCurrencyCode: 'VES',
      cashOperationsLocked: true,
    });
    assert.deepStrictEqual(methods.map((method) => method.id), [3]);
  });

  it('3. renders a clear empty state when no method can deliver change', () => {
    const html = renderModal({
      methods: [{ id: 9, name: 'Tarjeta', isCash: false, currency: 'VES', isActive: true, allowForChange: false }],
    });
    assert.match(html, /data-testid="chm-no-change-methods"/);
    assert.match(html, /Sin métodos habilitados para vueltos/);
    assert.doesNotMatch(html, /Tarjeta/);
  });

  it('4. hides the empty state when at least one method applies', () => {
    assert.doesNotMatch(renderModal(), /chm-no-change-methods/);
  });
});

describe('ChangeDistributionModal — trigger decision (S4/S7)', () => {
  it('1. Bs.S-only payments also open the modal when change is due', () => {
    assert.strictEqual(
      shouldOpenChangeDistribution({ hasChangeDue: true, autoEnabled: true, paymentsAreBsSOnly: true }),
      true
    );
  });

  it('2. USD/mixed payments always open the modal even with auto enabled', () => {
    assert.strictEqual(
      shouldOpenChangeDistribution({ hasChangeDue: true, autoEnabled: true, paymentsAreBsSOnly: false }),
      true
    );
  });

  it('3. auto disabled opens the modal for any payment currency', () => {
    assert.strictEqual(
      shouldOpenChangeDistribution({ hasChangeDue: true, autoEnabled: false, paymentsAreBsSOnly: true }),
      true
    );
    assert.strictEqual(
      shouldOpenChangeDistribution({ hasChangeDue: true, autoEnabled: false, paymentsAreBsSOnly: false }),
      true
    );
  });

  it('4. never opens when there is no change due', () => {
    assert.strictEqual(
      shouldOpenChangeDistribution({ hasChangeDue: false, autoEnabled: false, paymentsAreBsSOnly: false }),
      false
    );
  });
});

describe('ChangeDistributionModal — decimals and no artificial cap (S1)', () => {
  it('1. parses decimal input with comma or dot for local and USD amounts', () => {
    assert.deepStrictEqual(parseChangeAmountText('15,01'), { parsedCents: 1501, amount: 15.01, isValid: true });
    assert.deepStrictEqual(parseChangeAmountText('15.01'), { parsedCents: 1501, amount: 15.01, isValid: true });
    assert.strictEqual(parseChangeAmountText('1.500', { isUsd: true }).amount, 1.5);
    assert.strictEqual(parseChangeAmountText('12,50', { isUsd: true }).amount, 12.5);
    assert.strictEqual(parseChangeAmountText('', { isUsd: true }).isValid, false);
    assert.strictEqual(parseChangeAmountText('abc').isValid, false);
    assert.strictEqual(parseChangeAmountText('0').isValid, false);
  });

  it('2. accepts 2-decimal physical cash tenders and converts each leg currency', () => {
    const local = validateChangeLeg({
      method: CASH_VES,
      amountText: '15,01',
      exchangeRate: 50,
      remainingBsS: 100,
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(local.valid, true);
    assert.strictEqual(local.leg.amount, 15.01);
    assert.strictEqual(local.leg.amountBsS, 15.01);
    assert.strictEqual(local.leg.amountUsd, 0.3);
    assert.strictEqual(local.leg.currencyCode, 'VES');

    const usd = validateChangeLeg({
      method: CASH_USD,
      amountText: '5,50',
      exchangeRate: 50,
      remainingBsS: 1000,
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(usd.valid, true);
    assert.strictEqual(usd.leg.amount, 5.5);
    assert.strictEqual(usd.leg.amountUsd, 5.5);
    assert.strictEqual(usd.leg.amountBsS, 275);
    assert.strictEqual(usd.leg.currencyCode, 'USD');

    const converted = convertChangeLegAmount({ amount: 1, currencyCode: 'USD', exchangeRate: 8460 });
    assert.strictEqual(converted.amountBsS, 8460);
    assert.strictEqual(converted.amountUsd, 1);
  });

  it('3. $1 change at 8460 Bs.S per USD is allowed — no 1000 Bs.S cap', () => {
    assert.strictEqual(CHANGE_EXACT_TOLERANCE_BS_S, 0.01);
    assert.strictEqual(CHANGE_EXACT_TOLERANCE_USD, 0.01);
    assert.strictEqual(DEFAULT_CASH_BS_SETTLEMENT_TOLERANCE_BS_S, 1);
    const legResult = validateChangeLeg({
      method: CASH_VES,
      amountText: '8460',
      exchangeRate: 8460,
      remainingBsS: 8460,
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(legResult.valid, true);
    assert.strictEqual(legResult.leg.amountBsS, 8460);

    const summary = summarizeChangeAssignment({
      changeDueBsS: 8460,
      changeDueUsd: 1,
      exchangeRate: 8460,
      legs: [legResult.leg],
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(summary.remainingBsS, 0);
    assert.strictEqual(summary.canConfirm, true);
    assert.strictEqual(suggestChangeAmountText({ remainingBsS: 8460, currencyCode: 'VES', exchangeRate: 8460 }), '8460.00');
    assert.strictEqual(suggestChangeAmountText({ remainingBsS: 8460, currencyCode: 'USD', exchangeRate: 8460 }), '1.00');

    // $1 sale paid with $10 (change $9 = 76.140 Bs.S) is also accepted without any local cap.
    const largeLeg = validateChangeLeg({
      method: CASH_VES,
      amountText: '76140',
      exchangeRate: 8460,
      remainingBsS: 76140,
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(largeLeg.valid, true);
    assert.strictEqual(largeLeg.leg.amountBsS, 76140);
    const largeSummary = summarizeChangeAssignment({
      changeDueBsS: 76140,
      changeDueUsd: 9,
      exchangeRate: 8460,
      legs: [largeLeg.leg],
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(largeSummary.canConfirm, true);
    assert.strictEqual(largeSummary.remainingBsS, 0);
  });
});

describe('ChangeDistributionModal — multi-leg assignment, references and tolerance (S2/S7)', () => {
  it('1. assigns mixed USD + Bs.S legs, removes one and builds the ordered payload', () => {
    const usdLeg = validateChangeLeg({
      method: CASH_USD,
      amountText: '0,50',
      exchangeRate: 8460,
      remainingBsS: 8460,
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(usdLeg.valid, true);

    const firstSummary = summarizeChangeAssignment({
      changeDueBsS: 8460,
      changeDueUsd: 1,
      exchangeRate: 8460,
      legs: [{ ...usdLeg.leg, uid: 'leg-usd' }],
    });
    assert.strictEqual(firstSummary.assignedBsS, 4230);
    assert.strictEqual(firstSummary.remainingBsS, 4230);
    assert.strictEqual(firstSummary.canConfirm, false);

    const localLeg = validateChangeLeg({
      method: PAGO_MOVIL,
      amountText: '4230',
      reference: '  12345  ',
      exchangeRate: 8460,
      remainingBsS: firstSummary.remainingBsS,
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(localLeg.valid, true);
    assert.strictEqual(localLeg.leg.referenceNumber, '12345');

    const legs = [
      { ...usdLeg.leg, uid: 'leg-usd' },
      { ...localLeg.leg, uid: 'leg-local' },
    ];
    const fullSummary = summarizeChangeAssignment({
      changeDueBsS: 8460,
      changeDueUsd: 1,
      exchangeRate: 8460,
      legs,
    });
    assert.strictEqual(fullSummary.assignedBsS, 8460);
    assert.strictEqual(fullSummary.remainingBsS, 0);
    assert.strictEqual(fullSummary.canConfirm, true);

    assert.deepStrictEqual(buildChangeLegsPayload(legs), [
      { paymentMethodId: 3, amount: 0.5 },
      { paymentMethodId: 2, amount: 4230, referenceNumber: '12345' },
    ]);

    const remainingAfterRemove = removeChangeLeg(legs, 'leg-usd');
    assert.deepStrictEqual(remainingAfterRemove.map((leg) => leg.uid), ['leg-local']);
    const afterRemoveSummary = summarizeChangeAssignment({
      changeDueBsS: 8460,
      changeDueUsd: 1,
      exchangeRate: 8460,
      legs: remainingAfterRemove,
    });
    assert.strictEqual(afterRemoveSummary.remainingBsS, 4230);
    assert.strictEqual(afterRemoveSummary.canConfirm, false);
  });

  it('2. requires a valid trimmed reference strictly when requiresReference is true and clears it on switch', () => {
    const missing = validateChangeLeg({
      method: PAGO_MOVIL,
      amountText: '100',
      reference: '   ',
      exchangeRate: 50,
      remainingBsS: 500,
    });
    assert.strictEqual(missing.valid, false);
    assert.match(missing.error, /Pago Móvil/);
    assert.match(missing.error, /requiere un número de referencia/);

    const short = validateChangeLeg({
      method: PAGO_MOVIL,
      amountText: '100',
      reference: '1234',
      exchangeRate: 50,
      remainingBsS: 500,
    });
    assert.strictEqual(short.valid, false);
    assert.match(short.error, /5 dígitos/);

    const valid = validateChangeLeg({
      method: PAGO_MOVIL,
      amountText: '100',
      reference: '  12345  ',
      exchangeRate: 50,
      remainingBsS: 500,
    });
    assert.strictEqual(valid.valid, true);
    assert.strictEqual(valid.leg.referenceNumber, '12345');

    const optional = validateChangeLeg({
      method: CASH_VES,
      amountText: '100',
      reference: '   ',
      exchangeRate: 50,
      remainingBsS: 500,
    });
    assert.strictEqual(optional.valid, true);
    assert.strictEqual(optional.leg.referenceNumber, null);
    assert.deepStrictEqual(buildChangeLegsPayload([optional.leg]), [{ paymentMethodId: 1, amount: 100 }]);
    assert.strictEqual('referenceNumber' in buildChangeLegsPayload([optional.leg])[0], false);

    assert.match(source, /const requiresReference = Boolean\(selectedMethod\?\.requiresReference\);/);
    assert.match(source, /\{requiresReference && \(/);
    assert.match(source, /setSelectedMethodId\(event\.target\.value\);\s*\n\s*setReference\(''\);\s*\n\s*setError\(null\);/);
  });

  it('3. enforces 0.01 exact for electronic/USD legs and 1.00 Bs.S only for physical Bs.S cash', () => {
    const physicalLeg = { paymentMethodId: 1, currencyCode: 'VES', isCash: true, amount: 499 };
    const electronicLeg = { paymentMethodId: 2, currencyCode: 'VES', isCash: false, amount: 499.5 };

    assert.strictEqual(resolveChangeToleranceBsS({}), 0.01);
    assert.strictEqual(resolveChangeToleranceBsS({ legs: [physicalLeg], localCurrencyCode: 'VES' }), 1);
    assert.strictEqual(resolveChangeToleranceBsS({ legs: [electronicLeg], localCurrencyCode: 'VES' }), 0.01);
    assert.strictEqual(
      resolveChangeToleranceBsS({
        legs: [physicalLeg],
        localCurrencyCode: 'VES',
        cashBsSSettlementToleranceBsS: 2.5,
      }),
      2.5
    );

    const noLegs = summarizeChangeAssignment({
      changeDueBsS: 500,
      changeDueUsd: 10,
      exchangeRate: 50,
      legs: [],
    });
    assert.strictEqual(noLegs.canConfirm, false);
    assert.strictEqual(noLegs.isUnderAssigned, true);

    const physicalWithin = summarizeChangeAssignment({
      changeDueBsS: 500,
      changeDueUsd: 10,
      exchangeRate: 50,
      legs: [physicalLeg],
    });
    assert.strictEqual(physicalWithin.remainingBsS, 1);
    assert.strictEqual(physicalWithin.withinTolerance, true);
    assert.strictEqual(physicalWithin.canConfirm, true);

    const physicalUnder = summarizeChangeAssignment({
      changeDueBsS: 500,
      changeDueUsd: 10,
      exchangeRate: 50,
      legs: [{ ...physicalLeg, amount: 498.99 }],
    });
    assert.strictEqual(physicalUnder.remainingBsS, 1.01);
    assert.strictEqual(physicalUnder.withinTolerance, false);
    assert.strictEqual(physicalUnder.canConfirm, false);

    const electronicUnder = summarizeChangeAssignment({
      changeDueBsS: 500,
      changeDueUsd: 10,
      exchangeRate: 50,
      legs: [electronicLeg],
      changeShortfallToleranceBsS: 0,
      changeOverpaymentToleranceBsS: 0.5,
    });
    assert.strictEqual(electronicUnder.isUnderAssigned, true);
    assert.strictEqual(electronicUnder.canConfirm, false);

    const electronicOverWithin = summarizeChangeAssignment({
      changeDueBsS: 500,
      changeDueUsd: 10,
      exchangeRate: 50,
      legs: [{ ...electronicLeg, amount: 500.5 }],
      changeShortfallToleranceBsS: 0,
      changeOverpaymentToleranceBsS: 0.5,
    });
    assert.strictEqual(electronicOverWithin.isOverAssigned, false);
    assert.strictEqual(electronicOverWithin.canConfirm, true);
    assert.strictEqual(electronicOverWithin.diffBsS, 0.5);

    const electronicOverBeyond = summarizeChangeAssignment({
      changeDueBsS: 500,
      changeDueUsd: 10,
      exchangeRate: 50,
      legs: [{ ...electronicLeg, amount: 500.51 }],
      changeShortfallToleranceBsS: 0,
      changeOverpaymentToleranceBsS: 0.5,
    });
    assert.strictEqual(electronicOverBeyond.isOverAssigned, true);
    assert.strictEqual(electronicOverBeyond.canConfirm, false);

    const electronicExact = summarizeChangeAssignment({
      changeDueBsS: 500,
      changeDueUsd: 10,
      exchangeRate: 50,
      legs: [{ ...electronicLeg, amount: 499.99 }],
      changeShortfallToleranceBsS: 0.01,
      changeOverpaymentToleranceBsS: 0,
    });
    assert.strictEqual(electronicExact.canConfirm, true);

    const overBeyond = validateChangeLeg({
      method: CASH_VES,
      amountText: '100.02',
      exchangeRate: 50,
      remainingBsS: 100,
      localCurrencyCode: 'VES',
      changeOverpaymentToleranceBsS: 0.01,
    });
    assert.strictEqual(overBeyond.valid, false);
    assert.match(overBeyond.error, /supera el vuelto restante/);

    const overWithin = validateChangeLeg({
      method: CASH_VES,
      amountText: '100.01',
      exchangeRate: 50,
      remainingBsS: 100,
      localCurrencyCode: 'VES',
      changeOverpaymentToleranceBsS: 0.01,
    });
    assert.strictEqual(overWithin.valid, true);
  });
});

describe('ChangeDistributionModal — SSR render (S7)', () => {
  it('1. shows metrics, filtered methods for a Bs.S-only sale and disables confirm without legs', () => {
    const html = renderModal({
      payments: [{ methodId: 1, currency: 'VES', amountBsS: 8460, amountUsd: 1 }],
    });

    assert.match(html, /role="dialog"/);
    assert.match(html, /aria-modal="true"/);
    assert.match(html, /Distribuir vuelto/);
    assert.match(html, /Asigne cómo se entrega el vuelto antes de finalizar el cobro\./);
    assert.match(html, /Entregas de vuelto/);
    assert.match(html, /role="progressbar"/);
    assert.match(html, /Total vuelto/);
    assert.match(html, /Asignado/);
    assert.match(html, /Restante/);
    assert.match(html, /Efectivo Bs\.S/);
    assert.match(html, /Pago Móvil/);
    assert.doesNotMatch(html, /Efectivo USD/);
    assert.doesNotMatch(html, /Zelle/);
    assert.match(html, /\+ Agregar/);
    assert.match(html, /Cancelar/);
    assert.match(html, /<button[^>]*chm-confirm-btn[^>]*disabled[^>]*>Confirmar vuelto y finalizar<\/button>/);
    assert.match(source, /buildChangeLegsPayload\(legs\)/);
  });

  it('2. shows USD and Bs.S active methods for a USD/mixed sale', () => {
    const html = renderModal();

    assert.match(html, /Efectivo Bs\.S/);
    assert.match(html, /Pago Móvil/);
    assert.match(html, /Efectivo USD/);
    assert.match(html, /Zelle/);
    assert.doesNotMatch(html, /Efectivo viejo USD/);
    assert.doesNotMatch(html, /Pago Móvil eliminado/);
  });
});

describe('ChangeDistributionModal — persistencia ante errores y tasa de 4 decimales', () => {
  const LEGS = [
    { paymentMethodId: 3, amount: 50, currencyCode: 'USD' },
    { paymentMethodId: 1, amount: 33158.26, currencyCode: 'VES' },
  ];

  it('1. un rechazo (400/409/423/red) no dispara onSuccess, expone el error exacto y conserva los tramos', async () => {
    for (const message of ['409: sesión en conflicto', '423: operaciones bloqueadas', 'Failed to fetch']) {
      const states = [];
      let closed = false;
      const result = await executeChangeDistributionSubmit({
        onConfirm: async () => { throw new Error(message); },
        legs: LEGS,
        canConfirm: true,
        onSubmittingChange: (value) => states.push(['submitting', value]),
        onSubmitError: (value) => states.push(['error', value]),
        onSuccess: () => { closed = true; },
      });
      assert.deepStrictEqual(result, { ok: false, error: message });
      assert.strictEqual(closed, false);
      assert.deepStrictEqual(states.at(-1), ['submitting', false]);
      assert.deepStrictEqual(states.filter(([kind]) => kind === 'error').at(-1), ['error', message]);
      assert.strictEqual(LEGS.length, 2);
    }
  });

  it('2. el segundo intento exitoso cierra el modal y limpia el error', async () => {
    let attempts = 0;
    let closed = false;
    const errors = [];
    const run = () => executeChangeDistributionSubmit({
      onConfirm: async () => { if (++attempts === 1) throw new Error('400: rechazo'); },
      legs: LEGS,
      canConfirm: true,
      onSubmitError: (value) => errors.push(value),
      onSuccess: () => { closed = true; },
    });
    assert.strictEqual((await run()).ok, false);
    assert.strictEqual(closed, false);
    assert.strictEqual((await run()).ok, true);
    assert.strictEqual(closed, true);
    assert.strictEqual(errors.at(-1), null);
  });

  it('3. tasa 947.3788: $50 USD + Restante exacto en Bs.S cuadra con diferencia 0.00', () => {
    const rate = 947.3788;
    const changeDueBsS = 80527.2;
    const usdLeg = validateChangeLeg({
      method: METHODS[2],
      amountText: '50',
      reference: '',
      exchangeRate: rate,
      remainingBsS: changeDueBsS,
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(usdLeg.valid, true);
    const afterUsd = summarizeChangeAssignment({
      changeDueBsS, changeDueUsd: 85, exchangeRate: rate, legs: [usdLeg.leg], localCurrencyCode: 'VES',
    });
    const bsLeg = validateChangeLeg({
      method: CASH_VES,
      amountText: String(afterUsd.remainingBsS),
      reference: '',
      exchangeRate: rate,
      remainingBsS: afterUsd.remainingBsS,
      localCurrencyCode: 'VES',
    });
    assert.strictEqual(bsLeg.valid, true);
    const done = summarizeChangeAssignment({
      changeDueBsS, changeDueUsd: 85, exchangeRate: rate, legs: [usdLeg.leg, bsLeg.leg], localCurrencyCode: 'VES',
    });
    assert.strictEqual(done.remainingBsS, 0);
    assert.strictEqual(done.canConfirm, true);
  });
});
