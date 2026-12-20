import { useRef, useState } from 'react';
import { ArrowDown, ArrowUp, CreditCard, Loader2, Plus, RefreshCw, Trash2, X } from 'lucide-react';
import { createPaymentMethod, updatePaymentMethod, deletePaymentMethod } from '../services/paymentApi';
import { PAYMENT_METHOD_FEE_TYPE } from '../services/profitabilityApi';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { MONETARY_MODE_SINGLE } from '../utils/monetaryProfile';
import { parseAmount } from '../utils/formatters';
import { sanitizeDecimalInput, PERCENTAGE_MAX_LENGTH } from '../utils/inputSanitizers';
import ConfirmModal from '../components/ui/ConfirmModal';

const FEE_TYPE_PERCENTAGE = PAYMENT_METHOD_FEE_TYPE.Percentage;
const FEE_TYPE_FIXED = PAYMENT_METHOD_FEE_TYPE.Fixed;
const FEE_TYPE_COMBINED = PAYMENT_METHOD_FEE_TYPE.PercentagePlusFixed;

const FEE_TYPE_OPTIONS = [
  { value: FEE_TYPE_PERCENTAGE, label: 'Porcentaje (%)' },
  { value: FEE_TYPE_FIXED, label: 'Monto fijo por transacción' },
  { value: FEE_TYPE_COMBINED, label: 'Porcentaje + fijo' },
];

/**
 * Builds the optional commission block for the payment-method create request. Cash methods and
 * 0/0 never send a commission; the backend creates the fee rule atomically with the method.
 */
export function buildPaymentMethodCommission({
  isCash,
  feeType,
  percentage,
  fixedAmount,
  currencyCode,
}) {
  const type = Number(feeType);
  const parsedPercentage = type === FEE_TYPE_FIXED ? null : parseAmount(percentage);
  const parsedFixedAmount = type === FEE_TYPE_PERCENTAGE
    ? null
    : (String(fixedAmount ?? '').trim() ? parseAmount(fixedAmount) : 0);
  const hasPositiveAmount = (parsedPercentage ?? 0) > 0 || (parsedFixedAmount ?? 0) > 0;
  const hasPositiveCommission = !isCash && hasPositiveAmount;

  return {
    feeType: type,
    percentage: parsedPercentage,
    fixedAmount: parsedFixedAmount,
    hasPositiveAmount,
    hasPositiveCommission,
    commission: hasPositiveCommission
      ? {
          feeType: type,
          percentage: parsedPercentage,
          fixedAmount: parsedFixedAmount,
          currencyCode: String(currencyCode ?? '').trim(),
          isActive: true,
        }
      : null,
  };
}

/**
 * Client-side gate for the create CTA and form submit. Mirrors the numeric checks that used to
 * live inline so the button can stay neutral/disabled until the draft is viable.
 */
export function evaluatePaymentMethodDraft({
  name,
  isCash,
  feeType,
  percentage,
  fixedAmount,
  currencyCode,
}) {
  if (String(name ?? '').trim().length === 0) {
    return { valid: false, error: null };
  }

  const {
    feeType: normalizedFeeType,
    percentage: parsedPercentage,
    fixedAmount: parsedFixedAmount,
    hasPositiveAmount,
  } = buildPaymentMethodCommission({ isCash, feeType, percentage, fixedAmount, currencyCode });

  if (isCash && hasPositiveAmount) {
    return { valid: false, error: 'Un método de efectivo no puede tener comisión mayor que cero.' };
  }

  if (parsedPercentage !== null) {
    if (parsedPercentage < 0 || parsedPercentage > 100) {
      return { valid: false, error: 'El porcentaje de comisión debe ser mayor que 0 y menor o igual a 100.' };
    }
    if (normalizedFeeType === FEE_TYPE_COMBINED
      && (parsedFixedAmount ?? 0) > 0
      && !(parsedPercentage > 0)) {
      return { valid: false, error: 'El porcentaje de comisión debe ser mayor que 0 y menor o igual a 100.' };
    }
  }

  if (normalizedFeeType === FEE_TYPE_FIXED && !(parsedFixedAmount > 0)) {
    return { valid: false, error: 'El monto fijo por transacción debe ser mayor que 0.' };
  }

  if (parsedFixedAmount !== null && parsedFixedAmount < 0) {
    return { valid: false, error: 'El monto fijo por transacción debe ser mayor que 0.' };
  }

  if (hasPositiveAmount && !String(currencyCode ?? '').trim()) {
    return { valid: false, error: 'La moneda de la comisión es obligatoria.' };
  }

  return { valid: true, error: null };
}

function currencyPillClass(currency) {
  return currency === 'USD' ? 'ent-pill' : 'ent-pill is-accent';
}

export default function SettingsPaymentMethods({ methods, setMethods, setMessage, loadMethods, loadingMethods }) {
  const { profile } = useMonetaryProfile();
  const localCurrency = profile?.mode === 'Dual'
    ? profile?.secondaryCurrencyCode
    : profile?.primaryCurrencyCode;
  const feeCurrencyOptions = Array.from(new Set(['USD', localCurrency].filter(Boolean)));

  const [newMethodName, setNewMethodName] = useState('');
  const [newMethodIsCash, setNewMethodIsCash] = useState(false);
  const [newMethodRequiresRef, setNewMethodRequiresRef] = useState(false);
  const [newMethodAllowsRefundPayout, setNewMethodAllowsRefundPayout] = useState(false);
  const [newMethodAllowForChange, setNewMethodAllowForChange] = useState(true);
  const [newMethodAllowForRefund, setNewMethodAllowForRefund] = useState(true);
  const [newMethodFeeType, setNewMethodFeeType] = useState(FEE_TYPE_PERCENTAGE);
  const [newMethodPercentage, setNewMethodPercentage] = useState('');
  const [newMethodFixedAmount, setNewMethodFixedAmount] = useState('');
  const [newMethodFeeCurrency, setNewMethodFeeCurrency] = useState('USD');
  const [formOpen, setFormOpen] = useState(true);
  const [methodToDelete, setMethodToDelete] = useState(null);
  const [reorderingId, setReorderingId] = useState(null);
  const nameInputRef = useRef(null);

  const isSingle = profile?.mode === MONETARY_MODE_SINGLE;
  const commissionCurrency = isSingle ? (profile?.primaryCurrencyCode || 'USD') : newMethodFeeCurrency;
  const draft = evaluatePaymentMethodDraft({
    name: newMethodName,
    isCash: newMethodIsCash,
    feeType: newMethodFeeType,
    percentage: newMethodPercentage,
    fixedAmount: newMethodFixedAmount,
    currencyCode: commissionCurrency,
  });

  const handleToggleCash = async (method) => {
    const updated = { ...method, isCash: !method.isCash };
    setMethods((prev) => prev.map((m) => (m.id === method.id ? updated : m)));
    try {
      await updatePaymentMethod(method.id, updated);
      setMessage({ type: 'success', text: `Método "${method.name}" clasificado como ${updated.isCash ? 'Físico' : 'Digital'}.` });
    } catch (err) {
      console.error('[SettingsPage] Error actualizando tipo de método:', err);
      setMessage({ type: 'danger', text: err?.message || 'Error al cambiar tipo del método.' });
      loadMethods();
    }
  };

  const handleToggleActive = async (method) => {
    const updated = { ...method, isActive: !method.isActive };
    setMethods((prev) => prev.map((m) => (m.id === method.id ? updated : m)));
    try {
      await updatePaymentMethod(method.id, updated);
    } catch (err) {
      console.error('[SettingsPage] Error actualizando método:', err);
      setMessage({ type: 'danger', text: err?.message || 'Error al cambiar estado del método.' });
      loadMethods();
    }
  };

  // Wave 2 Money Refund (S2): mirrors the reference toggle; create/edit DTOs carry
  // allowsRefundPayout so only flagged methods are offered as refund payouts.
  const handleToggleRefundPayout = async (method) => {
    const updated = { ...method, allowsRefundPayout: !method.allowsRefundPayout };
    setMethods((prev) => prev.map((m) => (m.id === method.id ? updated : m)));
    try {
      await updatePaymentMethod(method.id, updated);
    } catch (err) {
      console.error('[SettingsPage] Error actualizando devoluciones de dinero:', err);
      setMessage({ type: 'danger', text: err?.message || 'Error al actualizar devoluciones de dinero.' });
      loadMethods();
    }
  };

  // AllowForChange/AllowForRefund (S11): independent flags persisted through the same PUT.
  // A missing field means true (entity default), so the toggle only flips an explicit value.
  const handleToggleAllowForChange = async (method) => {
    const updated = { ...method, allowForChange: method.allowForChange === false };
    setMethods((prev) => prev.map((m) => (m.id === method.id ? updated : m)));
    try {
      await updatePaymentMethod(method.id, updated);
    } catch (err) {
      console.error('[SettingsPage] Error actualizando vueltos:', err);
      setMessage({ type: 'danger', text: err?.message || 'Error al actualizar vueltos.' });
      loadMethods();
    }
  };

  const handleToggleAllowForRefund = async (method) => {
    const updated = { ...method, allowForRefund: method.allowForRefund === false };
    setMethods((prev) => prev.map((m) => (m.id === method.id ? updated : m)));
    try {
      await updatePaymentMethod(method.id, updated);
    } catch (err) {
      console.error('[SettingsPage] Error actualizando devoluciones:', err);
      setMessage({ type: 'danger', text: err?.message || 'Error al actualizar devoluciones.' });
      loadMethods();
    }
  };

  const handleToggleRef = async (method) => {
    const updated = { ...method, requiresReference: !method.requiresReference };
    setMethods((prev) => prev.map((m) => (m.id === method.id ? updated : m)));
    try {
      await updatePaymentMethod(method.id, updated);
    } catch (err) {
      console.error('[SettingsPage] Error actualizando método:', err);
      setMessage({ type: 'danger', text: err?.message || 'Error al actualizar configuración de referencia.' });
      loadMethods();
    }
  };

  /**
   * Reorders a method using the existing PUT contract (DisplayOrder is part of the update DTO).
   * Every row whose order changed is persisted, so legacy rows that shared DisplayOrder 0 are
   * normalized on the first move and a reload keeps the exact order the user just saw.
   */
  const handleMoveMethod = async (method, direction) => {
    const index = methods.findIndex((m) => m.id === method.id);
    const targetIndex = direction === 'up' ? index - 1 : index + 1;
    if (index < 0 || targetIndex < 0 || targetIndex >= methods.length || reorderingId !== null) return;

    const previous = methods;
    const reordered = [...methods];
    const [moved] = reordered.splice(index, 1);
    reordered.splice(targetIndex, 0, moved);
    const previousOrders = new Map(previous.map((item) => [item.id, Number(item.displayOrder) || 0]));
    const normalized = reordered.map((item, order) => ({ ...item, displayOrder: order }));
    const changed = normalized.filter((item) => previousOrders.get(item.id) !== item.displayOrder);

    setMethods(normalized);
    setReorderingId(method.id);
    try {
      for (const item of changed) {
        await updatePaymentMethod(item.id, item);
      }
      setMessage({ type: 'success', text: 'Orden de métodos de pago actualizado correctamente.' });
    } catch (err) {
      console.error('[SettingsPage] Error reordenando métodos de pago:', err);
      setMethods(previous);
      setMessage({ type: 'danger', text: err?.message || 'Error al reordenar los métodos de pago.' });
      loadMethods();
    } finally {
      setReorderingId(null);
    }
  };

  const handleDeleteMethod = (method) => {
    setMethodToDelete(method);
  };

  const confirmDeleteMethod = async () => {
    if (!methodToDelete) return;
    const method = methodToDelete;
    setMethodToDelete(null);

    setMethods((prev) => prev.filter((m) => m.id !== method.id));
    try {
      await deletePaymentMethod(method.id);
      setMessage({ type: 'success', text: `Método "${method.name}" eliminado correctamente.` });
    } catch (err) {
      console.error('[SettingsPage] Error eliminando método:', err);
      setMessage({ type: 'danger', text: err?.message || 'Error al eliminar método de pago.' });
      loadMethods();
    }
  };

  const handleAddMethod = async (e) => {
    e.preventDefault();

    const evaluation = evaluatePaymentMethodDraft({
      name: newMethodName,
      isCash: newMethodIsCash,
      feeType: newMethodFeeType,
      percentage: newMethodPercentage,
      fixedAmount: newMethodFixedAmount,
      currencyCode: commissionCurrency,
    });

    if (!evaluation.valid) {
      if (evaluation.error) setMessage({ type: 'danger', text: evaluation.error });
      return;
    }

    const { commission } = buildPaymentMethodCommission({
      isCash: newMethodIsCash,
      feeType: newMethodFeeType,
      percentage: newMethodPercentage,
      fixedAmount: newMethodFixedAmount,
      currencyCode: commissionCurrency,
    });

    try {
      const nextDisplayOrder = methods.reduce(
        (max, method) => Math.max(max, Number(method.displayOrder) || 0),
        0
      ) + 1;
      const dto = {
        name: newMethodName.trim(),
        isActive: true,
        isCash: newMethodIsCash,
        requiresReference: newMethodRequiresRef,
        allowsRefundPayout: newMethodAllowsRefundPayout,
        allowForChange: newMethodAllowForChange,
        allowForRefund: newMethodAllowForRefund,
        displayOrder: nextDisplayOrder,
        commission,
      };
      await createPaymentMethod(dto);
      setNewMethodName('');
      setNewMethodIsCash(false);
      setNewMethodRequiresRef(false);
      setNewMethodAllowsRefundPayout(false);
      setNewMethodAllowForChange(true);
      setNewMethodAllowForRefund(true);
      setNewMethodFeeType(FEE_TYPE_PERCENTAGE);
      setNewMethodPercentage('');
      setNewMethodFixedAmount('');
      setNewMethodFeeCurrency('USD');
      setMessage({ type: 'success', text: 'Nuevo método de pago agregado correctamente.' });
      loadMethods();
      window.dispatchEvent(new CustomEvent('onPaymentMethodFeesUpdated'));
    } catch (err) {
      console.error('[SettingsPage] Error agregando método:', err);
      setMessage({ type: 'danger', text: err?.message || 'Error al crear método de pago.' });
      loadMethods();
    }
  };

  const focusCreateForm = () => {
    nameInputRef.current?.scrollIntoView?.({ behavior: 'smooth', block: 'center' });
    nameInputRef.current?.focus();
  };

  const openCreateForm = () => {
    setFormOpen(true);
    window.setTimeout(focusCreateForm, 0);
  };

  const closeCreateForm = () => setFormOpen(false);

  const renderOrderButtons = (method, index) => (
    <div className="set-order-group">
      <button
        type="button"
        className="ent-btn-icon set-order-btn"
        onClick={() => handleMoveMethod(method, 'up')}
        disabled={index === 0 || reorderingId !== null || loadingMethods}
        title="Subir posición"
        aria-label={`Subir posición de ${method.name}`}
      >
        <ArrowUp size={15} />
      </button>
      <button
        type="button"
        className="ent-btn-icon set-order-btn"
        onClick={() => handleMoveMethod(method, 'down')}
        disabled={index === methods.length - 1 || reorderingId !== null || loadingMethods}
        title="Bajar posición"
        aria-label={`Bajar posición de ${method.name}`}
      >
        <ArrowDown size={15} />
      </button>
    </div>
  );

  return (
    <section className="set-card">
      <header className="set-card-head">
        <span className="set-card-icon" aria-hidden="true">
          <CreditCard size={18} />
        </span>
        <div className="set-card-heading">
          <h3 className="set-card-title">Métodos de Pago Aceptados</h3>
          <p className="set-card-subtitle">
            Configure la lista de métodos de pago y reordénelos según la prioridad en el Punto de Venta (POS).
          </p>
        </div>
        <div className="set-card-head-actions">
          <span className="ent-pill">
            {methods.length} {methods.length === 1 ? 'método' : 'métodos'}
          </span>
          <button
            type="button"
            className="ent-btn ent-btn-secondary"
            onClick={formOpen ? closeCreateForm : openCreateForm}
            disabled={loadingMethods}
          >
            {formOpen
              ? <X size={15} aria-hidden="true" />
              : <Plus size={15} aria-hidden="true" />}
            {formOpen ? 'Cerrar formulario' : 'Nuevo método'}
          </button>
          <button
            type="button"
            className="ent-btn ent-btn-secondary ent-btn-icon"
            onClick={loadMethods}
            disabled={loadingMethods}
            title="Recargar lista"
            aria-label="Recargar lista de métodos de pago"
          >
            <RefreshCw size={16} className={loadingMethods ? 'animate-spin' : ''} aria-hidden="true" />
          </button>
        </div>
      </header>

      {loadingMethods ? (
        <div className="ent-loading">
          <Loader2 className="animate-spin" size={20} aria-hidden="true" />
          <span>Cargando métodos de pago...</span>
        </div>
      ) : (
        <>
          <div className="settings-mobile-cards-view set-mobile-list">
            {methods.length === 0 ? (
              <div className="ent-empty">
                <span className="ent-empty-icon" aria-hidden="true">
                  <CreditCard size={24} />
                </span>
                <p className="ent-empty-title">Sin métodos de pago</p>
                <p className="ent-empty-subtitle">Agregue el primer medio de cobro para habilitarlo en el POS.</p>
              </div>
            ) : methods.map((method, index) => (
              <article key={method.id} className="settings-method-card set-method-card">
                <div className="set-method-card-head">
                  <div className="set-method-name">
                    <span className="set-method-name-text">{method.name}</span>
                    <span className={currencyPillClass(method.currency)}>{method.currency || 'Bs.S'}</span>
                  </div>
                  <div className="set-method-actions">
                    <button
                      type="button"
                      className={`ent-pill set-pill-button ${method.isActive ? 'is-success' : 'is-danger'}`}
                      onClick={() => handleToggleActive(method)}
                      title="Alternar estado activo"
                      aria-label={`Alternar estado activo para ${method.name}`}
                    >
                      {method.isActive ? 'Activo' : 'Inactivo'}
                    </button>
                    <button
                      type="button"
                      className="ent-btn-icon set-icon-danger"
                      onClick={() => handleDeleteMethod(method)}
                      title="Eliminar método de pago"
                      aria-label={`Eliminar método ${method.name}`}
                    >
                      <Trash2 size={15} />
                    </button>
                  </div>
                </div>

                <div className="set-method-card-meta">
                  <span className="set-method-meta-label">Tipo</span>
                  <button
                    type="button"
                    className={`ent-pill set-pill-button ${method.isCash ? 'is-success' : ''}`}
                    onClick={() => handleToggleCash(method)}
                    title="Clic para alternar entre Efectivo y Digital"
                    aria-label={`Cambiar tipo de ${method.name}. Actualmente ${method.isCash ? 'EFECTIVO' : 'DIGITAL'}`}
                  >
                    {method.isCash ? 'EFECTIVO' : 'DIGITAL'}
                  </button>
                  <span className="set-method-meta-label">Requiere Ref.</span>
                  <button
                    type="button"
                    className={`ent-pill set-pill-button ${method.requiresReference ? 'is-accent' : ''}`}
                    onClick={() => handleToggleRef(method)}
                    title="Alternar requerimiento de referencia"
                    aria-label={`Alternar requerimiento de referencia para ${method.name}`}
                  >
                    {method.requiresReference ? 'Sí' : 'No'}
                  </button>
                  <span className="set-method-meta-label">Devolución de dinero</span>
                  <button
                    type="button"
                    className={`ent-pill set-pill-button ${method.allowsRefundPayout ? 'is-accent' : ''}`}
                    onClick={() => handleToggleRefundPayout(method)}
                    title="Permitir para devoluciones de dinero"
                    aria-label={`Alternar devoluciones de dinero para ${method.name}`}
                  >
                    {method.allowsRefundPayout ? 'Sí' : 'No'}
                  </button>
                  <span className="set-method-meta-label">Vueltos</span>
                  <button
                    type="button"
                    className={`ent-pill set-pill-button ${method.allowForChange !== false ? 'is-accent' : ''}`}
                    onClick={() => handleToggleAllowForChange(method)}
                    title="Permitir para vueltos"
                    aria-label={`Alternar permiso para vueltos de ${method.name}`}
                    aria-pressed={method.allowForChange !== false}
                  >
                    {method.allowForChange !== false ? 'Sí' : 'No'}
                  </button>
                  <span className="set-method-meta-label">Devoluciones</span>
                  <button
                    type="button"
                    className={`ent-pill set-pill-button ${method.allowForRefund !== false ? 'is-accent' : ''}`}
                    onClick={() => handleToggleAllowForRefund(method)}
                    title="Permitir para devoluciones"
                    aria-label={`Alternar permiso para devoluciones de ${method.name}`}
                    aria-pressed={method.allowForRefund !== false}
                  >
                    {method.allowForRefund !== false ? 'Sí' : 'No'}
                  </button>
                  {renderOrderButtons(method, index)}
                </div>
              </article>
            ))}
          </div>

          <div className="settings-desktop-table-view">
            <div className="ent-table-card">
              <div className="ent-table-scroll">
                <table className="ent-table ent-table--caps set-table--payments">
                  <thead>
                    <tr>
                      <th className="is-center">Orden</th>
                      <th>Nombre del Método</th>
                      <th>Tipo</th>
                      <th>Moneda</th>
                      <th>Requiere Referencia</th>
                      <th>Devolución de dinero</th>
                      <th>Vueltos</th>
                      <th>Devoluciones</th>
                      <th>Estado Activo</th>
                      <th className="is-center" />
                    </tr>
                  </thead>
                  <tbody>
                    {methods.length === 0 ? (
                      <tr className="ent-empty-row">
                        <td colSpan={10} className="ent-empty-cell">
                          <div className="ent-empty">
                            <span className="ent-empty-icon" aria-hidden="true">
                              <CreditCard size={24} />
                            </span>
                            <p className="ent-empty-title">Sin métodos de pago</p>
                            <p className="ent-empty-subtitle">
                              Agregue el primer medio de cobro para habilitarlo en el POS.
                            </p>
                          </div>
                        </td>
                      </tr>
                    ) : methods.map((method, index) => (
                      <tr key={method.id} className={method.isActive ? undefined : 'set-row-inactive'}>
                        <td className="is-center">{renderOrderButtons(method, index)}</td>
                        <td className="ent-cell-main">{method.name}</td>
                        <td>
                          <button
                            type="button"
                            className={`ent-pill set-pill-button ${method.isCash ? 'is-success' : ''}`}
                            onClick={() => handleToggleCash(method)}
                            title="Clic para alternar entre Efectivo y Digital"
                            aria-label={`Cambiar tipo de método ${method.name}. Actualmente ${method.isCash ? 'EFECTIVO' : 'DIGITAL'}`}
                          >
                            {method.isCash ? 'EFECTIVO' : 'DIGITAL'}
                          </button>
                        </td>
                        <td>
                          <span className={currencyPillClass(method.currency)}>{method.currency || 'Bs.S'}</span>
                        </td>
                        <td>
                          <button
                            type="button"
                            className={`ent-pill set-pill-button ${method.requiresReference ? 'is-accent' : ''}`}
                            onClick={() => handleToggleRef(method)}
                            title="Alternar requerimiento de referencia"
                            aria-label={`Alternar requerimiento de referencia para ${method.name}`}
                          >
                            {method.requiresReference ? 'Sí' : 'No'}
                          </button>
                        </td>
                        <td>
                          <button
                            type="button"
                            className={`ent-pill set-pill-button ${method.allowsRefundPayout ? 'is-accent' : ''}`}
                            onClick={() => handleToggleRefundPayout(method)}
                            title="Permitir para devoluciones de dinero"
                            aria-label={`Permitir devoluciones de dinero para ${method.name}`}
                            aria-pressed={method.allowsRefundPayout ? 'true' : 'false'}
                          >
                            {method.allowsRefundPayout ? 'Sí' : 'No'}
                          </button>
                        </td>
                        <td>
                          <button
                            type="button"
                            className={`ent-pill set-pill-button ${method.allowForChange !== false ? 'is-accent' : ''}`}
                            onClick={() => handleToggleAllowForChange(method)}
                            title="Permitir para vueltos"
                            aria-label={`Alternar permiso para vueltos de ${method.name}`}
                            aria-pressed={method.allowForChange !== false}
                          >
                            {method.allowForChange !== false ? 'Sí' : 'No'}
                          </button>
                        </td>
                        <td>
                          <button
                            type="button"
                            className={`ent-pill set-pill-button ${method.allowForRefund !== false ? 'is-accent' : ''}`}
                            onClick={() => handleToggleAllowForRefund(method)}
                            title="Permitir para devoluciones"
                            aria-label={`Alternar permiso para devoluciones de ${method.name}`}
                            aria-pressed={method.allowForRefund !== false}
                          >
                            {method.allowForRefund !== false ? 'Sí' : 'No'}
                          </button>
                        </td>
                        <td>
                          <button
                            type="button"
                            className={`ent-pill set-pill-button ${method.isActive ? 'is-success' : 'is-danger'}`}
                            onClick={() => handleToggleActive(method)}
                            title="Alternar activación en POS"
                            aria-label={`Alternar activación para ${method.name}`}
                          >
                            {method.isActive ? 'Activo' : 'Inactivo'}
                          </button>
                        </td>
                        <td className="is-center">
                          <div className="set-row-actions">
                            <button
                              type="button"
                              className="ent-btn-icon set-icon-danger"
                              onClick={() => handleDeleteMethod(method)}
                              title="Eliminar método de pago"
                              aria-label={`Eliminar método ${method.name}`}
                            >
                              <Trash2 size={15} />
                            </button>
                          </div>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </div>
          </div>
        </>
      )}

      {formOpen && (
        <form onSubmit={handleAddMethod} className="set-form-panel">
          <div className="set-form-head">
            <h4 className="set-form-title">Nuevo método de pago</h4>
            <p className="set-form-subtitle">
              Registre el medio de cobro y, si corresponde, la comisión que asume el negocio por su uso.
            </p>
          </div>

          <div className="set-form-grid set-form-grid--identity">
            <div className="form-group">
              <label className="form-label" htmlFor="pm-new-name">
                Nombre del método <span className="set-required" aria-hidden="true">*</span>
              </label>
              <input
                id="pm-new-name"
                ref={nameInputRef}
                type="text"
                className="ent-input set-control"
                placeholder="Ej. Pago Móvil Banesco"
                value={newMethodName}
                onChange={(e) => setNewMethodName(e.target.value)}
                required
              />
            </div>
            <div className="set-check-field">
              <label className="set-check-label" title="Desmarcado por defecto: se creará como Digital">
                <input
                  type="checkbox"
                  checked={newMethodIsCash}
                  onChange={(e) => {
                    setNewMethodIsCash(e.target.checked);
                    if (e.target.checked) {
                      setNewMethodPercentage('');
                      setNewMethodFixedAmount('');
                    }
                  }}
                />
                <span>Es efectivo (físico)</span>
              </label>
            </div>
            <div className="set-check-field">
              <label className="set-check-label">
                <input
                  type="checkbox"
                  checked={newMethodRequiresRef}
                  onChange={(e) => setNewMethodRequiresRef(e.target.checked)}
                />
                <span>Requiere referencia</span>
              </label>
            </div>
            <div className="set-check-field">
              <label className="set-check-label">
                <input
                  type="checkbox"
                  checked={newMethodAllowsRefundPayout}
                  onChange={(e) => setNewMethodAllowsRefundPayout(e.target.checked)}
                />
                <span>Permitir para devoluciones de dinero</span>
              </label>
            </div>
            <div className="set-check-field">
              <label className="set-check-label">
                <input
                  type="checkbox"
                  checked={newMethodAllowForChange}
                  onChange={(e) => setNewMethodAllowForChange(e.target.checked)}
                />
                <span>Permitir para vueltos</span>
              </label>
            </div>
            <div className="set-check-field">
              <label className="set-check-label">
                <input
                  type="checkbox"
                  checked={newMethodAllowForRefund}
                  onChange={(e) => setNewMethodAllowForRefund(e.target.checked)}
                />
                <span>Permitir para devoluciones</span>
              </label>
            </div>
          </div>

          <div className="set-callout set-callout--info set-form-margin">
            <div>
              <span className="set-callout-title">Comisión del método (opcional)</span>
              <p>
                Es un costo del negocio. Nunca se suma al cliente ni al cobro. El mantenimiento de
                cuenta y los gastos mensuales del POS no se ingresan acá: se registran como gasto
                operativo del período.
              </p>
            </div>
          </div>

          <div className={`set-form-grid set-form-grid--commission${isSingle ? ' is-single' : ''}`}>
            <div className="form-group">
              <label className="form-label" htmlFor="pm-new-fee-type">Tipo de comisión</label>
              <select
                id="pm-new-fee-type"
                className="ent-select set-control"
                value={newMethodFeeType}
                onChange={(e) => setNewMethodFeeType(Number(e.target.value))}
                disabled={newMethodIsCash}
              >
                {FEE_TYPE_OPTIONS.map((option) => (
                  <option key={option.value} value={option.value}>{option.label}</option>
                ))}
              </select>
            </div>
            <div className="form-group">
              <label className="form-label" htmlFor="pm-new-percentage">Porcentaje (%)</label>
              <input
                id="pm-new-percentage"
                type="text"
                inputMode="decimal"
                maxLength={PERCENTAGE_MAX_LENGTH}
                className="ent-input set-control"
                placeholder="0,75"
                value={newMethodPercentage}
                onChange={(e) => setNewMethodPercentage(sanitizeDecimalInput(e.target.value, { maxDecimals: 2, maxLength: PERCENTAGE_MAX_LENGTH }))}
                onPaste={(e) => {
                  e.preventDefault();
                  setNewMethodPercentage(sanitizeDecimalInput(e.clipboardData?.getData('text') ?? '', { maxDecimals: 2, maxLength: PERCENTAGE_MAX_LENGTH }));
                }}
                disabled={newMethodIsCash || newMethodFeeType === FEE_TYPE_FIXED}
              />
            </div>
            <div className="form-group">
              <label className="form-label" htmlFor="pm-new-fixed">Fijo por transacción</label>
              <input
                id="pm-new-fixed"
                type="text"
                inputMode="decimal"
                maxLength={15}
                className="ent-input set-control"
                placeholder="0,00"
                value={newMethodFixedAmount}
                onChange={(e) => setNewMethodFixedAmount(sanitizeDecimalInput(e.target.value, { maxDecimals: 2 }))}
                onPaste={(e) => {
                  e.preventDefault();
                  setNewMethodFixedAmount(sanitizeDecimalInput(e.clipboardData?.getData('text') ?? '', { maxDecimals: 2 }));
                }}
                disabled={newMethodIsCash || newMethodFeeType === FEE_TYPE_PERCENTAGE}
              />
            </div>
            {!isSingle && (
              <div className="form-group">
                <label className="form-label" htmlFor="pm-new-currency">Moneda de la comisión</label>
                <select
                  id="pm-new-currency"
                  className="ent-select set-control"
                  value={newMethodFeeCurrency}
                  onChange={(e) => setNewMethodFeeCurrency(e.target.value)}
                  disabled={newMethodIsCash}
                >
                  {feeCurrencyOptions.map((code) => (
                    <option key={code} value={code}>{code}</option>
                  ))}
                </select>
              </div>
            )}
          </div>

          <div className="set-form-actions">
            <button
              type="submit"
              className="ent-btn ent-btn-primary set-method-add-btn"
              disabled={!draft.valid || loadingMethods}
            >
              <Plus size={16} aria-hidden="true" /> Agregar
            </button>
          </div>
        </form>
      )}

      <ConfirmModal
        isOpen={!!methodToDelete}
        onClose={() => setMethodToDelete(null)}
        onConfirm={confirmDeleteMethod}
        title="¿Eliminar método de pago?"
        message={`¿Está seguro de eliminar el método de pago "${methodToDelete?.name}"? Si posee transacciones históricas registradas, será archivado de forma segura sin afectar reportes ni auditorías.`}
        confirmText="Eliminar Método"
        cancelText="Cancelar"
        variant="danger"
      />
    </section>
  );
}
