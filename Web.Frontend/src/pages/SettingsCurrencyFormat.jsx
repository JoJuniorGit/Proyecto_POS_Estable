import { DollarSign } from 'lucide-react';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { MONETARY_MODE_SINGLE } from '../utils/monetaryProfile';

const CURRENCY_FORMAT_OPTIONS = [
  { value: 'Venezuelan', label: 'Venezolano Contable (1.234,56)' },
  { value: 'International', label: 'Internacional (1,234.56)' },
];

export default function SettingsCurrencyFormat({ currencyFormat, handleFormatChange, formatBsS, formatUSD }) {
  const { mode } = useMonetaryProfile();
  const isSingle = mode === MONETARY_MODE_SINGLE;

  return (
    <section className="set-card">
      <header className="set-card-head">
        <span className="set-card-icon" aria-hidden="true">
          <DollarSign size={18} />
        </span>
        <div className="set-card-heading">
          <h3 className="set-card-title">Formato Numérico y de Moneda</h3>
          <p className="set-card-subtitle">
            Seleccione el estándar de formato y visualización para montos monetarios en todo el sistema.
          </p>
        </div>
        <div className="set-card-head-actions">
          <span className="ent-pill">Autoguardado</span>
        </div>
      </header>

      <div className="set-currency-form">
        <div className="set-form-field">
          <label className="form-label" htmlFor="settings-currency-format">
            Formato de Moneda
          </label>
          <select
            id="settings-currency-format"
            className="ent-select set-control"
            value={currencyFormat}
            onChange={(event) => handleFormatChange(event.target.value)}
          >
            {CURRENCY_FORMAT_OPTIONS.map((option) => (
              <option key={option.value} value={option.value}>
                {option.label}
              </option>
            ))}
          </select>
        </div>

        <div className="set-preview-panel">
          <span className="set-preview-kicker">VISTA PREVIA EN VIVO</span>
          <div className="set-preview-items">
            <div className="set-preview-item">
              <span className="set-preview-label">Moneda Local</span>
              <span className="set-preview-value">{formatBsS(172786.94, 2)}</span>
            </div>
            {!isSingle && (
              <>
                <div className="set-preview-divider" aria-hidden="true" />
                <div className="set-preview-item">
                  <span className="set-preview-label">Divisa</span>
                  <span className="set-preview-value">{formatUSD(1250.5, 2)}</span>
                </div>
              </>
            )}
          </div>
        </div>
      </div>

      <p className="ent-helper set-field-helper">
        El formato se guarda automáticamente y se aplica a cierres, checkout, reportes y catálogo.
      </p>
    </section>
  );
}
