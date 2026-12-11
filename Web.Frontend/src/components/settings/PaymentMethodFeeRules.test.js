// F4-WU2 (Paso 14): tarjeta Admin-only de reglas de comisión dentro de "Métodos de Pago y Caja".
// El runner no tiene DOM: la visibilidad por rol, la tabla y las reglas de validación se cubren
// con SSR y con las funciones puras exportadas por el componente.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { readFileSync } from 'node:fs';
import { renderToString } from 'react-dom/server';
import React from 'react';
import PaymentMethodFeeRules, {
  FEE_TYPE_OPTIONS,
  PaymentMethodFeeRulesTable,
  buildFeeRulePayload,
  buildFeeRuleSavePlan,
  canManageFeeRules,
  collectFeeRuleErrors,
  createDoubleSubmitGuard,
  formatFeeRuleDate,
  formatFeeRuleValue,
  sanitizeDecimalInput,
  showFeeFixedAmount,
  showFeePercentage,
  validateFeeRuleForm,
} from './PaymentMethodFeeRules.jsx';
import { AuthProvider } from '../../context/AuthContext';

let profile = null;

globalThis.sessionStorage = {
  getItem: () => (profile ? JSON.stringify(profile) : null),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

const METHODS = [
  { id: 4, name: 'Punto de Venta', isCash: false, isDeleted: false },
  { id: 5, name: 'Pago Móvil', isCash: false, isDeleted: false },
  { id: 6, name: 'Efectivo Bs.S', isCash: true, isDeleted: false },
];

const feeRulesSource = readFileSync(
  new URL('./PaymentMethodFeeRules.jsx', import.meta.url),
  'utf8'
);

const VALID_FORM = {
  paymentMethodName: 'Punto de Venta',
  feeType: 0,
  percentage: '1,5',
  fixedAmount: '',
  currencyCode: 'USD',
  effectiveFrom: '2026-11-01',
  effectiveTo: '',
  isActive: true,
};

const RULES = [
  {
    id: 1,
    paymentMethodId: 4,
    paymentMethodName: 'Punto de Venta',
    feeType: 0,
    percentage: 2.7,
    fixedAmount: null,
    currencyCode: 'Bs.S',
    effectiveFromUtc: '2026-01-01T00:00:00Z',
    effectiveToUtc: null,
    isActive: true,
  },
  {
    id: 2,
    paymentMethodId: 5,
    paymentMethodName: 'Zelle',
    feeType: 1,
    percentage: null,
    fixedAmount: 1,
    currencyCode: 'USD',
    effectiveFromUtc: '2026-02-01T00:00:00Z',
    effectiveToUtc: '2026-12-31T00:00:00Z',
    isActive: false,
  },
];

function renderCard(role) {
  profile = role === undefined ? null : { id: 1, name: 'Test User', cedula: 'V-1', role };
  return renderToString(
    <AuthProvider>
      <PaymentMethodFeeRules methods={METHODS} />
    </AuthProvider>
  );
}

describe('PaymentMethodFeeRules — Admin-only visibility', () => {
  it('1. only Admin can manage fee rules (canonical and numeric aliases)', () => {
    assert.strictEqual(canManageFeeRules('Admin'), true);
    assert.strictEqual(canManageFeeRules('admin'), true);
    assert.strictEqual(canManageFeeRules(3), true);
    assert.strictEqual(canManageFeeRules('Manager'), false);
    assert.strictEqual(canManageFeeRules(2), false);
    assert.strictEqual(canManageFeeRules('Cashier'), false);
    assert.strictEqual(canManageFeeRules(1), false);
    assert.strictEqual(canManageFeeRules(null), false);
  });

  it('2. Admin sees the card, the free-text method input and its mutation controls', () => {
    const html = renderCard('Admin');

    assert.match(html, /Comisiones de Medios de Pago/);
    assert.match(html, /Costo del negocio por cobros electrónicos/);
    assert.match(html, /Nueva Regla/);
    assert.match(html, /Método/);
    assert.match(html, /Tipo/);
    assert.match(html, /Valor/);
    assert.match(html, /Moneda/);
    assert.match(html, /Estado/);
    assert.match(html, /Acciones/);
  });

  it('3. Manager and Cashier never see the card or mutation controls', () => {
    for (const role of ['Manager', 2, 'Cashier', 1]) {
      const html = renderCard(role);
      assert.doesNotMatch(html, /Comisiones de Medios de Pago/, `${role} must not see the card`);
      assert.doesNotMatch(html, /Nueva Regla/, `${role} must not see mutation controls`);
    }
  });
});

describe('PaymentMethodFeeRules — numeric and date validation', () => {
  it('4. accepts a valid percentage rule', () => {
    assert.strictEqual(validateFeeRuleForm(VALID_FORM), null);
  });

  it('5. sanitizes typed values to digits plus one decimal separator (max 2 decimals)', () => {
    assert.strictEqual(sanitizeDecimalInput('12a,3 4-'), '12,34');
    assert.strictEqual(sanitizeDecimalInput('1,234'), '1,23');
    assert.strictEqual(sanitizeDecimalInput('abc'), '');
    assert.strictEqual(sanitizeDecimalInput('-0,5'), '0,5');
    assert.strictEqual(sanitizeDecimalInput('2.7'), '2.7');
  });

  it('6. rejects a percentage outside (0, 100]', () => {
    assert.match(
      validateFeeRuleForm({ ...VALID_FORM, percentage: '0' }),
      /El porcentaje de comisión debe ser mayor que cero y menor o igual a 100\./
    );
    assert.match(
      validateFeeRuleForm({ ...VALID_FORM, percentage: '100,01' }),
      /El porcentaje de comisión debe ser mayor que cero y menor o igual a 100\./
    );
  });

  it('7. rejects invalid fixed amounts per fee type', () => {
    assert.match(
      validateFeeRuleForm({ ...VALID_FORM, feeType: 1, percentage: '', fixedAmount: '0' }),
      /El monto fijo de comisión debe ser mayor que cero\./
    );
    assert.match(
      validateFeeRuleForm({ ...VALID_FORM, feeType: 2, fixedAmount: '-1' }),
      /El monto fijo de comisión no puede ser negativo\./
    );
  });

  it('8. rejects inverted ranges but accepts equal start and end dates', () => {
    assert.strictEqual(
      validateFeeRuleForm({ ...VALID_FORM, effectiveTo: '2026-11-01' }),
      null
    );
    assert.match(
      validateFeeRuleForm({ ...VALID_FORM, effectiveTo: '2026-10-31' }),
      /La fecha de fin de vigencia debe ser posterior o igual a la fecha de inicio\./
    );
  });

  it('9. rejects missing method names and enforces 2–80 characters', () => {
    assert.match(
      validateFeeRuleForm({ ...VALID_FORM, paymentMethodName: '  ' }),
      /Escriba o seleccione un método de pago/
    );
    assert.match(
      validateFeeRuleForm({ ...VALID_FORM, paymentMethodName: 'a' }),
      /entre 2 y 80 caracteres/
    );
    assert.strictEqual(
      validateFeeRuleForm({ ...VALID_FORM, paymentMethodName: 'x'.repeat(80) }),
      null
    );
    assert.match(
      validateFeeRuleForm({ ...VALID_FORM, paymentMethodName: 'x'.repeat(81) }),
      /entre 2 y 80 caracteres/
    );
  });

  it('10. ignores the method name while editing an existing rule', () => {
    assert.strictEqual(
      validateFeeRuleForm(
        { ...VALID_FORM, paymentMethodName: '' },
        { requirePaymentMethod: false }
      ),
      null
    );
  });

  it('11. exposes the field that owns each validation error', () => {
    const errors = collectFeeRuleErrors({
      ...VALID_FORM,
      paymentMethodName: '',
      effectiveTo: '2026-10-31',
      percentage: '150',
    });

    assert.match(errors.paymentMethodName, /Escriba o seleccione un método de pago/);
    assert.match(errors.effectiveTo, /posterior o igual/);
    assert.match(errors.percentage, /mayor que cero y menor o igual a 100/);
    assert.deepStrictEqual(collectFeeRuleErrors(VALID_FORM), {});
  });

  it('12. exposes the conditional fields per fee type', () => {
    assert.strictEqual(showFeePercentage(0), true);
    assert.strictEqual(showFeePercentage(1), false);
    assert.strictEqual(showFeePercentage(2), true);
    assert.strictEqual(showFeeFixedAmount(0), false);
    assert.strictEqual(showFeeFixedAmount(1), true);
    assert.strictEqual(showFeeFixedAmount(2), true);
    assert.strictEqual(FEE_TYPE_OPTIONS.length, 3);
  });
});

describe('PaymentMethodFeeRules — payloads and display', () => {
  it('13. builds the create payload with the payment method and UTC dates', () => {
    const payload = buildFeeRulePayload(
      { ...VALID_FORM, feeType: 2, percentage: '1,5', fixedAmount: '0,30' },
      { includePaymentMethod: true, paymentMethodId: 4 }
    );

    assert.deepStrictEqual(payload, {
      paymentMethodId: 4,
      feeType: 2,
      percentage: 1.5,
      fixedAmount: 0.3,
      currencyCode: 'USD',
      effectiveFromUtc: '2026-11-01T00:00:00.000Z',
      effectiveToUtc: null,
      isActive: true,
    });
  });

  it('14. builds the update payload without a payment method id', () => {
    const payload = buildFeeRulePayload(VALID_FORM, { includePaymentMethod: false });

    assert.strictEqual('paymentMethodId' in payload, false);
    assert.strictEqual(payload.percentage, 1.5);
    assert.strictEqual(payload.fixedAmount, null);
  });

  it('15. formats the fee value by type and the effective dates deterministically', () => {
    assert.strictEqual(formatFeeRuleValue({ feeType: 0, percentage: 1.5 }), '1,5 %');
    assert.strictEqual(formatFeeRuleValue({ feeType: 1, fixedAmount: 0.3 }), '0,30');
    assert.strictEqual(
      formatFeeRuleValue({ feeType: 2, percentage: 1.5, fixedAmount: 0.3 }),
      '1,5 % + 0,30'
    );
    assert.strictEqual(formatFeeRuleDate('2026-11-01T00:00:00Z'), '01/11/2026');
    assert.strictEqual(formatFeeRuleDate(null), '—');
  });
});

describe('PaymentMethodFeeRules — eight-column table', () => {
  it('16. renders the eight columns in the WPF order with an explicit ACTIONS header', () => {
    const html = renderToString(
      <PaymentMethodFeeRulesTable rules={RULES} loading={false} />
    );
    const header = /<thead>([\s\S]*?)<\/thead>/.exec(html)?.[1] ?? '';
    const labels = ['Método', 'Tipo', 'Valor', 'Moneda', 'Desde', 'Hasta', 'Estado', 'Acciones'];

    assert.strictEqual((html.match(/<th\b/g) || []).length, 8);
    let previous = -1;
    for (const label of labels) {
      const position = header.indexOf(label);
      assert.ok(position > previous, `${label} must keep the WPF column order`);
      previous = position;
    }
  });

  it('17. renders stadium currency/status pills and the null end-date dash', () => {
    const html = renderToString(
      <PaymentMethodFeeRulesTable rules={RULES} loading={false} />
    );

    assert.match(html, /ent-pill is-accent[^>]*>\s*Bs\.S/);
    assert.match(html, /ent-pill is-info[^>]*>\s*USD/);
    assert.match(html, /ent-pill is-success[^>]*>\s*Activa/);
    assert.match(html, /pmf-date-empty[^>]*>—/);
    assert.doesNotMatch(html, /is-danger/, 'Inactiva uses the neutral stadium pill');
  });

  it('18. renders 30x30 action buttons with aria-label and title', () => {
    const html = renderToString(
      <PaymentMethodFeeRulesTable rules={RULES} loading={false} />
    );

    assert.match(html, /pmf-action-btn/);
    assert.match(html, /aria-label="Editar regla de comisión de Punto de Venta"/);
    assert.match(html, /title="Editar regla de comisión"/);
    assert.match(html, /aria-label="Desactivar regla de comisión de Punto de Venta"/);
    assert.match(html, /title="Desactivar regla de comisión"/);
  });

  it('19. keeps the fee card CSS dark-mode safe (tokens only, no hardcoded colors)', () => {
    const css = readFileSync(new URL('./PaymentMethodFeeRules.css', import.meta.url), 'utf8');

    assert.doesNotMatch(css, /#[0-9a-fA-F]{3,8}\b/, 'use the set-* tokens for every color');
    assert.match(css, /var\(--set-/);
    assert.match(css, /var\(--ent-/);
  });
});

describe('PaymentMethodFeeRules — double-submit guard', () => {
  it('20. locks synchronously until the request finishes', () => {
    const guard = createDoubleSubmitGuard();

    assert.strictEqual(guard.acquire(), true);
    assert.strictEqual(guard.acquire(), false);
    assert.strictEqual(guard.isLocked(), true);
    guard.release();
    assert.strictEqual(guard.isLocked(), false);
    assert.strictEqual(guard.acquire(), true);
  });
});

describe('PaymentMethodFeeRules — manual method name save path', () => {
  it('21. creates the method and commission atomically for a typed new name', () => {
    const plan = buildFeeRuleSavePlan(
      { ...VALID_FORM, paymentMethodName: '  Cashea  ' },
      { methods: METHODS }
    );

    assert.strictEqual(plan.mode, 'createMethod');
    assert.deepStrictEqual(plan.payload, {
      name: 'Cashea',
      isActive: true,
      isCash: false,
      requiresReference: false,
      currency: 'USD',
      displayOrder: 1,
      commission: {
        feeType: 0,
        percentage: 1.5,
        fixedAmount: null,
        currencyCode: 'USD',
        isActive: true,
        effectiveFromUtc: '2026-11-01T00:00:00.000Z',
        effectiveToUtc: null,
      },
    });
  });

  it('22. resolves a configured method case-insensitively to the fee-rule endpoint', () => {
    const plan = buildFeeRuleSavePlan(
      { ...VALID_FORM, paymentMethodName: ' pago   MÓVIL ' },
      { methods: METHODS }
    );

    assert.strictEqual(plan.mode, 'createRule');
    assert.strictEqual(plan.payload.paymentMethodId, 5);
  });

  it('23. updates an existing rule without a payment method field', () => {
    const plan = buildFeeRuleSavePlan(VALID_FORM, {
      methods: METHODS,
      editingRule: { id: 7, paymentMethodName: 'Punto de Venta' },
    });

    assert.strictEqual(plan.mode, 'update');
    assert.strictEqual(plan.ruleId, 7);
    assert.strictEqual('paymentMethodId' in plan.payload, false);
  });

  it('24. blocks a cash method because cash carries no commission', () => {
    const plan = buildFeeRuleSavePlan(
      { ...VALID_FORM, paymentMethodName: 'Efectivo Bs.S' },
      { methods: METHODS }
    );

    assert.strictEqual(plan.mode, 'blocked');
    assert.match(plan.error, /efectivo no admiten comisión/);
  });
});

describe('PaymentMethodFeeRules — Bloque 6: jerarquía y Single (S7/S8/S9)', () => {
  it('25. deja Nueva Regla como acción secundaria', () => {
    const newRuleIndex = feeRulesSource.indexOf('Nueva Regla');
    const buttonStart = feeRulesSource.lastIndexOf('<button', newRuleIndex);
    const buttonTag = feeRulesSource.slice(
      buttonStart,
      feeRulesSource.indexOf('>', buttonStart) + 1
    );

    assert.ok(buttonStart >= 0, 'debe existir el botón Nueva Regla');
    assert.match(buttonTag, /ent-btn ent-btn-secondary/);
  });

  it('26. oculta el selector de moneda en Single y condiciona la fila inferior', () => {
    assert.ok(feeRulesSource.includes('{!isSingle && ('));
    assert.ok(feeRulesSource.includes("pmf-form-row--bottom${isSingle ? ' is-single' : ''}"));
  });
});
