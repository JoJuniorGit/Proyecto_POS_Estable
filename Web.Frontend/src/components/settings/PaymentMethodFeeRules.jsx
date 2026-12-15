// F4-WU2 (Paso 14): tarjeta de reglas de comisión de medios de pago. Vive dentro del apartado
// "Métodos de Pago y Caja" de Configuración y es exclusiva de Admin (el endpoint F3 también lo es).
// La comisión es costo del negocio: nunca se suma al cliente ni al cobro.
//
// El método de pago se escribe libremente con sugerencias. Un nombre ya configurado usa los
// endpoints de reglas; un nombre nuevo se crea con el POST atómico de métodos + comisión, sin
// agregar campos al contrato de reglas (L2).
import { useEffect, useMemo, useRef, useState } from 'react';
import { Loader2, Pencil, Percent, Plus, Trash2 } from 'lucide-react';
import { useAuth } from '../../context/AuthContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { MONETARY_MODE_SINGLE, MONETARY_MODE_DUAL } from '../../utils/monetaryProfile';
import { normalizeRole } from '../../navigation/roleViews';
import { formatAmount, parseAmount } from '../../utils/formatters';
import {
  PAYMENT_METHOD_FEE_TYPE,
  createFeeRule,
  deleteFeeRule,
  getFeeRules,
  updateFeeRule,
} from '../../services/profitabilityApi';
import { createPaymentMethod } from '../../services/paymentApi';
import {
  buildNewPaymentMethodPayload,
  buildPaymentMethodSuggestions,
  normalizePaymentMethodName,
  resolvePaymentMethodByName,
  validatePaymentMethodName,
} from './paymentMethodCommissionPayload';
import ConfirmModal from '../ui/ConfirmModal';
import './PaymentMethodFeeRules.css';

export const FEE_TYPE_OPTIONS = Object.freeze([
  { value: PAYMENT_METHOD_FEE_TYPE.Percentage, label: 'Porcentaje (%)' },
  { value: PAYMENT_METHOD_FEE_TYPE.Fixed, label: 'Monto fijo' },
  { value: PAYMENT_METHOD_FEE_TYPE.PercentagePlusFixed, label: 'Porcentaje + fijo' },
]);

const FEE_TYPE_PERCENTAGE = PAYMENT_METHOD_FEE_TYPE.Percentage;
const FEE_TYPE_FIXED = PAYMENT_METHOD_FEE_TYPE.Fixed;
const FEE_TYPE_COMBINED = PAYMENT_METHOD_FEE_TYPE.PercentagePlusFixed;
const METHOD_NAME_EMPTY_ERROR = 'Escriba o seleccione un método de pago para la regla de comisión.';

export function canManageFeeRules(role) {
  return normalizeRole(role) === 'Admin';
}

export function showFeePercentage(feeType) {
  return Number(feeType) !== FEE_TYPE_FIXED;
}

export function showFeeFixedAmount(feeType) {
  const normalized = Number(feeType);
  return normalized === FEE_TYPE_FIXED || normalized === FEE_TYPE_COMBINED;
}

function parseDecimal(rawValue) {
  const parsed = parseAmount(rawValue);
  return Number.isFinite(parsed) ? parsed : 0;
}

function formatPercentageValue(value) {
  const formatted = formatAmount(Number(value) || 0, 'Venezuelan', 4)
    .replace(/0+$/, '')
    .replace(/[.,]$/, '');
  return `${formatted || '0'} %`;
}

function formatFixedValue(value) {
  return formatAmount(Number(value) || 0, 'Venezuelan', 2);
}

export function formatFeeRuleValue(rule = {}) {
  const feeType = Number(rule.feeType);
  if (feeType === FEE_TYPE_FIXED) {
    return formatFixedValue(rule.fixedAmount);
  }
  if (feeType === FEE_TYPE_COMBINED) {
    return `${formatPercentageValue(rule.percentage)} + ${formatFixedValue(rule.fixedAmount)}`;
  }
  return formatPercentageValue(rule.percentage);
}

export function formatFeeRuleDate(value) {
  if (!value) return '—';
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(String(value));
  return match ? `${match[3]}/${match[2]}/${match[1]}` : '—';
}

function toFeeRuleDateInput(value) {
  if (!value) return '';
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(String(value));
  return match ? `${match[1]}-${match[2]}-${match[3]}` : '';
}

function todayInputValue() {
  const now = new Date();
  return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
}

function editableDecimal(value) {
  if (value === null || value === undefined || value === '') return '';
  return formatAmount(Number(value) || 0, 'Venezuelan', 4)
    .replace(/0+$/, '')
    .replace(/[.,]$/, '');
}

/**
 * Keeps digits and a single decimal separator with at most two decimals. Letters, spaces,
 * negative signs and extra separators are dropped as the user types or pastes (S7).
 */
export function sanitizeDecimalInput(rawValue) {
  const raw = String(rawValue ?? '');
  let result = '';
  let separator = '';

  for (const char of raw) {
    if (char >= '0' && char <= '9') {
      result += char;
    } else if ((char === ',' || char === '.') && !separator) {
      separator = char;
      result += char;
    }
  }

  const separatorIndex = result.search(/[.,]/);
  if (separatorIndex === -1) return result;

  const head = result.slice(0, separatorIndex + 1);
  const decimals = result.slice(separatorIndex + 1).replace(/[.,]/g, '').slice(0, 2);
  return head + decimals;
}

/**
 * Per-field validation mirroring the WPF view model and PaymentMethodFeeRuleService.
 * Returns an object keyed by field so each control can show its own inline error.
 */
export function collectFeeRuleErrors(form = {}, options = {}) {
  const { requirePaymentMethod = true } = options;
  const errors = {};
  const feeType = Number(form.feeType);
  const currencyCode = String(form.currencyCode ?? '').trim();
  const effectiveFrom = String(form.effectiveFrom ?? '').trim();
  const effectiveTo = String(form.effectiveTo ?? '').trim();

  if (requirePaymentMethod) {
    if (!normalizePaymentMethodName(form.paymentMethodName)) {
      errors.paymentMethodName = METHOD_NAME_EMPTY_ERROR;
    } else {
      const nameError = validatePaymentMethodName(form.paymentMethodName);
      if (nameError) errors.paymentMethodName = nameError;
    }
  }

  if (!currencyCode) {
    errors.currencyCode = 'La moneda de la comisión es obligatoria.';
  }

  if (!effectiveFrom) {
    errors.effectiveFrom = 'La fecha de inicio de vigencia es obligatoria.';
  } else if (effectiveTo && effectiveTo < effectiveFrom) {
    errors.effectiveTo = 'La fecha de fin de vigencia debe ser posterior o igual a la fecha de inicio.';
  }

  if (feeType === FEE_TYPE_PERCENTAGE || feeType === FEE_TYPE_COMBINED) {
    const percentage = parseDecimal(form.percentage);
    if (!(percentage > 0 && percentage <= 100)) {
      errors.percentage = 'El porcentaje de comisión debe ser mayor que cero y menor o igual a 100.';
    }
  }

  if (feeType === FEE_TYPE_FIXED) {
    if (parseDecimal(form.fixedAmount) <= 0) {
      errors.fixedAmount = 'El monto fijo de comisión debe ser mayor que cero.';
    }
  } else if (feeType === FEE_TYPE_COMBINED) {
    const fixedText = String(form.fixedAmount ?? '').trim();
    if (fixedText && parseDecimal(fixedText) < 0) {
      errors.fixedAmount = 'El monto fijo de comisión no puede ser negativo.';
    }
  }

  if (
    feeType !== FEE_TYPE_PERCENTAGE
    && feeType !== FEE_TYPE_FIXED
    && feeType !== FEE_TYPE_COMBINED
  ) {
    errors.feeType = 'El tipo de comisión seleccionado no es válido.';
  }

  return errors;
}

/** First validation message in form order, or null when the form is valid. */
export function validateFeeRuleForm(form = {}, options = {}) {
  const errors = collectFeeRuleErrors(form, options);
  const order = [
    'paymentMethodName',
    'currencyCode',
    'effectiveFrom',
    'effectiveTo',
    'feeType',
    'percentage',
    'fixedAmount',
  ];
  for (const field of order) {
    if (errors[field]) return errors[field];
  }
  return null;
}

export function buildFeeRulePayload(form = {}, options = {}) {
  const { includePaymentMethod = true } = options;
  const feeType = Number(form.feeType);
  const percentage = feeType === FEE_TYPE_FIXED ? null : parseDecimal(form.percentage);
  const fixedAmount = feeType === FEE_TYPE_PERCENTAGE
    ? null
    : (String(form.fixedAmount ?? '').trim() ? parseDecimal(form.fixedAmount) : 0);

  const payload = {
    feeType,
    percentage,
    fixedAmount,
    currencyCode: String(form.currencyCode ?? '').trim(),
    effectiveFromUtc: `${String(form.effectiveFrom).trim()}T00:00:00.000Z`,
    effectiveToUtc: String(form.effectiveTo ?? '').trim()
      ? `${String(form.effectiveTo).trim()}T00:00:00.000Z`
      : null,
    isActive: form.isActive !== false,
  };

  if (includePaymentMethod) {
    payload.paymentMethodId = Number(options.paymentMethodId ?? form.paymentMethodId);
  }

  return payload;
}

/** Synchronous in-memory lock shared by the save and delete handlers (S9). */
export function createDoubleSubmitGuard() {
  let locked = false;
  return {
    acquire() {
      if (locked) return false;
      locked = true;
      return true;
    },
    release() {
      locked = false;
    },
    isLocked() {
      return locked;
    },
  };
}

function nextDisplayOrder(methods = []) {
  return (Array.isArray(methods) ? methods : []).reduce(
    (max, method) => Math.max(max, Number(method?.displayOrder) || 0),
    0
  ) + 1;
}

/**
 * Decides which existing endpoint a save uses: update an existing rule (no method field),
 * create a rule for a configured method, or create method + commission atomically for a new
 * typed name. `blocked` covers cash methods, which cannot carry a commission.
 */
export function buildFeeRuleSavePlan(form = {}, { methods = [], editingRule = null } = {}) {
  if (editingRule?.id) {
    return {
      mode: 'update',
      ruleId: editingRule.id,
      payload: buildFeeRulePayload(form, { includePaymentMethod: false }),
    };
  }

  const methodName = normalizePaymentMethodName(form.paymentMethodName);
  const existing = resolvePaymentMethodByName(methodName, methods);
  if (existing) {
    if (existing.isCash) {
      return {
        mode: 'blocked',
        error: 'Los métodos de pago en efectivo no admiten comisión.',
      };
    }
    return {
      mode: 'createRule',
      payload: buildFeeRulePayload(form, {
        includePaymentMethod: true,
        paymentMethodId: existing.id,
      }),
    };
  }

  return {
    mode: 'createMethod',
    payload: buildNewPaymentMethodPayload({
      name: methodName,
      feeType: form.feeType,
      percentage: form.percentage,
      fixedAmount: form.fixedAmount,
      currencyCode: form.currencyCode,
      effectiveFrom: form.effectiveFrom,
      effectiveTo: form.effectiveTo,
      isActive: form.isActive,
      displayOrder: nextDisplayOrder(methods),
    }),
  };
}

function currencyPillClass(currencyCode) {
  return String(currencyCode ?? '').trim().toUpperCase() === 'USD'
    ? 'ent-pill is-info'
    : 'ent-pill is-accent';
}

function statusPillClass(isActive) {
  return isActive === false ? 'ent-pill' : 'ent-pill is-success';
}

function feeTypeLabel(feeType) {
  return FEE_TYPE_OPTIONS.find((option) => option.value === Number(feeType))?.label || '—';
}

/**
 * Eight-column enterprise table shared by the card. Kept as a named export so the node:test
 * suite can assert the WPF column order, stadium pills and action contract without a DOM.
 */
export function PaymentMethodFeeRulesTable({
  rules = [],
  loading = false,
  onEdit,
  onDelete,
}) {
  return (
    <div className="ent-table-card pmf-table-card">
      <div className="ent-table-scroll">
        <table className="ent-table ent-table--caps set-table--fees pmf-table">
          <thead>
            <tr>
              <th>Método</th>
              <th>Tipo</th>
              <th className="is-right">Valor</th>
              <th className="is-center">Moneda</th>
              <th className="is-center">Desde</th>
              <th className="is-center">Hasta</th>
              <th className="is-center">Estado</th>
              <th className="is-center">Acciones</th>
            </tr>
          </thead>
          <tbody>
            {loading ? (
              <tr className="ent-empty-row">
                <td colSpan={8} className="ent-empty-cell">
                  <div className="ent-loading">
                    <Loader2 size={18} className="animate-spin" aria-hidden="true" />
                    <span>Cargando reglas de comisión...</span>
                  </div>
                </td>
              </tr>
            ) : rules.length === 0 ? (
              <tr className="ent-empty-row">
                <td colSpan={8} className="ent-empty-cell">
                  <div className="ent-empty">
                    <span className="ent-empty-icon" aria-hidden="true">
                      <Percent size={24} />
                    </span>
                    <p className="ent-empty-title">Sin reglas de comisión</p>
                    <p className="ent-empty-subtitle">
                      Cree una regla para registrar el costo del negocio por cobros electrónicos.
                    </p>
                  </div>
                </td>
              </tr>
            ) : (
              rules.map((rule) => (
                <tr key={rule.id} className={rule.isActive === false ? 'set-row-inactive' : undefined}>
                  <td className="pmf-method-cell">{rule.paymentMethodName}</td>
                  <td>{feeTypeLabel(rule.feeType)}</td>
                  <td className="ent-cell-num pmf-value-cell">{formatFeeRuleValue(rule)}</td>
                  <td className="is-center">
                    <span className={currencyPillClass(rule.currencyCode)}>
                      {rule.currencyCode || 'Bs.S'}
                    </span>
                  </td>
                  <td className="is-center pmf-date">{formatFeeRuleDate(rule.effectiveFromUtc)}</td>
                  <td className="is-center pmf-date">
                    {rule.effectiveToUtc
                      ? formatFeeRuleDate(rule.effectiveToUtc)
                      : <span className="pmf-date-empty">—</span>}
                  </td>
                  <td className="is-center">
                    <span className={statusPillClass(rule.isActive)}>
                      {rule.isActive === false ? 'Inactiva' : 'Activa'}
                    </span>
                  </td>
                  <td className="is-center">
                    <div className="pmf-actions">
                      <button
                        type="button"
                        className="ent-btn-icon pmf-action-btn"
                        onClick={() => onEdit?.(rule)}
                        aria-label={`Editar regla de comisión de ${rule.paymentMethodName}`}
                        title="Editar regla de comisión"
                      >
                        <Pencil size={15} aria-hidden="true" />
                      </button>
                      <button
                        type="button"
                        className="ent-btn-icon pmf-action-btn pmf-action-danger set-icon-danger"
                        onClick={() => onDelete?.(rule)}
                        disabled={rule.isActive === false}
                        aria-label={`Desactivar regla de comisión de ${rule.paymentMethodName}`}
                        title="Desactivar regla de comisión"
                      >
                        <Trash2 size={15} aria-hidden="true" />
                      </button>
                    </div>
                  </td>
                </tr>
              ))
            )}
          </tbody>
        </table>
      </div>
    </div>
  );
}

export default function PaymentMethodFeeRules(props) {
  const { user } = useAuth();
  if (!canManageFeeRules(user?.role)) {
    return null;
  }

  return <PaymentMethodFeeRulesCard {...props} />;
}

function PaymentMethodFeeRulesCard({ methods = [], setMessage }) {
  const { profile } = useMonetaryProfile();
  const isSingle = profile?.mode === MONETARY_MODE_SINGLE;
  const [rules, setRules] = useState([]);
  const [loading, setLoading] = useState(true);
  const [status, setStatus] = useState(null);
  const [formOpen, setFormOpen] = useState(false);
  const [editingRule, setEditingRule] = useState(null);
  const [saving, setSaving] = useState(false);
  const [ruleToDelete, setRuleToDelete] = useState(null);
  const [reloadToken, setReloadToken] = useState(0);
  const [form, setForm] = useState(() => createEmptyForm(profile));
  const saveGuardRef = useRef(createDoubleSubmitGuard());
  const deleteGuardRef = useRef(createDoubleSubmitGuard());

  const currencyOptions = useMemo(() => {
    if (profile?.mode === MONETARY_MODE_SINGLE) {
      return [profile?.primaryCurrencyCode].filter(Boolean);
    }
    const localCode = profile?.mode === MONETARY_MODE_DUAL
      ? profile?.secondaryCurrencyCode
      : profile?.primaryCurrencyCode;
    return [...new Set(['USD', localCode].filter(Boolean))];
  }, [profile]);

  // Single has no secondary currency: the hidden selector must not keep a stale code in the payload.
  useEffect(() => {
    if (!isSingle || !profile?.primaryCurrencyCode) return;
    setForm((previous) => (
      previous.currencyCode === profile.primaryCurrencyCode
        ? previous
        : { ...previous, currencyCode: profile.primaryCurrencyCode }
    ));
  }, [isSingle, profile?.primaryCurrencyCode]);

  const methodSuggestions = useMemo(
    () => buildPaymentMethodSuggestions(methods, rules),
    [methods, rules]
  );

  const formErrors = useMemo(
    () => collectFeeRuleErrors(form, { requirePaymentMethod: !editingRule }),
    [form, editingRule]
  );

  const canSave = !saving && Object.keys(formErrors).length === 0;

  useEffect(() => {
    const onFeesUpdated = () => setReloadToken((value) => value + 1);
    window.addEventListener('onPaymentMethodFeesUpdated', onFeesUpdated);
    return () => window.removeEventListener('onPaymentMethodFeesUpdated', onFeesUpdated);
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    let active = true;
    setLoading(true);
    getFeeRules(null, null, controller.signal)
      .then((data) => {
        if (active) setRules(Array.isArray(data) ? data : []);
      })
      .catch((error) => {
        if (!active || error?.name === 'AbortError') return;
        setStatus({
          type: 'danger',
          text: error?.message || 'No se pudieron cargar las reglas de comisión.',
        });
      })
      .finally(() => {
        if (active) setLoading(false);
      });

    return () => {
      active = false;
      controller.abort();
    };
  }, [reloadToken]);

  const updateField = (field) => (event) => {
    const value = event.target.type === 'checkbox'
      ? event.target.checked
      : event.target.value;
    setForm((previous) => ({ ...previous, [field]: value }));
  };

  const updateDecimalField = (field) => (event) => {
    const value = sanitizeDecimalInput(event.target.value);
    setForm((previous) => ({ ...previous, [field]: value }));
  };

  const startNewRule = () => {
    setEditingRule(null);
    setForm(createEmptyForm(profile, currencyOptions[0]));
    setStatus(null);
    setFormOpen(true);
  };

  const startEditRule = (rule) => {
    setEditingRule(rule);
    setForm({
      paymentMethodName: rule.paymentMethodName || '',
      feeType: Number(rule.feeType) || FEE_TYPE_PERCENTAGE,
      percentage: editableDecimal(rule.percentage),
      fixedAmount: editableDecimal(rule.fixedAmount),
      currencyCode: isSingle
        ? (profile?.primaryCurrencyCode || rule.currencyCode || 'USD')
        : (rule.currencyCode || currencyOptions[0] || 'USD'),
      effectiveFrom: toFeeRuleDateInput(rule.effectiveFromUtc) || todayInputValue(),
      effectiveTo: toFeeRuleDateInput(rule.effectiveToUtc),
      isActive: rule.isActive !== false,
    });
    setStatus(null);
    setFormOpen(true);
  };

  const cancelEdit = () => {
    setFormOpen(false);
    setEditingRule(null);
    setStatus(null);
  };

  const handleSave = async (event) => {
    event.preventDefault();
    const guard = saveGuardRef.current;
    if (!guard.acquire()) return;

    const isUpdate = Boolean(editingRule);
    const validationError = validateFeeRuleForm(form, {
      requirePaymentMethod: !isUpdate,
    });
    if (validationError) {
      guard.release();
      setStatus({ type: 'danger', text: validationError });
      return;
    }

    let plan;
    try {
      plan = buildFeeRuleSavePlan(form, { methods, editingRule });
    } catch (error) {
      guard.release();
      setStatus({
        type: 'danger',
        text: error?.message || 'No se pudo preparar la regla de comisión.',
      });
      return;
    }

    if (plan.mode === 'blocked') {
      guard.release();
      setStatus({ type: 'danger', text: plan.error });
      return;
    }

    setSaving(true);
    setStatus(null);
    try {
      let message;
      if (plan.mode === 'update') {
        const saved = await updateFeeRule(plan.ruleId, plan.payload);
        setRules((previous) => replaceOrAddRule(previous, saved));
        message = 'Regla de comisión actualizada correctamente.';
      } else if (plan.mode === 'createRule') {
        const saved = await createFeeRule(plan.payload);
        setRules((previous) => replaceOrAddRule(previous, saved));
        message = 'Regla de comisión guardada correctamente.';
      } else {
        await createPaymentMethod(plan.payload);
        setReloadToken((value) => value + 1);
        if (typeof window !== 'undefined') {
          window.dispatchEvent(new CustomEvent('onPaymentMethodsUpdated'));
        }
        message = `Método "${plan.payload.name}" y su regla de comisión se crearon correctamente.`;
      }

      setForm(createEmptyForm(profile, currencyOptions[0]));
      setFormOpen(false);
      setEditingRule(null);
      setStatus({ type: 'success', text: message });
      setMessage?.({ type: 'success', text: message });
    } catch (error) {
      setStatus({
        type: 'danger',
        text: error?.message || 'No se pudo guardar la regla de comisión.',
      });
    } finally {
      guard.release();
      setSaving(false);
    }
  };

  const confirmDeleteRule = async () => {
    const target = ruleToDelete;
    if (!target) return;
    const guard = deleteGuardRef.current;
    if (!guard.acquire()) return;
    setRuleToDelete(null);

    try {
      await deleteFeeRule(target.id);
      setRules((previous) => previous.map((rule) => (
        rule.id === target.id ? { ...rule, isActive: false } : rule
      )));
      const message = 'Regla de comisión desactivada correctamente.';
      setStatus({ type: 'success', text: message });
      setMessage?.({ type: 'success', text: message });
    } catch (error) {
      setStatus({
        type: 'danger',
        text: error?.message || 'No se pudo desactivar la regla de comisión.',
      });
    } finally {
      guard.release();
    }
  };

  return (
    <section className="set-card" data-testid="payment-method-fee-rules">
      <header className="set-card-head">
        <span className="set-card-icon" aria-hidden="true">
          <Percent size={18} />
        </span>
        <div className="set-card-heading">
          <h3 className="set-card-title">Comisiones de Medios de Pago</h3>
          <p className="set-card-subtitle">
            Costo del negocio por cobros electrónicos. Nunca se suma al cliente ni al cobro.
          </p>
        </div>
        <div className="set-card-head-actions">
          <span className="ent-pill">
            {rules.length} {rules.length === 1 ? 'regla' : 'reglas'}
          </span>
          {!formOpen && (
            <button
              type="button"
              className="ent-btn ent-btn-secondary"
              onClick={startNewRule}
            >
              <Plus size={15} aria-hidden="true" /> Nueva Regla
            </button>
          )}
        </div>
      </header>

      {status && (
        <div className={`set-alert set-alert--${status.type}`} role="status">
          {status.text}
        </div>
      )}

      {formOpen && (
        <form className="set-form-panel pmf-form-panel" onSubmit={handleSave} noValidate>
          <div className="set-form-head">
            <h4 className="set-form-title">
              {editingRule
                ? `Editando regla: ${form.paymentMethodName}`
                : 'Nueva regla de comisión'}
            </h4>
            <p className="set-form-subtitle">
              La comisión se registra como costo del negocio y no modifica el precio cobrado al cliente.
            </p>
          </div>

          <div className="pmf-form-grid">
            <div className="pmf-form-row pmf-form-row--top">
              <div className="form-group pmf-field">
                <label className="form-label" htmlFor="pmf-payment-method">Método de pago</label>
                <input
                  id="pmf-payment-method"
                  type="text"
                  list="pmf-payment-method-suggestions"
                  className={`ent-input set-control pmf-method-input${editingRule ? ' is-readonly' : ''}${formErrors.paymentMethodName ? ' is-invalid' : ''}`}
                  placeholder="Seleccione o escriba un método nuevo..."
                  value={form.paymentMethodName}
                  onChange={updateField('paymentMethodName')}
                  readOnly={Boolean(editingRule)}
                  autoComplete="off"
                  aria-invalid={Boolean(formErrors.paymentMethodName)}
                  aria-describedby={formErrors.paymentMethodName ? 'pmf-method-error' : undefined}
                />
                <datalist id="pmf-payment-method-suggestions">
                  {methodSuggestions.map((name) => (
                    <option key={name} value={name} />
                  ))}
                </datalist>
                {editingRule && (
                  <p className="pmf-field-note">
                    El método no se puede cambiar mientras edita la regla.
                  </p>
                )}
                {formErrors.paymentMethodName && (
                  <p className="pmf-field-error" id="pmf-method-error">
                    {formErrors.paymentMethodName}
                  </p>
                )}
              </div>

              <div className="form-group pmf-field">
                <label className="form-label" htmlFor="pmf-fee-type">Tipo de comisión</label>
                <select
                  id="pmf-fee-type"
                  className="ent-select set-control"
                  value={form.feeType}
                  onChange={(event) => setForm((previous) => ({
                    ...previous,
                    feeType: Number(event.target.value),
                  }))}
                >
                  {FEE_TYPE_OPTIONS.map((option) => (
                    <option key={option.value} value={option.value}>{option.label}</option>
                  ))}
                </select>
                {formErrors.feeType && (
                  <p className="pmf-field-error">{formErrors.feeType}</p>
                )}
              </div>

              <div className="form-group pmf-field">
                <label
                  className="form-label"
                  htmlFor={showFeePercentage(form.feeType) ? 'pmf-percentage' : 'pmf-fixed'}
                >
                  Valor
                </label>
                <div className="pmf-value-group">
                  {showFeePercentage(form.feeType) && (
                    <div className={`pmf-value-field${formErrors.percentage ? ' is-invalid' : ''}`}>
                      <input
                        id="pmf-percentage"
                        type="text"
                        inputMode="decimal"
                        maxLength={6}
                        className="pmf-value-input"
                        placeholder="0,00"
                        value={form.percentage}
                        onChange={updateDecimalField('percentage')}
                        onPaste={(event) => {
                          event.preventDefault();
                          updateDecimalField('percentage')({ target: { value: event.clipboardData?.getData('text') ?? '' } });
                        }}
                        aria-label="Porcentaje de comisión"
                        aria-invalid={Boolean(formErrors.percentage)}
                      />
                      <span className="pmf-value-suffix" aria-hidden="true">%</span>
                    </div>
                  )}
                  {showFeeFixedAmount(form.feeType) && (
                    <div className={`pmf-value-field${formErrors.fixedAmount ? ' is-invalid' : ''}`}>
                      <input
                        id="pmf-fixed"
                        type="text"
                        inputMode="decimal"
                        maxLength={15}
                        className="pmf-value-input"
                        placeholder="0,00"
                        value={form.fixedAmount}
                        onChange={updateDecimalField('fixedAmount')}
                        onPaste={(event) => {
                          event.preventDefault();
                          updateDecimalField('fixedAmount')({ target: { value: event.clipboardData?.getData('text') ?? '' } });
                        }}
                        aria-label="Monto fijo de comisión"
                        aria-invalid={Boolean(formErrors.fixedAmount)}
                      />
                      <span className="pmf-value-suffix" aria-hidden="true">{form.currencyCode}</span>
                    </div>
                  )}
                </div>
                {formErrors.percentage && (
                  <p className="pmf-field-error">{formErrors.percentage}</p>
                )}
                {formErrors.fixedAmount && (
                  <p className="pmf-field-error">{formErrors.fixedAmount}</p>
                )}
              </div>
            </div>

            <div className={`pmf-form-row pmf-form-row--bottom${isSingle ? ' is-single' : ''}`}>
              {!isSingle && (
                <div className="form-group pmf-field">
                  <label className="form-label" htmlFor="pmf-currency">Moneda</label>
                  <select
                    id="pmf-currency"
                    className="ent-select set-control"
                    value={form.currencyCode}
                    onChange={updateField('currencyCode')}
                  >
                    {currencyOptions.map((code) => (
                      <option key={code} value={code}>{code}</option>
                    ))}
                  </select>
                  {formErrors.currencyCode && (
                    <p className="pmf-field-error">{formErrors.currencyCode}</p>
                  )}
                </div>
              )}

              <div className="form-group pmf-field">
                <label className="form-label" htmlFor="pmf-from">Vigente desde</label>
                <input
                  id="pmf-from"
                  type="date"
                  className={`ent-input set-control${formErrors.effectiveFrom ? ' is-invalid' : ''}`}
                  value={form.effectiveFrom}
                  onChange={updateField('effectiveFrom')}
                  aria-invalid={Boolean(formErrors.effectiveFrom)}
                />
                {formErrors.effectiveFrom && (
                  <p className="pmf-field-error">{formErrors.effectiveFrom}</p>
                )}
              </div>

              <div className="form-group pmf-field">
                <label className="form-label" htmlFor="pmf-to">Vigente hasta (opcional)</label>
                <input
                  id="pmf-to"
                  type="date"
                  className={`ent-input set-control${formErrors.effectiveTo ? ' is-invalid' : ''}`}
                  value={form.effectiveTo}
                  onChange={updateField('effectiveTo')}
                  placeholder="Sin vencimiento"
                  aria-invalid={Boolean(formErrors.effectiveTo)}
                />
                {formErrors.effectiveTo && (
                  <p className="pmf-field-error">{formErrors.effectiveTo}</p>
                )}
              </div>
            </div>
          </div>

          <div className="pmf-form-footer">
            <label className="pmf-toggle">
              <input
                type="checkbox"
                checked={form.isActive}
                onChange={updateField('isActive')}
              />
              <span className="pmf-toggle-track" aria-hidden="true" />
              <span>Regla activa</span>
            </label>

            <div className="pmf-form-actions">
              <button type="button" className="ent-btn ent-btn-secondary" onClick={cancelEdit}>
                Cancelar
              </button>
              <button type="submit" className="ent-btn ent-btn-primary" disabled={!canSave}>
                {saving ? <Loader2 size={16} className="animate-spin" aria-hidden="true" /> : null}
                Guardar Regla
              </button>
            </div>
          </div>
        </form>
      )}

      <div className="settings-mobile-cards-view set-fee-mobile-list">
        {loading ? (
          <div className="ent-loading">
            <Loader2 size={18} className="animate-spin" aria-hidden="true" />
            <span>Cargando reglas de comisión...</span>
          </div>
        ) : rules.length === 0 ? (
          <div className="ent-empty">
            <span className="ent-empty-icon" aria-hidden="true">
              <Percent size={24} />
            </span>
            <p className="ent-empty-title">Sin reglas de comisión</p>
            <p className="ent-empty-subtitle">
              Cree una regla para registrar el costo del negocio por cobros electrónicos.
            </p>
          </div>
        ) : (
          rules.map((rule) => (
            <article
              key={rule.id}
              className={`set-fee-mobile-card${rule.isActive === false ? ' is-inactive' : ''}`}
            >
              <div className="set-fee-mobile-head">
                <span className="set-fee-mobile-name">{rule.paymentMethodName}</span>
                <span className={statusPillClass(rule.isActive)}>
                  {rule.isActive === false ? 'Inactiva' : 'Activa'}
                </span>
              </div>
              <div className="set-fee-mobile-grid">
                <div>
                  <span>Tipo</span>
                  <strong>{feeTypeLabel(rule.feeType)}</strong>
                </div>
                <div>
                  <span>Valor</span>
                  <strong className="font-mono">{formatFeeRuleValue(rule)}</strong>
                </div>
                <div>
                  <span>Moneda</span>
                  <strong>
                    <span className={currencyPillClass(rule.currencyCode)}>
                      {rule.currencyCode || 'Bs.S'}
                    </span>
                  </strong>
                </div>
                <div>
                  <span>Desde</span>
                  <strong>{formatFeeRuleDate(rule.effectiveFromUtc)}</strong>
                </div>
                <div>
                  <span>Hasta</span>
                  <strong>{formatFeeRuleDate(rule.effectiveToUtc)}</strong>
                </div>
              </div>
              <div className="set-row-actions">
                <button
                  type="button"
                  className="ent-btn-icon pmf-action-btn"
                  onClick={() => startEditRule(rule)}
                  aria-label={`Editar regla de comisión de ${rule.paymentMethodName}`}
                  title="Editar regla de comisión"
                >
                  <Pencil size={15} />
                </button>
                <button
                  type="button"
                  className="ent-btn-icon pmf-action-btn pmf-action-danger set-icon-danger"
                  onClick={() => setRuleToDelete(rule)}
                  disabled={rule.isActive === false}
                  aria-label={`Desactivar regla de comisión de ${rule.paymentMethodName}`}
                  title="Desactivar regla de comisión"
                >
                  <Trash2 size={15} />
                </button>
              </div>
            </article>
          ))
        )}
      </div>

      <div className="settings-desktop-table-view">
        <PaymentMethodFeeRulesTable
          rules={rules}
          loading={loading}
          onEdit={startEditRule}
          onDelete={setRuleToDelete}
        />
      </div>

      <ConfirmModal
        isOpen={Boolean(ruleToDelete)}
        onClose={() => setRuleToDelete(null)}
        onConfirm={confirmDeleteRule}
        title="¿Desactivar regla de comisión?"
        message={`La regla de comisión de "${ruleToDelete?.paymentMethodName}" quedará inactiva. Los cobros históricos conservan su comisión registrada.`}
        confirmText="Desactivar Regla"
        cancelText="Cancelar"
        variant="danger"
      />
    </section>
  );
}

function replaceOrAddRule(rules, saved) {
  const index = rules.findIndex((rule) => rule.id === saved.id);
  if (index === -1) return [...rules, saved];
  const next = [...rules];
  next[index] = saved;
  return next;
}

function createEmptyForm(profile = null, fallbackCurrency = null) {
  const localCode = profile?.mode === 'Dual'
    ? profile?.secondaryCurrencyCode
    : profile?.primaryCurrencyCode;
  const currency = fallbackCurrency || ['USD', localCode].filter(Boolean)[0] || 'USD';
  return {
    paymentMethodName: '',
    feeType: FEE_TYPE_PERCENTAGE,
    percentage: '',
    fixedAmount: '',
    currencyCode: currency,
    effectiveFrom: todayInputValue(),
    effectiveTo: '',
    isActive: true,
  };
}
