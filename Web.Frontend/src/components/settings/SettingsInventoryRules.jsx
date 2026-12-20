import { useEffect, useState } from 'react';
import { Banknote, CalendarClock, Package, RotateCcw, ShieldAlert } from 'lucide-react';
import {
  getAllowNegativeStock,
  getAutoBsSChangeEnabled,
  setAllowNegativeStock,
  setAutoBsSChangeEnabled,
} from '../../services/settingsApi';
import { getAdvanceExpirationDays, setAdvanceExpirationDays } from '../../services/customerCreditApi';
import { getReturnWindowDays, setReturnWindowDays } from '../../services/salesReturnApi';
import SettingsCheckoutTolerances from './SettingsCheckoutTolerances';
import './SettingsInventoryRules.css';

const MAX_DAYS = 3650;

export function parseDays(raw) {
  const normalized = String(raw ?? '').trim();
  if (!/^\d+$/.test(normalized)) return null;
  const parsed = Number(normalized);
  if (!Number.isInteger(parsed) || parsed > MAX_DAYS) return null;
  return parsed;
}

export function sanitizeDaysInput(raw) {
  return String(raw ?? '').replace(/\D/g, '');
}

export function isDaysDirty(raw, savedValue) {
  const parsed = parseDays(raw);
  return parsed !== null && parsed !== savedValue;
}

export default function SettingsInventoryRules({ isAdmin, setMessage }) {
  const [allowNegativeStock, setAllowNegativeStockState] = useState(false);
  const [savingStock, setSavingStock] = useState(false);
  const [autoBsSChangeEnabled, setAutoBsSChangeEnabledState] = useState(true);
  const [savingAutoChange, setSavingAutoChange] = useState(false);
  const [advanceDays, setAdvanceDaysState] = useState('0');
  const [savedAdvanceDays, setSavedAdvanceDays] = useState(0);
  const [savingAdvance, setSavingAdvance] = useState(false);
  const [returnDays, setReturnDaysState] = useState('0');
  const [savedReturnDays, setSavedReturnDays] = useState(0);
  const [savingReturn, setSavingReturn] = useState(false);
  const [advanceError, setAdvanceError] = useState('');
  const [returnError, setReturnError] = useState('');

  useEffect(() => {
    const controller = new AbortController();
    getAllowNegativeStock(controller.signal)
      .then(setAllowNegativeStockState)
      .catch(() => {});
    getAutoBsSChangeEnabled(controller.signal)
      .then(setAutoBsSChangeEnabledState)
      .catch(() => {});
    getAdvanceExpirationDays()
      .then((days) => {
        setAdvanceDaysState(String(days ?? 0));
        setSavedAdvanceDays(parseDays(days) ?? 0);
      })
      .catch(() => {});
    getReturnWindowDays()
      .then((days) => {
        setReturnDaysState(String(days ?? 0));
        setSavedReturnDays(parseDays(days) ?? 0);
      })
      .catch(() => {});
    return () => controller.abort();
  }, []);

  const advanceDirty = isDaysDirty(advanceDays, savedAdvanceDays);
  const returnDirty = isDaysDirty(returnDays, savedReturnDays);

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

  const handleToggleAutoBsSChange = async (event) => {
    const next = event.target.checked;
    setAutoBsSChangeEnabledState(next);
    setSavingAutoChange(true);
    try {
      const saved = await setAutoBsSChangeEnabled(next);
      setAutoBsSChangeEnabledState(saved);
      setMessage?.({
        type: 'success',
        text: saved
          ? 'Vuelto automático para pagos en Bs.S habilitado: el sistema entregará el vuelto sin abrir el modal.'
          : 'Vuelto automático para pagos en Bs.S deshabilitado: el modal de vuelto se abrirá siempre.',
      });
    } catch (err) {
      setAutoBsSChangeEnabledState(!next);
      setMessage?.({ type: 'danger', text: err?.message || 'No se pudo actualizar la automatización del vuelto.' });
    } finally {
      setSavingAutoChange(false);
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
    if (!isDaysDirty(advanceDays, savedAdvanceDays)) return;
    setSavingAdvance(true);
    try {
      const saved = await setAdvanceExpirationDays(parsed);
      const nextSaved = parseDays(saved) ?? parsed;
      setAdvanceDaysState(String(nextSaved));
      setSavedAdvanceDays(nextSaved);
      setMessage?.({
        type: 'success',
        text: nextSaved === 0
          ? 'Vigencia guardada: los anticipos nuevos no tendrán fecha de vencimiento.'
          : `Vigencia guardada: los anticipos nuevos vencerán tras ${nextSaved} día(s).`,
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
    if (!isDaysDirty(returnDays, savedReturnDays)) return;
    setSavingReturn(true);
    try {
      const saved = await setReturnWindowDays(parsed);
      const nextSaved = parseDays(saved) ?? parsed;
      setReturnDaysState(String(nextSaved));
      setSavedReturnDays(nextSaved);
      setMessage?.({
        type: 'success',
        text: nextSaved === 0
          ? 'Plazo guardado: las devoluciones no tendrán límite de días.'
          : `Plazo guardado: las devoluciones quedarán habilitadas durante ${nextSaved} día(s) desde la emisión.`,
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
            <span className="ent-pill">Autoguardado</span>
          </div>
        </header>

        <label className="set-check-label">
          <input
            type="checkbox"
            className="set-inv-checkbox"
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
        <header className="set-card-head">
          <span className="set-card-icon" aria-hidden="true">
            <Banknote size={18} />
          </span>
          <div className="set-card-heading">
            <h3 className="set-card-title">Automatización de Vuelto</h3>
            <p className="set-card-subtitle">
              Controla si el sistema entrega automáticamente el vuelto o si pide distribuir los métodos en cada cobro.
            </p>
          </div>
          <div className="set-card-head-actions">
            <span className="ent-pill">Autoguardado</span>
          </div>
        </header>

        <label className="set-check-label">
          <input
            type="checkbox"
            className="set-inv-checkbox"
            checked={autoBsSChangeEnabled}
            disabled={!isAdmin || savingAutoChange}
            onChange={handleToggleAutoBsSChange}
          />
          <span>Automatizar vuelto para pagos en Bs.S</span>
        </label>
        <p className="ent-helper set-field-helper">
          Los pagos que involucren USD siempre abrirán el modal de vuelto.
        </p>
      </section>

      <SettingsCheckoutTolerances isAdmin={isAdmin} setMessage={setMessage} />

      <section className="set-card">
        <header className="set-card-head">
          <span className="set-card-icon" aria-hidden="true">
            <CalendarClock size={18} />
          </span>
          <div className="set-card-heading">
            <h3 className="set-card-title">Vigencia de Anticipos y Saldo a Favor</h3>
            <p className="set-card-subtitle">
              Días de validez para los anticipos nuevos (0 = sin vencimiento). Cambiarlo no afecta lotes emitidos anteriormente.
            </p>
          </div>
        </header>
        <form className="set-inv-form" onSubmit={handleSaveAdvance} noValidate>
          <div className="set-form-field set-inv-days-field">
            <label className="form-label" htmlFor="advance-expiration-days">Vigencia de anticipos</label>
            <div className="set-inv-days-group">
              <input
                id="advance-expiration-days"
                type="text"
                inputMode="numeric"
                pattern="[0-9]*"
                autoComplete="off"
                maxLength={4}
                className="set-inv-days-input"
                value={advanceDays}
                onChange={(event) => setAdvanceDaysState(sanitizeDaysInput(event.target.value))}
                onPaste={(event) => {
                  event.preventDefault();
                  setAdvanceDaysState(sanitizeDaysInput(event.clipboardData?.getData('text') ?? ''));
                }}
                disabled={!isAdmin || savingAdvance}
                aria-invalid={advanceError ? 'true' : undefined}
                aria-describedby={advanceError ? 'advance-expiration-error' : undefined}
              />
              <span className="set-inv-days-suffix">días</span>
            </div>
          </div>
          <button
            type="submit"
            className={`set-inv-save${advanceDirty ? ' is-active' : ''}`}
            disabled={!isAdmin || savingAdvance || !advanceDirty}
          >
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
        <header className="set-card-head">
          <span className="set-card-icon" aria-hidden="true">
            <RotateCcw size={18} />
          </span>
          <div className="set-card-heading">
            <h3 className="set-card-title">Plazo Máximo de Devoluciones</h3>
            <p className="set-card-subtitle">
              Ventana en días calendario desde la emisión de cada factura para admitir devoluciones o cambios (0 = sin límite de plazo).
            </p>
          </div>
        </header>
        <form className="set-inv-form" onSubmit={handleSaveReturn} noValidate>
          <div className="set-form-field set-inv-days-field">
            <label className="form-label" htmlFor="return-window-days">Plazo máximo</label>
            <div className="set-inv-days-group">
              <input
                id="return-window-days"
                type="text"
                inputMode="numeric"
                pattern="[0-9]*"
                autoComplete="off"
                maxLength={4}
                className="set-inv-days-input"
                value={returnDays}
                onChange={(event) => setReturnDaysState(sanitizeDaysInput(event.target.value))}
                onPaste={(event) => {
                  event.preventDefault();
                  setReturnDaysState(sanitizeDaysInput(event.clipboardData?.getData('text') ?? ''));
                }}
                disabled={!isAdmin || savingReturn}
                aria-invalid={returnError ? 'true' : undefined}
                aria-describedby={returnError ? 'return-window-error' : undefined}
              />
              <span className="set-inv-days-suffix">días</span>
            </div>
          </div>
          <button
            type="submit"
            className={`set-inv-save${returnDirty ? ' is-active' : ''}`}
            disabled={!isAdmin || savingReturn || !returnDirty}
          >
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
