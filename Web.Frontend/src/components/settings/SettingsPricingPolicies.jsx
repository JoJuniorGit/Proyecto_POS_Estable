import { useEffect, useState } from 'react';
import { Tag } from 'lucide-react';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { MONETARY_MODE_SINGLE } from '../../utils/monetaryProfile';
import {
  CASH_ROUNDING_OPTIONS,
  DEFAULT_PRICING_POLICIES,
  USD_ROUNDING_OPTIONS,
  getPricingPolicies,
  setPricingPolicies,
} from '../../services/settingsApi';

export default function SettingsPricingPolicies({ isAdmin, setMessage }) {
  const { mode } = useMonetaryProfile();
  const isSingle = mode === MONETARY_MODE_SINGLE;
  const [policies, setPolicies] = useState(DEFAULT_PRICING_POLICIES);
  const [saving, setSaving] = useState(false);
  const [savedOnce, setSavedOnce] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    getPricingPolicies(controller.signal)
      .then(setPolicies)
      .catch(() => {});
    return () => controller.abort();
  }, []);

  const applyChange = async (patch) => {
    const next = { ...policies, ...patch };
    const previous = policies;
    setPolicies(next);
    setSaving(true);
    try {
      const saved = await setPricingPolicies(next);
      setPolicies(saved);
      setSavedOnce(true);
      setMessage?.({ type: 'success', text: 'Políticas de precios actualizadas.' });
    } catch (err) {
      setPolicies(previous);
      setMessage?.({ type: 'danger', text: err?.message || 'No se pudieron guardar las políticas de precios.' });
    } finally {
      setSaving(false);
    }
  };

  return (
    <section className="set-card">
      <header className="set-card-head">
        <span className="set-card-icon" aria-hidden="true">
          <Tag size={18} />
        </span>
        <div className="set-card-heading">
          <h3 className="set-card-title">Políticas de Precios y Redondeo</h3>
          <p className="set-card-subtitle">
            Reglas globales que precargan los selectores de redondeo al crear o editar productos, editar precios en masa y resolver facturas de proveedor.
          </p>
        </div>
        <div className="set-card-head-actions">
          <span className={`ent-pill${savedOnce ? ' is-success' : ''}`}>
            {savedOnce ? '✓ Guardado' : 'Autoguardado'}
          </span>
        </div>
      </header>

      <div className={`set-form-grid set-form-grid--fields${isSingle ? ' set-form-grid--single' : ''}`}>
        {!isSingle && (
          <div className="set-form-field">
            <label className="form-label" htmlFor="settings-usd-rounding">
              Redondeo divisa (Detal/Mayor)
            </label>
            <select
              id="settings-usd-rounding"
              className="ent-select set-control"
              value={policies.usdRoundingRule}
              disabled={!isAdmin || saving}
              onChange={(event) => applyChange({ usdRoundingRule: event.target.value })}
            >
              {USD_ROUNDING_OPTIONS.map((option) => (
                <option key={option.value} value={option.value}>{option.label}</option>
              ))}
            </select>
          </div>
        )}

        <div className="set-form-field">
          <label className="form-label" htmlFor="settings-cash-rounding">
            Redondeo efectivo Bs.S (proyección)
          </label>
          <select
            id="settings-cash-rounding"
            className="ent-select set-control"
            value={policies.cashBsRoundingRule}
            disabled={!isAdmin || saving}
            onChange={(event) => applyChange({ cashBsRoundingRule: event.target.value })}
          >
            {CASH_ROUNDING_OPTIONS.map((option) => (
              <option key={option.value} value={option.value}>{option.label}</option>
            ))}
          </select>
        </div>
      </div>

      <label className="set-check-label set-form-margin">
        <input
          type="checkbox"
          checked={policies.enforceMinimumMarginFloor}
          disabled={!isAdmin || saving}
          onChange={(event) => applyChange({ enforceMinimumMarginFloor: event.target.checked })}
        />
        <span>Protección de piso de margen</span>
      </label>
      <p className="ent-helper set-field-helper">
        Si se activa, el redondeo de precios nunca baja del margen objetivo del canal (protege la rentabilidad al aplicar reglas psicológicas o de efectivo).
      </p>
    </section>
  );
}
