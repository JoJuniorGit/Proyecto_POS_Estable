import { useEffect, useState } from 'react';
import { Package, ShieldAlert } from 'lucide-react';
import { getAllowNegativeStock, setAllowNegativeStock } from '../../services/settingsApi';
import { getAdvanceExpirationDays, setAdvanceExpirationDays } from '../../services/customerCreditApi';
import { getReturnWindowDays, setReturnWindowDays } from '../../services/salesReturnApi';

const MAX_DAYS = 3650;

function parseDays(raw) {
  const parsed = Number.parseInt(String(raw ?? '').trim(), 10);
  if (!Number.isInteger(parsed) || parsed < 0 || parsed > MAX_DAYS) return null;
  return parsed;
}

export default function SettingsInventoryRules({ isAdmin, setMessage }) {
  const [allowNegativeStock, setAllowNegativeStockState] = useState(false);
  const [savingStock, setSavingStock] = useState(false);
  const [advanceDays, setAdvanceDaysState] = useState('0');
  const [savingAdvance, setSavingAdvance] = useState(false);
  const [returnDays, setReturnDaysState] = useState('0');
  const [savingReturn, setSavingReturn] = useState(false);
  const [advanceError, setAdvanceError] = useState('');
  const [returnError, setReturnError] = useState('');

  useEffect(() => {
    const controller = new AbortController();
    getAllowNegativeStock(controller.signal)
      .then(setAllowNegativeStockState)
      .catch(() => {});
    getAdvanceExpirationDays()
      .then((days) => setAdvanceDaysState(String(days ?? 0)))
      .catch(() => {});
    getReturnWindowDays()
      .then((days) => setReturnDaysState(String(days ?? 0)))
      .catch(() => {});
    return () => controller.abort();
  }, []);

  const handleToggleNegativeStock = async (event) => {
    const next = event.target.checked;
    setAllowNegativeStockState(next);
    setSavingStock(true);
    try {
      const saved = await setAllowNegativeStock(next);
      setAllowNegativeStockState(saved);
      setMessage?.({
        type: 'success',
        text: saved
          ? 'Stock negativo habilitado: el POS podrá facturar artículos sin existencias.'
          : 'Stock negativo deshabilitado: el POS bloqueará ventas sin existencias.',
      });
    } catch (err) {
      setAllowNegativeStockState(!next);
      setMessage?.({ type: 'danger', text: err?.message || 'No se pudo actualizar el control de existencias.' });
    } finally {
      setSavingStock(false);
    }
  };

  const handleSaveAdvance = async (event) => {
    event.preventDefault();
    const parsed = parseDays(advanceDays);
    if (parsed === null) {
      setAdvanceError(`Ingrese un entero entre 0 y ${MAX_DAYS} días.`);
      return;
    }
    setAdvanceError('');
    setSavingAdvance(true);
    try {
      const saved = await setAdvanceExpirationDays(parsed);
      setAdvanceDaysState(String(saved));
      setMessage?.({
        type: 'success',
        text: saved === 0
          ? 'Vigencia guardada: los anticipos nuevos no tendrán fecha de vencimiento.'
          : `Vigencia guardada: los anticipos nuevos vencerán tras ${saved} día(s).`,
      });
    } catch (err) {
      setMessage?.({ type: 'danger', text: err?.message || 'Error al guardar la vigencia de anticipos.' });
    } finally {
      setSavingAdvance(false);
    }
  };

  const handleSaveReturn = async (event) => {
    event.preventDefault();
    const parsed = parseDays(returnDays);
    if (parsed === null) {
      setReturnError(`Ingrese un entero entre 0 y ${MAX_DAYS} días.`);
      return;
    }
    setReturnError('');
    setSavingReturn(true);
    try {
      const saved = await setReturnWindowDays(parsed);
      setReturnDaysState(String(saved));
      setMessage?.({
        type: 'success',
        text: saved === 0
          ? 'Plazo guardado: las devoluciones no tendrán límite de días.'
          : `Plazo guardado: las devoluciones quedarán habilitadas durante ${saved} día(s) desde la emisión.`,
      });
    } catch (err) {
      setMessage?.({ type: 'danger', text: err?.message || 'Error al guardar el plazo de devoluciones.' });
    } finally {
      setSavingReturn(false);
    }
  };

  return (
    <>
      <section className="set-card">
        <header className="set-card-head">
          <span className="set-card-icon" aria-hidden="true">
            <Package size={18} />
          </span>
          <div className="set-card-heading">
            <h3 className="set-card-title">Control de Existencias en Cobro</h3>
            <p className="set-card-subtitle">
              Reglas que afectan la disponibilidad de stock al momento de cobrar.
            </p>
          </div>
          <div className="set-card-head-actions">
            <span className="ent-pill">Auto-guardado</span>
          </div>
        </header>

        <label className="set-check-label">
          <input
            type="checkbox"
            checked={allowNegativeStock}
            disabled={!isAdmin || savingStock}
            onChange={handleToggleNegativeStock}
          />
          <span>Permitir stock negativo</span>
        </label>
        <p className="ent-helper set-field-helper">
          Si se activa, las ventas pueden dejar existencias negativas al superar el stock disponible.
        </p>

        {allowNegativeStock && (
          <p className="set-callout set-callout--warning set-inline-error" role="status">
            <ShieldAlert size={16} aria-hidden="true" />
            <span>Aviso: el punto de venta permitirá facturar artículos sin stock disponible.</span>
          </p>
        )}
      </section>

      <section className="set-card">
        <h3 className="set-card-title">Vigencia de Anticipos y Saldo a Favor</h3>
        <p className="set-card-subtitle">
          Días de validez para los anticipos nuevos (0 = sin vencimiento). Cambiarlo no afecta lotes emitidos anteriormente.
        </p>
        <form className="set-form-grid set-form-grid--name" onSubmit={handleSaveAdvance} noValidate>
          <div className="set-form-field">
            <label className="form-label" htmlFor="advance-expiration-days">Vigencia de anticipos (días)</label>
            <input
              id="advance-expiration-days"
              type="number"
              min="0"
              max="3650"
              className="form-input"
              value={advanceDays}
              onChange={(e) => setAdvanceDaysState(e.target.value)}
              disabled={!isAdmin || savingAdvance}
              aria-invalid={advanceError ? 'true' : undefined}
              aria-describedby={advanceError ? 'advance-expiration-error' : undefined}
            />
          </div>
          <button type="submit" className="btn btn-primary set-submit" disabled={!isAdmin || savingAdvance}>
            {savingAdvance ? 'Guardando...' : 'Guardar vigencia'}
          </button>
        </form>
        {advanceError && (
          <p id="advance-expiration-error" className="set-callout set-callout--danger set-inline-error" role="alert">
            {advanceError}
          </p>
        )}
      </section>

      <section className="set-card">
        <h3 className="set-card-title">Plazo Máximo de Devoluciones (Días)</h3>
        <p className="set-card-subtitle">
          Ventana en días calendario desde la emisión de cada factura para admitir devoluciones o cambios (0 = sin límite de plazo).
        </p>
        <form className="set-form-grid set-form-grid--name" onSubmit={handleSaveReturn} noValidate>
          <div className="set-form-field">
            <label className="form-label" htmlFor="return-window-days">Plazo máximo (días)</label>
            <input
              id="return-window-days"
              type="number"
              min="0"
              max="3650"
              className="form-input"
              value={returnDays}
              onChange={(e) => setReturnDaysState(e.target.value)}
              disabled={!isAdmin || savingReturn}
              aria-invalid={returnError ? 'true' : undefined}
              aria-describedby={returnError ? 'return-window-error' : undefined}
            />
          </div>
          <button type="submit" className="btn btn-primary set-submit" disabled={!isAdmin || savingReturn}>
            {savingReturn ? 'Guardando...' : 'Guardar plazo'}
          </button>
        </form>
        {returnError && (
          <p id="return-window-error" className="set-callout set-callout--danger set-inline-error" role="alert">
            {returnError}
          </p>
        )}
      </section>
    </>
  );
}
