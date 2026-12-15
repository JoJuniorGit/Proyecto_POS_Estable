import { useState, useEffect, useCallback } from 'react';
import { api } from '../services/api';
import { useAuth } from '../context/AuthContext';
import { useExchangeRate } from '../context/ExchangeRateContext';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { normalizeRole } from '../navigation/roleViews';
import { displayCurrencyCode, MONETARY_MODE_DUAL, normalizeMonetaryProfile } from '../utils/monetaryProfile';
import { formatNumberEs, parseAmount } from '../utils/formatters';
import { ceilToTwoDecimals } from '../utils/money';
import { sanitizeDecimalInput, RATE_MAX_LENGTH } from '../utils/inputSanitizers';
import { resolveLocalCurrencyProfile } from '../components/register/registerFormLogic';
import { RefreshCw, Save, Loader2, History, DollarSign, AlertTriangle, Lock } from 'lucide-react';
import RoleGuard from '../navigation/RoleGuard';
import { useTopbarConfig } from '../context/TopbarContext';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import './ExchangeRatePage.css';

export const HISTORY_LIMIT = 90;
export const HISTORY_PAGE_SIZE = 25;
export const EXCHANGE_RATE_HISTORY_ENDPOINT = `/api/exchange-rate/history?limit=${HISTORY_LIMIT}`;
export const MAX_RATE_DECIMALS = 4;

const OUTDATED_NOTICE = 'Tasa desactualizada: no se ha registrado una actualización en más de 24 horas. Sincronice con el BCV o ingrese la tasa oficial del día.';
const READ_ONLY_NOTICE = 'Modo Solo Lectura: Su cuenta tiene permisos de consulta. Los cambios e importaciones están bloqueados.';
const SYNC_ERROR_FALLBACK = 'No se pudo sincronizar la tasa con el BCV. Verifique la conexión o ingrese la tasa manualmente.';
const SAVE_SUCCESS_MESSAGE = 'Tasa de cambio actualizada correctamente.';
export const EXCHANGE_RATE_LIMIT_MESSAGE = 'La tasa redondeada no puede ser mayor o igual a 1.000.000.';
const VENEZUELA_TIME_ZONE = 'America/Caracas';
const EMPTY_VALUE = '—';

/** El espejo Web del RBAC: solo Admin escribe la tasa (Manager queda en solo lectura). */
export function canMutateExchangeRate(role) {
  return normalizeRole(role) === 'Admin';
}

/** La sincronización BCV y la carga manual BCV aplican únicamente al par USD/VES. */
export function isBcvExchangeRateProfile(monetaryProfile) {
  const normalized = normalizeMonetaryProfile(monetaryProfile);
  return normalized.mode === MONETARY_MODE_DUAL
    && normalized.primaryCurrencyCode === 'USD'
    && normalized.secondaryCurrencyCode === 'VES';
}

function formatPart(parts, type) {
  return parts.find((part) => part.type === type)?.value || '';
}

/**
 * Formatea un instante UTC en la zona de Venezuela como `dd/MM/yyyy · hh:mm a. m.`.
 * @param {string|Date|null|undefined} value
 * @returns {string|null}
 */
export function formatCaracasUpdatedAt(value) {
  if (!value) return null;
  const date = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(date.getTime())) return null;

  try {
    const parts = new Intl.DateTimeFormat('es-VE', {
      timeZone: VENEZUELA_TIME_ZONE,
      day: '2-digit',
      month: '2-digit',
      year: 'numeric',
      hour: '2-digit',
      minute: '2-digit',
      hour12: true,
    }).formatToParts(date);

    const day = formatPart(parts, 'day');
    const month = formatPart(parts, 'month');
    const year = formatPart(parts, 'year');
    const hour = formatPart(parts, 'hour');
    const minute = formatPart(parts, 'minute');
    const period = formatPart(parts, 'dayPeriod').replace(/\u00a0/g, ' ');

    if (!day || !month || !year || !hour || !minute) return null;
    return `${day}/${month}/${year} · ${hour}:${minute}${period ? ` ${period}` : ''}`;
  } catch {
    return null;
  }
}

function formatHistoryDate(value) {
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(String(value ?? ''));
  return match ? `${match[3]}/${match[2]}/${match[1]}` : EMPTY_VALUE;
}

function formatHistoryUpdatedAt(value) {
  const match = /^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})/.exec(String(value ?? ''));
  return match ? `${match[3]}/${match[2]}/${match[1]} ${match[4]}:${match[5]}` : EMPTY_VALUE;
}

function toFiniteNumber(value) {
  if (value === null || value === undefined || value === '') return null;
  const number = Number(value);
  return Number.isFinite(number) ? number : null;
}

/**
 * Presenta la tasa vigente con hasta 4 decimales en formato es-VE, sin truncarla a 2.
 */
export function formatExchangeRateInput(value) {
  const numeric = toFiniteNumber(value);
  if (numeric === null || numeric <= 0) return '';
  return formatNumberEs(numeric, MAX_RATE_DECIMALS);
}

/**
 * Valida el borrador manual: positivo, hasta 4 decimales, techo a 2 decimales < 1.000.000
 * (misma regla que el backend) y distinto de la tasa vigente.
 */
export function evaluateExchangeRateDraft(rawText, currentRate) {
  const text = String(rawText ?? '').trim();
  if (!text) return { valid: false, dirty: false, value: 0 };

  const decimalMatch = /[.,](\d+)$/.exec(text);
  if (decimalMatch && decimalMatch[1].length > MAX_RATE_DECIMALS) {
    return { valid: false, dirty: false, value: 0 };
  }

  const value = parseAmount(text, { mode: 'decimal' });
  if (!Number.isFinite(value) || value <= 0) {
    return { valid: false, dirty: false, value: 0 };
  }

  if (ceilToTwoDecimals(value) >= 1_000_000) {
    return { valid: false, dirty: false, value: 0, error: EXCHANGE_RATE_LIMIT_MESSAGE };
  }

  const current = toFiniteNumber(currentRate) ?? 0;
  return { valid: true, dirty: Math.abs(value - current) > 1e-9, value };
}

/**
 * Mapea el contrato `date`/`rate`/`updatedAtLocal` a filas presentacionales del historial.
 * Ordena descendente por fecha (defensivo), limita a 90 filas y calcula la variación contra la
 * fila inmediatamente anterior (más antigua). La primera fila es la tasa `Vigente`.
 * @param {Array<object>} history
 * @returns {Array<object>}
 */
export function buildHistoryRows(history) {
  const normalized = (Array.isArray(history) ? history : [])
    .map((item) => ({
      date: item?.date ?? item?.Date ?? null,
      rate: toFiniteNumber(item?.rate ?? item?.Rate),
      updatedAtLocal: item?.updatedAtLocal ?? item?.UpdatedAtLocal ?? null,
    }))
    .filter((item) => item.date !== null && item.date !== undefined && item.rate !== null);

  normalized.sort((left, right) => String(right.date).localeCompare(String(left.date)));
  const visible = normalized.slice(0, HISTORY_LIMIT);

  return visible.map((item, index) => {
    const previous = index + 1 < visible.length ? visible[index + 1] : null;
    const variation = previous ? item.rate - previous.rate : null;
    const isCurrent = index === 0;

    return {
      date: item.date,
      rate: item.rate,
      updatedAtLocal: item.updatedAtLocal,
      dateDisplay: formatHistoryDate(item.date),
      rateDisplay: formatNumberEs(item.rate, 4),
      variationDisplay: variation === null
        ? EMPTY_VALUE
        : variation > 0
          ? `+${formatNumberEs(variation, 4)}`
          : formatNumberEs(variation, 4),
      variationTone: variation === null
        ? 'muted'
        : variation > 0 ? 'positive' : variation < 0 ? 'negative' : 'neutral',
      updatedAtDisplay: formatHistoryUpdatedAt(item.updatedAtLocal),
      isCurrent,
      statusLabel: isCurrent ? 'Vigente' : 'Histórica',
    };
  });
}

/**
 * Tabla presentacional del historial (sin efectos) para poder montarla en tests SSR.
 */
export function ExchangeRateHistory({
  rows = [],
  loading = false,
  page = 1,
  pageSize = HISTORY_PAGE_SIZE,
  onPageChange,
}) {
  const totalPages = Math.max(1, Math.ceil(rows.length / pageSize));
  const safePage = rows.length === 0 ? 1 : Math.min(Math.max(1, page), totalPages);
  const visibleRows = rows.slice((safePage - 1) * pageSize, safePage * pageSize);

  return (
    <section className="ent-table-card xr-history-card">
      <div className="ent-table-header-strip">
        <div>
          <h3>Historial de Tasas</h3>
          <p>Registro de tasas oficiales sincronizadas o ingresadas manualmente.</p>
        </div>
        <span className="ent-pagination-count xr-history-count">
          {rows.length} {rows.length === 1 ? 'registro' : 'registros'}
        </span>
      </div>

      {loading ? (
        <div className="ent-loading">
          <Loader2 size={18} className="animate-spin" aria-hidden="true" />
          Cargando historial...
        </div>
      ) : rows.length === 0 ? (
        <div className="ent-empty">
          <span className="ent-empty-icon" aria-hidden="true">
            <History size={24} />
          </span>
          <p className="ent-empty-title">Sin historial de tasas</p>
          <p className="ent-empty-subtitle">No hay registros de cambios de tasa.</p>
        </div>
      ) : (
        <div className="ent-table-scroll xr-table-scroll">
          <table className="ent-table ent-table--caps xr-history-table">
            <thead>
              <tr>
                <th>FECHA</th>
                <th className="is-right">TASA</th>
                <th className="is-right">VARIACIÓN</th>
                <th>ACTUALIZACIÓN</th>
                <th className="is-center">ESTADO</th>
              </tr>
            </thead>
            <tbody>
              {visibleRows.map((row, index) => (
                <tr
                  key={`${row.date}-${index}`}
                  className={row.isCurrent ? 'xr-history-current' : undefined}
                >
                  <td>{row.dateDisplay}</td>
                  <td className="ent-cell-num">{row.rateDisplay}</td>
                  <td className={`ent-cell-num xr-variation xr-variation-${row.variationTone}`}>
                    {row.variationDisplay}
                  </td>
                  <td>{row.updatedAtDisplay}</td>
                  <td className="is-center">
                    <span className={`ent-pill ${row.isCurrent ? 'is-success' : ''}`}>
                      {row.statusLabel}
                    </span>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {!loading && rows.length > 0 && (
        <EnterprisePagination
          currentPage={safePage}
          totalPages={totalPages}
          totalCount={rows.length}
          onPageChange={onPageChange}
          loading={loading}
          itemLabel="registros"
          itemLabelSingular="registro"
          pageSize={pageSize}
        />
      )}
    </section>
  );
}

export default function ExchangeRatePage() {
  return (
    <RoleGuard view="exchange" message="No tienes los permisos necesarios para modificar la Tasa de Cambio.">
      <ExchangeRatePageContent />
    </RoleGuard>
  );
}

function ExchangeRatePageContent() {
  const { user } = useAuth();
  const { exchangeRate, setExchangeRate, lastUpdated, setLastUpdated, isRateOutdated } = useExchangeRate();
  const { profile: monetaryProfile, formatSecondary } = useMonetaryProfile();
  const local = resolveLocalCurrencyProfile(monetaryProfile);
  const isDual = local.isDual;
  const isBcvProfile = isBcvExchangeRateProfile(monetaryProfile);
  const primaryLabel = displayCurrencyCode(monetaryProfile.primaryCurrencyCode) || 'USD';
  const localLabel = local.label || 'Bs.S';
  const canMutate = canMutateExchangeRate(user?.role);
  const lastUpdatedDisplay = formatCaracasUpdatedAt(lastUpdated);

  const [newRateText, setNewRateText] = useState('');
  const [historyRows, setHistoryRows] = useState([]);
  const [historyPage, setHistoryPage] = useState(1);
  const [loadingHistory, setLoadingHistory] = useState(false);
  const [isSaving, setIsSaving] = useState(false);
  const [isSyncing, setIsSyncing] = useState(false);
  const [isRefreshing, setIsRefreshing] = useState(false);
  const [message, setMessage] = useState(null);

  useEffect(() => {
    if (exchangeRate > 0) {
      setNewRateText(formatExchangeRateInput(exchangeRate));
    }
  }, [exchangeRate]);

  const loadHistory = useCallback(async () => {
    setLoadingHistory(true);
    try {
      const data = await api.get(EXCHANGE_RATE_HISTORY_ENDPOINT);
      setHistoryRows(buildHistoryRows(data));
      setHistoryPage(1);
    } catch (err) {
      console.error('[ExchangeRatePage] Error al cargar historial:', err);
    } finally {
      setLoadingHistory(false);
    }
  }, []);

  useEffect(() => {
    if (isBcvProfile) loadHistory();
  }, [isBcvProfile, loadHistory]);

  const handleRefresh = useCallback(async () => {
    setIsRefreshing(true);
    try {
      const data = await api.get('/api/exchange-rate/today');
      if (data?.value) {
        setExchangeRate(data.value);
        setLastUpdated(data.updatedAt || data.UpdatedAt || new Date().toISOString());
      }
      if (isBcvProfile) await loadHistory();
    } catch (err) {
      console.error('[ExchangeRatePage] Error al actualizar la tasa:', err);
    } finally {
      setIsRefreshing(false);
    }
  }, [isBcvProfile, loadHistory, setExchangeRate, setLastUpdated]);

  useTopbarConfig(() => ({
    icon: DollarSign,
    title: 'Tasa de Cambio',
    subtitle: isBcvProfile
      ? 'Sincronización automática cada 2 horas. También puede sincronizar a demanda o ingresar la tasa del día manualmente.'
      : isDual
        ? 'La sincronización BCV aplica solo a USD/VES. Consulte aquí la tasa vigente del par monetario.'
        : 'Información del régimen monetario activo.',
    actions: isDual ? (
      <>
        {isBcvProfile && <span className="ent-pill is-accent xr-mode-pill">Modo Híbrido</span>}
        <button
          type="button"
          className="ent-btn ent-btn-secondary ent-btn-sm"
          onClick={handleRefresh}
          disabled={isRefreshing || (isBcvProfile && loadingHistory)}
          title={isBcvProfile ? 'Actualizar tasa e historial' : 'Actualizar tasa vigente'}
        >
          <RefreshCw size={15} className={isRefreshing || (isBcvProfile && loadingHistory) ? 'spin' : ''} aria-hidden="true" />
          Actualizar
        </button>
      </>
    ) : null,
  }), [isBcvProfile, isDual, isRefreshing, loadingHistory, handleRefresh]);

  const rateDraft = evaluateExchangeRateDraft(newRateText, exchangeRate);
  const canSaveRate = isBcvProfile && !isSaving && rateDraft.valid && rateDraft.dirty;

  const handleSaveManual = async (e) => {
    e.preventDefault();
    if (!isBcvProfile) return;
    const draft = evaluateExchangeRateDraft(newRateText, exchangeRate);
    if (!draft.valid || !draft.dirty) return;

    setIsSaving(true);
    setMessage(null);
    try {
      const res = await api.post('/api/exchange-rate', { value: draft.value });
      if (res?.value) {
        setExchangeRate(res.value);
        setLastUpdated(res.updatedAt || res.UpdatedAt || new Date().toISOString());
        setMessage({ type: 'success', text: SAVE_SUCCESS_MESSAGE });
        loadHistory();
      }
    } catch (err) {
      console.error('[ExchangeRatePage] Error guardando tasa:', err);
      setMessage({ type: 'danger', text: err.message || 'No se pudo guardar la tasa.' });
    } finally {
      setIsSaving(false);
    }
  };

  const handleSyncBcv = async () => {
    if (!isBcvProfile) return;
    setIsSyncing(true);
    setMessage(null);
    try {
      const res = await api.post('/api/exchange-rate/sync-bcv');
      if (res?.value) {
        setExchangeRate(res.value);
        setNewRateText(formatExchangeRateInput(res.value));
        setLastUpdated(res.updatedAt || res.UpdatedAt || new Date().toISOString());
        setMessage({
          type: 'success',
          text: `Tasa sincronizada con BCV: ${formatSecondary(res.value, 4)}`,
        });
        loadHistory();
      }
    } catch (err) {
      console.error('[ExchangeRatePage] Error sincronizando BCV:', err);
      setMessage({
        type: 'danger',
        text: err.message || SYNC_ERROR_FALLBACK,
        canRetry: true,
      });
    } finally {
      setIsSyncing(false);
    }
  };

  // 8.211-T4b2b2b (S9): `Single` no opera tasa de cambio; se muestra un estado explícito y se
  // ocultan los controles de tasa actual/manual/sincronización/historial sin tocar el backend.
  if (!isDual) {
    return (
      <div className="ent-page xr-container">
        <div className="ent-card xr-single-notice" role="status">
          <AlertTriangle size={20} aria-hidden="true" />
          <p>
            {`El régimen monetario Single no utiliza tasa de cambio: los importes se expresan únicamente en ${localLabel}. No hay sincronización BCV ni carga manual disponibles. Opera siempre con tasa fija 1.`}
          </p>
        </div>
      </div>
    );
  }

  return (
    <div className="ent-page xr-container">

      {!isBcvProfile && (
        <div className="ent-card xr-single-notice" role="status">
          <AlertTriangle size={20} aria-hidden="true" />
          <p>
            {`La sincronización BCV y esta carga manual aplican únicamente al par USD/VES. Para el par ${primaryLabel}/${localLabel}, consulte o actualice la tasa manual desde la configuración del par de monedas.`}
          </p>
        </div>
      )}

      {isBcvProfile && isRateOutdated && (
        <div className="alert alert-warning xr-banner is-warning" role="alert">
          <AlertTriangle size={18} aria-hidden="true" />
          <span>{OUTDATED_NOTICE}</span>
        </div>
      )}

      {isBcvProfile && !canMutate && (
        <div className="alert alert-warning xr-banner is-warning" role="status">
          <Lock size={18} aria-hidden="true" />
          <span>{READ_ONLY_NOTICE}</span>
        </div>
      )}

      {isBcvProfile && message && (
        <div className={`alert alert-${message.type} xr-message`} role="status">
          <div>{message.text}</div>
          {canMutate && message.canRetry && (
            <div className="mt-2">
              <button
                type="button"
                className="ent-btn ent-btn-secondary ent-btn-sm"
                onClick={handleSyncBcv}
                disabled={isSyncing}
              >
                {isSyncing ? <Loader2 className="animate-spin" size={14} /> : <RefreshCw size={14} />}
                Reintentar
              </button>
            </div>
          )}
        </div>
      )}

      <div className="ent-card xr-card">
        <div className="xr-current-rate">
          <span className="xr-section-label">TASA VIGENTE</span>
          <div
            className="xr-rate-equation"
            aria-label={`1 ${primaryLabel} = ${formatNumberEs(exchangeRate || 0, 4)} ${localLabel}`}
          >
            <span className="xr-eq-unit" aria-hidden="true">1 {primaryLabel} =</span>
            <span className="xr-eq-value" aria-hidden="true">{formatNumberEs(exchangeRate || 0, 4)}</span>
            <span className="xr-eq-unit" aria-hidden="true">{localLabel}</span>
          </div>
          <div className="xr-updated-at">
            <span
              className={`xr-status-dot ${isRateOutdated ? 'xr-status-dot-warning' : 'xr-status-dot-ok'}`}
              aria-hidden="true"
            />
            <span>
              {lastUpdatedDisplay ? `Actualizada: ${lastUpdatedDisplay}` : 'Sin actualización registrada'}
            </span>
          </div>
        </div>

        {isBcvProfile && canMutate && (
          <form onSubmit={handleSaveManual} className="xr-manual-form">
            <label className="ent-field-label" htmlFor="xr-new-rate">Nueva tasa del día</label>
            <div className="xr-manual-controls">
              <div className="xr-rate-frame">
                <span className="xr-frame-affix">1 {primaryLabel} =</span>
                <input
                  id="xr-new-rate"
                  type="text"
                  inputMode="decimal"
                  maxLength={RATE_MAX_LENGTH}
                  className="xr-rate-input"
                  value={newRateText}
                  onChange={(e) => setNewRateText(sanitizeDecimalInput(e.target.value, { maxDecimals: MAX_RATE_DECIMALS, maxLength: RATE_MAX_LENGTH }))}
                  onPaste={(e) => {
                    e.preventDefault();
                    setNewRateText(sanitizeDecimalInput(e.clipboardData?.getData('text') ?? '', { maxDecimals: MAX_RATE_DECIMALS, maxLength: RATE_MAX_LENGTH }));
                  }}
                  aria-describedby="xr-rate-helper"
                  required
                />
                <span className="xr-frame-affix">{localLabel}</span>
              </div>
              <button type="submit" className="ent-btn ent-btn-primary" disabled={!canSaveRate}>
                {isSaving ? <Loader2 className="animate-spin" size={16} /> : <Save size={16} />}
                Guardar
              </button>
              <button type="button" className="ent-btn ent-btn-secondary" onClick={handleSyncBcv} disabled={isSyncing}>
                {isSyncing ? <Loader2 className="animate-spin" size={16} /> : <RefreshCw size={16} />}
                Sincronizar BCV
              </button>
            </div>
            <p id="xr-rate-helper" className="ent-helper xr-rate-helper">
              {rateDraft.error ?? 'Ingrese la tasa oficial del día con hasta 4 decimales, por ejemplo 924,3600.'}
            </p>
          </form>
        )}
      </div>

      {isBcvProfile && (
        <ExchangeRateHistory
          rows={historyRows}
          loading={loadingHistory}
          page={historyPage}
          onPageChange={setHistoryPage}
        />
      )}
    </div>
  );
}
