import { useEffect, useState } from 'react';
import { Banknote } from 'lucide-react';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import {
  getCashAdvanceCommission,
  parseCommissionPct,
  setCashAdvanceCommission,
} from '../../services/settingsApi';

const EMPTY_FORM = { transferCommissionPct: '0', cashCommissionPct: '0' };

export function isCashAdvanceCommissionDirty(form, saved) {
  return String(form?.transferCommissionPct ?? '') !== String(saved?.transferCommissionPct ?? '')
    || String(form?.cashCommissionPct ?? '') !== String(saved?.cashCommissionPct ?? '');
}

export default function SettingsCashAdvanceCommission({ isAdmin, setMessage }) {
  const [form, setForm] = useState(EMPTY_FORM);
  const [savedForm, setSavedForm] = useState(EMPTY_FORM);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');

  useEffect(() => {
    const controller = new AbortController();
    getCashAdvanceCommission(controller.signal)
      .then((data) => {
        const loaded = {
          transferCommissionPct: String(data.transferCommissionPct),
          cashCommissionPct: String(data.cashCommissionPct),
        };
        setForm(loaded);
        setSavedForm(loaded);
      })
      .catch(() => {});
    return () => controller.abort();
  }, []);

  const dirty = isCashAdvanceCommissionDirty(form, savedForm);

  const handleSave = async (event) => {
    event.preventDefault();
    const transfer = parseCommissionPct(form.transferCommissionPct);
    const cash = parseCommissionPct(form.cashCommissionPct);
    if (transfer === null || cash === null) {
      setError('Ambas comisiones deben ser mayores a 0 y menores o iguales a 100.');
      return;
    }
    setError('');
    setSaving(true);
    try {
      const saved = await setCashAdvanceCommission({
        transferCommissionPct: transfer,
        cashCommissionPct: cash,
      });
      const savedValues = {
        transferCommissionPct: String(saved.transferCommissionPct),
        cashCommissionPct: String(saved.cashCommissionPct),
      };
      setForm(savedValues);
      setSavedForm(savedValues);
      setMessage?.({ type: 'success', text: 'Comisiones de adelanto actualizadas.' });
    } catch (err) {
      setMessage?.({ type: 'danger', text: err?.message || 'No se pudieron guardar las comisiones de adelanto.' });
    } finally {
      setSaving(false);
    }
  };

  return (
    <section className="set-card">
      <header className="set-card-head">
        <span className="set-card-icon" aria-hidden="true">
          <Banknote size={18} />
        </span>
        <div className="set-card-heading">
          <h3 className="set-card-title">Comisiones de Adelanto de Efectivo</h3>
          <p className="set-card-subtitle">
            Parámetros operativos para adelantos de caja. La comisión se aplica al monto entregado.
          </p>
        </div>
      </header>

      <form className="set-form-grid set-form-grid--fields" onSubmit={handleSave} noValidate>
        <div className="set-form-field">
          <label className="form-label" htmlFor="settings-transfer-commission">
            Transferencia / Pago Móvil (%)
          </label>
          <input
            id="settings-transfer-commission"
            type="text"
            inputMode="decimal"
            maxLength={6}
            className="form-input"
            value={form.transferCommissionPct}
            disabled={!isAdmin || saving}
            onChange={(event) => setForm((f) => ({ ...f, transferCommissionPct: sanitizeDecimalInput(event.target.value, { maxDecimals: 2, maxLength: 6 }) }))}
            onPaste={(event) => {
              event.preventDefault();
              setForm((f) => ({ ...f, transferCommissionPct: sanitizeDecimalInput(event.clipboardData?.getData('text') ?? '', { maxDecimals: 2, maxLength: 6 }) }));
            }}
            aria-invalid={error ? 'true' : undefined}
            aria-describedby={error ? 'cash-commission-error' : undefined}
          />
        </div>

        <div className="set-form-field">
          <label className="form-label" htmlFor="settings-cash-commission">
            Efectivo (%)
          </label>
          <input
            id="settings-cash-commission"
            type="text"
            inputMode="decimal"
            maxLength={6}
            className="form-input"
            value={form.cashCommissionPct}
            disabled={!isAdmin || saving}
            onChange={(event) => setForm((f) => ({ ...f, cashCommissionPct: sanitizeDecimalInput(event.target.value, { maxDecimals: 2, maxLength: 6 }) }))}
            onPaste={(event) => {
              event.preventDefault();
              setForm((f) => ({ ...f, cashCommissionPct: sanitizeDecimalInput(event.clipboardData?.getData('text') ?? '', { maxDecimals: 2, maxLength: 6 }) }));
            }}
            aria-invalid={error ? 'true' : undefined}
            aria-describedby={error ? 'cash-commission-error' : undefined}
          />
        </div>

        <button
          type="submit"
          className={`btn ${dirty ? 'btn-primary' : 'btn-outline'} set-submit`}
          disabled={!isAdmin || saving || !dirty}
        >
          {saving ? 'Guardando...' : 'Guardar comisiones'}
        </button>
      </form>

      {error && (
        <p id="cash-commission-error" className="set-callout set-callout--danger set-inline-error" role="alert">
          {error}
        </p>
      )}
    </section>
  );
}
