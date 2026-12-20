// P0 (S1/S2): the payment-method create form sends the optional commission block, never a
// customer-facing surcharge. The backend creates the method and its fee rule atomically.
// Bloque 6 (S9): el CTA + Agregar queda gateado por evaluatePaymentMethodDraft, la copy deja
// de hablar de checkout y la moneda de comisión se oculta en Single.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import SettingsPaymentMethods, {
  buildPaymentMethodCommission,
  evaluatePaymentMethodDraft,
} from './SettingsPaymentMethods.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'SettingsPaymentMethods.jsx'), 'utf-8');
const feeRulesSource = fs.readFileSync(
  path.resolve(__dirname, '../components/settings/PaymentMethodFeeRules.jsx'),
  'utf-8'
);
const settingsCss = fs.readFileSync(path.resolve(__dirname, 'SettingsPage.css'), 'utf-8');

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

globalThis.localStorage = localStorageMock;
globalThis.window = { localStorage: localStorageMock };

const BASE_DRAFT = {
  name: 'Pago Móvil',
  isCash: false,
  feeType: 0,
  percentage: '',
  fixedAmount: '',
  currencyCode: 'USD',
};

function renderCreateForm() {
  return renderToString(
    React.createElement(SettingsPaymentMethods, {
      methods: [],
      setMethods: () => {},
      setMessage: () => {},
      loadMethods: () => {},
    })
  );
}

function renderWithMethods(methods) {
  return renderToString(
    React.createElement(SettingsPaymentMethods, {
      methods,
      setMethods: () => {},
      setMessage: () => {},
      loadMethods: () => {},
      loadingMethods: false,
    })
  );
}


describe('SettingsPaymentMethods - commission creation payload', () => {
  it('builds a percentage commission for a digital method', () => {
    const result = buildPaymentMethodCommission({
      isCash: false,
      feeType: 0,
      percentage: '0,75',
      fixedAmount: '',
      currencyCode: 'USD',
    });

    assert.strictEqual(result.hasPositiveCommission, true);
    assert.deepStrictEqual(result.commission, {
      feeType: 0,
      percentage: 0.75,
      fixedAmount: null,
      currencyCode: 'USD',
      isActive: true,
    });
  });

  it('builds a fixed per-transaction commission', () => {
    const result = buildPaymentMethodCommission({
      isCash: false,
      feeType: 1,
      percentage: '',
      fixedAmount: '1.60',
      currencyCode: 'USD',
    });

    assert.strictEqual(result.hasPositiveCommission, true);
    assert.strictEqual(result.commission.feeType, 1);
    assert.strictEqual(result.commission.percentage, null);
    assert.strictEqual(result.commission.fixedAmount, 1.6);
  });

  it('builds a combined percentage plus fixed commission', () => {
    const result = buildPaymentMethodCommission({
      isCash: false,
      feeType: 2,
      percentage: '2.50',
      fixedAmount: '0',
      currencyCode: 'USD',
    });

    assert.strictEqual(result.hasPositiveCommission, true);
    assert.strictEqual(result.commission.feeType, 2);
    assert.strictEqual(result.commission.percentage, 2.5);
    assert.strictEqual(result.commission.fixedAmount, 0);
  });

  it('omits the commission for 0/0 and cash methods', () => {
    const zero = buildPaymentMethodCommission({
      isCash: false,
      feeType: 0,
      percentage: '0',
      fixedAmount: '',
      currencyCode: 'USD',
    });
    assert.strictEqual(zero.hasPositiveCommission, false);
    assert.strictEqual(zero.commission, null);

    const cash = buildPaymentMethodCommission({
      isCash: true,
      feeType: 0,
      percentage: '2.5',
      fixedAmount: '',
      currencyCode: 'USD',
    });
    assert.strictEqual(cash.hasPositiveAmount, true);
    assert.strictEqual(cash.hasPositiveCommission, false);
    assert.strictEqual(cash.commission, null);
  });

  it('trims the commission currency', () => {
    const result = buildPaymentMethodCommission({
      isCash: false,
      feeType: 0,
      percentage: '0.75',
      fixedAmount: '',
      currencyCode: ' USD ',
    });

    assert.strictEqual(result.commission.currencyCode, 'USD');
  });
});

describe('SettingsPaymentMethods - Bloque 6: validación del formulario (S6/S9)', () => {
  it('rechaza nombre vacío o solo espacios', () => {
    assert.strictEqual(evaluatePaymentMethodDraft({ ...BASE_DRAFT, name: '' }).valid, false);
    assert.strictEqual(evaluatePaymentMethodDraft({ ...BASE_DRAFT, name: '   ' }).valid, false);
  });

  it('acepta un nombre válido sin comisión', () => {
    assert.strictEqual(evaluatePaymentMethodDraft(BASE_DRAFT).valid, true);
  });

  it('acepta porcentaje 0,75 y rechaza 150', () => {
    assert.strictEqual(
      evaluatePaymentMethodDraft({ ...BASE_DRAFT, percentage: '0,75' }).valid,
      true
    );
    assert.strictEqual(
      evaluatePaymentMethodDraft({ ...BASE_DRAFT, percentage: '150' }).valid,
      false
    );
  });

  it('rechaza una comisión positiva en un método de efectivo', () => {
    assert.strictEqual(
      evaluatePaymentMethodDraft({ ...BASE_DRAFT, isCash: true, percentage: '2,5' }).valid,
      false
    );
  });

  it('exige monto fijo en el tipo fijo y porcentaje positivo en el combinado con fijo', () => {
    assert.strictEqual(
      evaluatePaymentMethodDraft({ ...BASE_DRAFT, feeType: 1, fixedAmount: '' }).valid,
      false
    );
    assert.strictEqual(
      evaluatePaymentMethodDraft({
        ...BASE_DRAFT,
        feeType: 2,
        percentage: '0',
        fixedAmount: '5',
      }).valid,
      false
    );
  });
});

describe('SettingsPaymentMethods - Bloque 6: CTA, copy y CSS (S6/S8/S9)', () => {
  it('renderiza placeholders, checks y + Agregar deshabilitado con nombre vacío', () => {
    const html = renderCreateForm();

    assert.match(html, /placeholder="0,75"/);
    assert.match(html, /placeholder="0,00"/);
    assert.match(html, /Es efectivo \(físico\)/);
    assert.match(html, /Requiere referencia/);

    const addButton = html.match(
      /<button[^>]*class="ent-btn ent-btn-primary set-method-add-btn"[^>]*>/
    )?.[0] ?? '';
    assert.ok(addButton, 'debe renderizar el botón + Agregar');
    assert.match(addButton, /disabled/);
  });

  it('gatea el CTA por draft.valid y usa #7C3AED solo cuando está habilitado', () => {
    assert.ok(source.includes('disabled={!draft.valid || loadingMethods}'));
    assert.match(
      settingsCss,
      /\.set-method-add-btn:not\(:disabled\)\s*\{[^}]*background:\s*#7C3AED/i
    );
  });

  it('elimina checkout de la copy y conserva la nota de costo del negocio', () => {
    for (const file of [source, feeRulesSource]) {
      assert.doesNotMatch(file, /checkout/i);
      assert.ok(file.includes('Nunca se suma al cliente ni al cobro.'));
    }
  });

  it('Wave 2 Money Refund: el alta envía allowsRefundPayout y el toggle lo persiste en edición', () => {
    assert.match(renderCreateForm(), /Permitir para devoluciones de dinero/);
    assert.ok(source.includes('allowsRefundPayout: newMethodAllowsRefundPayout'));
    assert.match(source, /handleToggleRefundPayout/);
    assert.match(source, /allowsRefundPayout:\s*!method\.allowsRefundPayout/);
    assert.match(source, /Devolución de dinero/);
  });

  it('AllowForChange/AllowForRefund: el alta envía ambos campos y los restablece a true', () => {
    assert.match(source, /allowForChange:\s*newMethodAllowForChange/);
    assert.match(source, /allowForRefund:\s*newMethodAllowForRefund/);
    assert.match(source, /setNewMethodAllowForChange\(true\)/);
    assert.match(source, /setNewMethodAllowForRefund\(true\)/);
    assert.match(source, /checked=\{newMethodAllowForChange\}/);
    assert.match(source, /checked=\{newMethodAllowForRefund\}/);

    // Ambos toggles arrancan marcados (default true de la entidad, igual que el diálogo WPF);
    // los otros tres checks del alta arrancan desmarcados.
    const html = renderCreateForm();
    assert.strictEqual((html.match(/checked=""/g) || []).length, 2);
  });

  it('AllowForChange/AllowForRefund: edición independiente por PUT y recarga ante error', () => {
    assert.match(source, /const handleToggleAllowForChange = async \(method\) => \{/);
    assert.match(source, /const handleToggleAllowForRefund = async \(method\) => \{/);
    assert.match(source, /const updated = \{ \.\.\.method, allowForChange: method\.allowForChange === false \};/);
    assert.match(source, /const updated = \{ \.\.\.method, allowForRefund: method\.allowForRefund === false \};/);
    assert.match(source, /onClick=\{\(\) => handleToggleAllowForChange\(method\)\}/);
    assert.match(source, /onClick=\{\(\) => handleToggleAllowForRefund\(method\)\}/);
  });

  it('AllowForChange/AllowForRefund: etiquetas exactas y badges en tarjetas y tabla', () => {
    const html = renderCreateForm();
    assert.match(html, /Permitir para vueltos<\/span>/);
    assert.match(html, /Permitir para devoluciones<\/span>/);

    const methodHtml = renderWithMethods([
      { id: 1, name: 'Efectivo', currency: 'VES', isCash: true, isActive: true },
    ]);
    // Tarjeta móvil + fila de tabla => dos badges por bandera.
    assert.strictEqual(
      (methodHtml.match(/Alternar permiso para vueltos de Efectivo/g) || []).length,
      2
    );
    assert.strictEqual(
      (methodHtml.match(/Alternar permiso para devoluciones de Efectivo/g) || []).length,
      2
    );
    assert.match(source, /method\.allowForChange !== false \? 'Sí' : 'No'/);
    assert.match(source, /method\.allowForRefund !== false \? 'Sí' : 'No'/);
    // S17: el guard existente de AllowsRefundPayout no se retira.
    assert.match(source, /allowsRefundPayout:\s*!method\.allowsRefundPayout/);
  });

  it('mantiene el acento morado y los tokens de éxito claro/oscuro', () => {
    assert.match(settingsCss, /accent-color:\s*#7C3AED/i);
    assert.match(settingsCss, /--set-success:\s*#065F46/);
    assert.match(settingsCss, /--set-success-soft:\s*#D1FAE5/);
    assert.match(settingsCss, /--set-success-border:\s*#6EE7B7/);
    assert.match(
      settingsCss,
      /\[data-theme="dark"\]\s*\.set-page[\s\S]*?--set-success:\s*#6EE7B7/
    );
  });
});
