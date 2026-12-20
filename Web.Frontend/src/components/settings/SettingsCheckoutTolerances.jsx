import { useEffect, useState } from 'react';
import { Scale } from 'lucide-react';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import {
  DEFAULT_CHECKOUT_TOLERANCES,
  getCheckoutTolerances,
  parseToleranceBsS,
  setCheckoutTolerances,
} from '../../services/settingsApi';

const FIELDS = [
  { key: 'saleUnderpaymentToleranceBsS', id: 'tol-sale-under', label: 'Impago en venta' },
  { key: 'saleOverpaymentToleranceBsS', id: 'tol-sale-over', label: 'Sobrepago sin vuelto' },
  { key: 'changeShortfallToleranceBsS', id: 'tol-change-short', label: 'Vuelto faltante (excedente)' },
  { key: 'changeOverpaymentToleranceBsS', id: 'tol-change-over', label: 'Sobre-vuelto permitido' },
];

function toFormStrings(dto) {
  return {
    saleUnderpaymentToleranceBsS: Number(dto.saleUnderpaymentToleranceBsS ?? 1).toFixed(2),
    saleOverpaymentToleranceBsS: Number(dto.saleOverpaymentToleranceBsS ?? 1).toFixed(2),
    changeShortfallToleranceBsS: Number(dto.changeShortfallToleranceBsS ?? 1).toFixed(2),
    changeOverpaymentToleranceBsS: Number(dto.changeOverpaymentToleranceBsS ?? 1).toFixed(2),
    applySaleTolerancesToElectronicMethods: dto.applySaleTolerancesToElectronicMethods === true,
  };
}

export function isCheckoutTolerancesDirty(form, saved) {
  if (form.applySaleTolerancesToElectronicMethods !== saved.applySaleTolerancesToElectronicMethods) {
    return true;
  }
  return FIELDS.some(({ key }) => {
    const parsed = parseToleranceBsS(form[key]);
    return parsed !== null && parsed !== saved[key];
  });
}

export default function SettingsCheckoutTolerances({ isAdmin, setMessage }) {
  const [form, setForm] = useState(() => toFormStrings(DEFAULT_CHECKOUT_TOLERANCES));
  const [saved, setSaved] = useState({ ...DEFAULT_CHECKOUT_TOLERANCES });
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');

  useEffect(() => {
    const controller = new AbortController();
    getCheckoutTolerances(controller.signal)
      .then((data) => {
        setSaved(data);
        setForm(toFormStrings(data));
      })
      .catch(() => {});
    return () => controller.abort();
  }, []);

  const hasInvalidField = FIELDS.some(({ key }) => parseToleranceBsS(form[key]) === null);
  const dirty = !hasInvalidField && isCheckoutTolerancesDirty(form, saved);

  const handleSave = async (event) => {
    event.preventDefault();
    const parsed = {
      applySaleTolerancesToElectronicMethods: form.applySaleTolerancesToElectronicMethods === true,
    };
    for (const { key } of FIELDS) {
      const value = parseToleranceBsS(form[key]);
      if (value === null) {
        setError('Cada tolerancia debe estar entre 0.00 y 50.00 Bs.S.');
        return;
      }
      parsed[key] = value;
    }

    setError('');
    setSaving(true);
    try {
      const updated = await setCheckoutTolerances(parsed);
      setSaved(updated);
      setForm(toFormStrings(updated));
      setMessage?.({ type: 'success', text: 'Tolerancias de cobro y vuelto actualizadas.' });
    } catch (err) {
      setMessage?.({ type: 'danger', text: err?.message || 'No se pudieron guardar las tolerancias.' });
    } finally {
      setSaving(false);
    }
  };

  return (
    <section className="set-card" data-testid="settings-checkout-tolerances-card">
      <header className="set-card-head">
        <span className="set-card-icon" aria-hidden="true">
          <Scale size={18} />
        </span>
        <div className="set-card-heading">
          <h3 className="set-card-title">Tolerancias de cobro y vuelto (Bs.S)</h3>
          <p className="set-card-subtitle">
            Márgenes fijos en Bs.S (0.00 desactiva cada regla; rango permitido 0.00–50.00 Bs.S).
          </p>
        </div>
      </header>

      <form onSubmit={handleSave} noValidate>
        <div className="set-inv-form">
          {FIELDS.map(({ key, id, label }) => {
            const invalid = parseToleranceBsS(form[key]) === null;
            return (
              <div className="set-form-field set-inv-days-field" key={key}>
                <label className="form-label" htmlFor={id}>{label}</label>
                <div className="set-inv-days-group">
                  <input
                    id={id}
                    type="text"
                    inputMode="decimal"
                    autoComplete="off"
                    maxLength={6}
                    className="set-inv-days-input"
                    value={form[key]}
                    onChange={(event) => {
                      const next = sanitizeDecimalInput(event.target.value, { maxDecimals: 2, maxLength: 6 });
                      setForm((prev) => ({ ...prev, [key]: next }));
                    }}
                    disabled={!isAdmin || saving}
                    aria-invalid={invalid ? 'true' : undefined}
                  />
                  <span className="set-inv-days-suffix">Bs.S</span>
                </div>
              </div>
            );
          })}
        </div>

        <label className="set-check-label" style={{ marginTop: '12px' }}>
          <input
            type="checkbox"
            className="set-inv-checkbox"
            checked={form.applySaleTolerancesToElectronicMethods}
            disabled={!isAdmin || saving}
            onChange={(event) => setForm((prev) => ({
              ...prev,
              applySaleTolerancesToElectronicMethods: event.target.checked,
            }))}
          />
          <span>Aplicar tolerancias de venta a métodos electrónicos</span>
        </label>
        <p className="ent-helper set-field-helper">
          Si está desactivado, las tolerancias de venta aplican solo cuando hay efectivo físico Bs.S. Nunca habilita vuelto físico por sobrepago electrónico.
        </p>

        <div style={{ display: 'flex', justifyContent: 'flex-end', marginTop: '12px' }}>
          <button
            type="submit"
            className={`set-inv-save${dirty ? ' is-active' : ''}`}
            disabled={!isAdmin || saving || !dirty}
          >
            {saving ? 'Guardando...' : 'Guardar tolerancias'}
          </button>
        </div>
      </form>

      {(error || hasInvalidField) && (
        <p className="set-callout set-callout--danger set-inline-error" role="alert">
          {error || 'Cada tolerancia debe estar entre 0.00 y 50.00 Bs.S.'}
        </p>
      )}
    </section>
  );
}
