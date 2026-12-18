// F4-WU2 (Paso 14): dashboard web de rentabilidad. La vista es de solo lectura sobre el Estado
// de Resultados; las comisiones de medios de pago son costo del negocio y nunca se cargan al
// cliente. Los gráficos usan primitivas nativas SVG/CSS, sin librerías externas.
import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  AlertTriangle,
  Filter,
  Loader2,
  RefreshCw,
  TrendingUp,
} from 'lucide-react';
import RoleGuard from '../navigation/RoleGuard';
import { useTopbarConfig } from '../context/TopbarContext';
import { formatNumberEs } from '../utils/formatters';
import { resolveUserFacingError } from '../utils/userFacingError';
import {
  PROFITABILITY_GROUP_BY,
  PROFITABILITY_PRESET,
  PROFITABILITY_SALE_TYPE,
  PROFITABILITY_VIEW_MODE,
  exportProfitability,
  getProfitabilitySummary,
  saveProfitabilityExport,
} from '../services/profitabilityApi';
import './ProfitabilityPage.css';

const PRESET_OPTIONS = Object.freeze([
  { value: PROFITABILITY_PRESET.Today, label: 'Hoy' },
  { value: PROFITABILITY_PRESET.Yesterday, label: 'Ayer' },
  { value: PROFITABILITY_PRESET.Week, label: 'Semana' },
  { value: PROFITABILITY_PRESET.Month, label: 'Mes' },
  { value: PROFITABILITY_PRESET.Custom, label: 'Personalizado' },
]);

const GROUP_BY_OPTIONS = Object.freeze([
  { value: PROFITABILITY_GROUP_BY.Hour, label: 'Hora' },
  { value: PROFITABILITY_GROUP_BY.Day, label: 'Día' },
  { value: PROFITABILITY_GROUP_BY.Week, label: 'Semana' },
  { value: PROFITABILITY_GROUP_BY.Month, label: 'Mes' },
]);

const SALE_TYPE_OPTIONS = Object.freeze([
  { value: '', label: 'Todos' },
  { value: String(PROFITABILITY_SALE_TYPE.Merchandise), label: 'Mercancía' },
  { value: String(PROFITABILITY_SALE_TYPE.CashAdvance), label: 'Avance de efectivo' },
  { value: String(PROFITABILITY_SALE_TYPE.Service), label: 'Servicio' },
]);

const VIEW_MODE_OPTIONS = Object.freeze([
  { value: PROFITABILITY_VIEW_MODE.Accrued, label: 'Devengado' },
  { value: PROFITABILITY_VIEW_MODE.Realized, label: 'Percibido' },
  { value: PROFITABILITY_VIEW_MODE.Both, label: 'Ambos' },
]);

// El formato interno de Excel sigue siendo `xlsx` para la API; la UI lo rotula `Excel`.
const EXPORT_FORMATS = Object.freeze(['csv', 'xlsx', 'pdf']);
const EXPORT_LABELS = Object.freeze({ csv: 'CSV', xlsx: 'Excel', pdf: 'PDF' });

/**
 * Reparte los KPIs de detalle en la grilla de 12 columnas sin dejar huecos: las filas
 * completas de 4 usan span 3 y el remanente restante se divide en partes iguales.
 */
export function kpiSpanClass(index, count) {
  const total = Math.max(0, Number(count) || 0);
  const remainder = total % 4;
  if (remainder === 0 || index < total - remainder) return 'kpi-span-3';
  return `kpi-span-${12 / remainder}`;
}

export function formatProfitabilityMoney(summary, value) {
  const symbol = summary?.reportCurrencySymbol || '$';
  return `${symbol} ${formatNumberEs(Number(value) || 0, 2)}`;
}

export function formatProfitabilityPercent(value) {
  return `${formatNumberEs(Number(value) || 0, 2)} %`;
}

export function hasCoverageWarnings(coverage = {}) {
  return Number(coverage.unknownCostRevenue) > 0
    || Number(coverage.unknownCostLinesCount) > 0
    || Number(coverage.unknownFeePaymentAmount) > 0
    || Number(coverage.unknownFeePaymentsCount) > 0;
}

export function isProfitabilityEmpty(summary) {
  if (!summary) return false;
  const breakdown = summary.breakdown || {};
  const collections = [
    breakdown.series,
    breakdown.paymentMethods,
    breakdown.categories,
    breakdown.products,
    breakdown.sellers,
    summary.alerts,
    breakdown.alerts,
  ];
  return collections.every((list) => !Array.isArray(list) || list.length === 0);
}

function todayInputValue() {
  const now = new Date();
  return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
}

function mergeOptions(previous, summary) {
  const mergeList = (current, incoming, idKey, labelKey) => {
    const map = new Map((current || []).map((item) => [String(item.value), item]));
    for (const item of incoming || []) {
      const id = item?.[idKey];
      const label = item?.[labelKey];
      if (id === null || id === undefined || id === 0 || !label) continue;
      map.set(String(id), { value: String(id), label });
    }
    return [...map.values()].sort((left, right) => left.label.localeCompare(right.label, 'es'));
  };

  return {
    categories: mergeList(
      previous?.categories,
      summary?.breakdown?.categories,
      'categoryId',
      'categoryName'
    ),
    products: mergeList(
      previous?.products,
      summary?.breakdown?.products,
      'productId',
      'productName'
    ),
    sellers: mergeList(
      previous?.sellers,
      summary?.breakdown?.sellers,
      'cashierId',
      'cashierName'
    ),
  };
}

export default function ProfitabilityPage() {
  return (
    <RoleGuard
      view="profitability"
      message="La rentabilidad está disponible solo para Administradores y Gerentes."
    >
      <ProfitabilityPageContent />
    </RoleGuard>
  );
}

function ProfitabilityPageContent() {
  const [preset, setPreset] = useState(PROFITABILITY_PRESET.Today);
  const [customFrom, setCustomFrom] = useState(todayInputValue);
  const [customTo, setCustomTo] = useState(todayInputValue);
  const [customApplied, setCustomApplied] = useState(false);
  const [groupBy, setGroupBy] = useState(PROFITABILITY_GROUP_BY.Day);
  const [categoryId, setCategoryId] = useState('');
  const [productId, setProductId] = useState('');
  const [cashierId, setCashierId] = useState('');
  const [saleType, setSaleType] = useState('');
  const [viewMode, setViewMode] = useState(PROFITABILITY_VIEW_MODE.Both);
  const [summary, setSummary] = useState(null);
  const [options, setOptions] = useState({ categories: [], products: [], sellers: [] });
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [reloadToken, setReloadToken] = useState(0);
  const [exportingFormat, setExportingFormat] = useState('');
  const [exportStatus, setExportStatus] = useState(null);

  const filters = useMemo(() => {
    const next = { preset, groupBy };

    if (preset === PROFITABILITY_PRESET.Custom) {
      const from = customFrom || todayInputValue();
      const to = customTo || from;
      const ordered = from <= to ? [from, to] : [to, from];
      next.fromDate = ordered[0];
      next.toDate = ordered[1];
    }

    if (categoryId) next.categoryIds = [Number(categoryId)];
    if (productId) next.productIds = [Number(productId)];
    if (cashierId) next.cashierId = Number(cashierId);
    if (saleType !== '') next.saleType = Number(saleType);

    return next;
  }, [preset, groupBy, customFrom, customTo, categoryId, productId, cashierId, saleType]);

  useEffect(() => {
    if (preset === PROFITABILITY_PRESET.Custom && !customApplied) {
      return undefined;
    }

    const controller = new AbortController();
    setLoading(true);
    setError('');

    getProfitabilitySummary(filters, controller.signal)
      .then((data) => {
        if (controller.signal.aborted) return;
        setSummary(data);
        setOptions((previous) => mergeOptions(previous, data));
      })
      .catch((loadError) => {
        if (loadError?.name === 'AbortError') return;
        setSummary(null);
        setError(resolveUserFacingError(loadError, 'No se pudo cargar la rentabilidad.'));
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });

    return () => controller.abort();
  }, [filters, reloadToken, preset, customApplied]);

  const selectPreset = (value) => {
    if (value === preset && value !== PROFITABILITY_PRESET.Custom) {
      setReloadToken((token) => token + 1);
      return;
    }

    setPreset(value);
    if (value !== PROFITABILITY_PRESET.Custom) {
      setCustomApplied(false);
    }
  };

  const applyCustomRange = () => {
    const from = customFrom || todayInputValue();
    const to = customTo || from;
    if (from > to) {
      setCustomFrom(to);
      setCustomTo(from);
    }
    setPreset(PROFITABILITY_PRESET.Custom);
    setCustomApplied(true);
    setReloadToken((token) => token + 1);
  };

  const clearFilters = () => {
    setCategoryId('');
    setProductId('');
    setCashierId('');
    setSaleType('');
    setGroupBy(PROFITABILITY_GROUP_BY.Day);
  };

  const refresh = useCallback(() => setReloadToken((token) => token + 1), []);

  const canExport = Boolean(summary)
    && !loading
    && !exportingFormat
    && !(preset === PROFITABILITY_PRESET.Custom && !customApplied);

  const handleExport = async (format) => {
    if (!canExport) return;

    const label = EXPORT_LABELS[format] || format.toUpperCase();
    setExportingFormat(format);
    setExportStatus(null);
    try {
      const file = await exportProfitability(filters, format);
      const saved = saveProfitabilityExport(file);
      setExportStatus({
        type: 'success',
        text: saved
          ? `Reporte ${label} exportado correctamente.`
          : `Reporte ${label} generado. La descarga no está disponible en este entorno.`,
      });
    } catch (exportError) {
      setExportStatus({
        type: 'danger',
        text: exportError?.message || `No se pudo exportar el reporte ${label}.`,
      });
    } finally {
      setExportingFormat('');
    }
  };

  // S4: el título y el refresh viven en el Topbar global; la página ya no pinta un
  // segundo encabezado con sus propias acciones flotantes.
  useTopbarConfig(() => ({
    icon: TrendingUp,
    title: 'Rentabilidad',
    subtitle: 'Estado de Resultados devengado y percibido',
    actions: (
      <button
        type="button"
        className="ent-btn ent-btn-secondary ent-btn-sm"
        onClick={refresh}
        disabled={loading}
        aria-label="Actualizar rentabilidad"
        title="Actualizar rentabilidad"
      >
        {loading
          ? <Loader2 size={15} className="animate-spin" aria-hidden="true" />
          : <RefreshCw size={15} aria-hidden="true" />}
        Actualizar
      </button>
    ),
  }), [refresh, loading]);

  // WPF parity: the period/view controls live in the same card above the KPIs, while the
  // web-only category/product/cashier/sale-type/group-by filters stay in their own row.
  const periodCard = (
    <section className="ent-card profitability-period-card" aria-label="Período y filtros">
      <div className="profitability-period-row">
        <div className="profitability-preset-group" role="group" aria-label="Período">
          <span className="profitability-filter-label">Período:</span>
          {PRESET_OPTIONS.map((option) => (
            <button
              key={option.label}
              type="button"
              className={`ent-btn ent-btn-sm ${preset === option.value ? 'ent-btn-primary' : 'ent-btn-secondary'}`}
              aria-pressed={preset === option.value}
              onClick={() => selectPreset(option.value)}
            >
              {option.label}
            </button>
          ))}
        </div>

        {preset === PROFITABILITY_PRESET.Custom && (
          <div className="profitability-custom-range">
            <label className="profitability-filter-field">
              <span className="profitability-filter-label">Desde</span>
              <input
                type="date"
                className="ent-input is-compact"
                value={customFrom}
                onChange={(event) => setCustomFrom(event.target.value)}
              />
            </label>
            <label className="profitability-filter-field">
              <span className="profitability-filter-label">Hasta</span>
              <input
                type="date"
                className="ent-input is-compact"
                value={customTo}
                onChange={(event) => setCustomTo(event.target.value)}
              />
            </label>
            <button type="button" className="ent-btn ent-btn-primary ent-btn-sm" onClick={applyCustomRange}>
              Aplicar
            </button>
          </div>
        )}

        <span className="profitability-period-divider" aria-hidden="true" />

        <div className="profitability-view-group">
          <span className="profitability-filter-label">Vista:</span>
          <ViewModeToggle viewMode={viewMode} onChange={setViewMode} />
        </div>
      </div>

      <div className="profitability-filter-row profitability-filter-row-secondary">
        <label className="profitability-filter-field">
          <span className="profitability-filter-label">Categoría</span>
          <select
            className="ent-select is-compact"
            value={categoryId}
            onChange={(event) => setCategoryId(event.target.value)}
          >
            <option value="">Todas</option>
            {options.categories.map((option) => (
              <option key={option.value} value={option.value}>{option.label}</option>
            ))}
          </select>
        </label>

        <label className="profitability-filter-field">
          <span className="profitability-filter-label">Producto</span>
          <select
            className="ent-select is-compact"
            value={productId}
            onChange={(event) => setProductId(event.target.value)}
          >
            <option value="">Todos</option>
            {options.products.map((option) => (
              <option key={option.value} value={option.value}>{option.label}</option>
            ))}
          </select>
        </label>

        <label className="profitability-filter-field">
          <span className="profitability-filter-label">Cajero</span>
          <select
            className="ent-select is-compact"
            value={cashierId}
            onChange={(event) => setCashierId(event.target.value)}
          >
            <option value="">Todos</option>
            {options.sellers.map((option) => (
              <option key={option.value} value={option.value}>{option.label}</option>
            ))}
          </select>
        </label>

        <label className="profitability-filter-field">
          <span className="profitability-filter-label">Tipo de venta</span>
          <select
            className="ent-select is-compact"
            value={saleType}
            onChange={(event) => setSaleType(event.target.value)}
          >
            {SALE_TYPE_OPTIONS.map((option) => (
              <option key={option.label} value={option.value}>{option.label}</option>
            ))}
          </select>
        </label>

        <label className="profitability-filter-field">
          <span className="profitability-filter-label">Agrupar por</span>
          <select
            className="ent-select is-compact"
            value={groupBy}
            onChange={(event) => setGroupBy(Number(event.target.value))}
          >
            {GROUP_BY_OPTIONS.map((option) => (
              <option key={option.label} value={option.value}>{option.label}</option>
            ))}
          </select>
        </label>

        <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={clearFilters}>
          <Filter size={14} aria-hidden="true" /> Limpiar filtros
        </button>
      </div>
    </section>
  );

  return (
    <div className="ent-page profitability-page">
      <div className="profitability-export-toolbar" role="group" aria-label="Exportaciones del reporte">
        {EXPORT_FORMATS.map((format) => {
          const label = EXPORT_LABELS[format];
          return (
            <button
              key={format}
              type="button"
              className="ent-btn ent-btn-secondary profitability-export-btn"
              onClick={() => handleExport(format)}
              disabled={!canExport}
              aria-label={`Exportar ${label}`}
              title={`Exportar ${label}`}
            >
              {exportingFormat === format && (
                <Loader2 size={14} className="animate-spin" aria-hidden="true" />
              )}
              {label}
            </button>
          );
        })}
      </div>

      {exportStatus && (
        <div className={`alert alert-${exportStatus.type} profitability-export-status`} role="status">
          {exportStatus.text}
        </div>
      )}

      <ProfitabilityDashboard
        summary={summary}
        viewMode={viewMode}
        onViewModeChange={setViewMode}
        isLoading={loading}
        error={error}
        periodCard={periodCard}
      />
    </div>
  );
}

export function ProfitabilityDashboard({
  summary = null,
  viewMode = PROFITABILITY_VIEW_MODE.Both,
  onViewModeChange,
  isLoading = false,
  error = '',
  periodCard = null,
}) {
  const accrued = summary?.accrued || {};
  const realized = summary?.realized || {};
  const coverage = summary?.coverage || {};
  const breakdown = summary?.breakdown || {};
  const alerts = Array.isArray(summary?.alerts) && summary.alerts.length > 0
    ? summary.alerts
    : (breakdown.alerts || []);
  const empty = isProfitabilityEmpty(summary);
  const money = (value) => formatProfitabilityMoney(summary, value);
  const percent = (value) => formatProfitabilityPercent(value);

  // S6: en `Single` la diferencia FX es informativa y se oculta; `kpiSpanClass` reparte
  // el resto para que la última fila quede completa.
  const settlementAdjustments = Number(accrued.settlementAdjustments) || 0;
  const settlementTone = settlementAdjustments < 0
    ? 'warning'
    : (settlementAdjustments > 0 ? 'success' : undefined);
  const detailKpis = [
    { label: 'VENTAS NETAS', value: money(accrued.netSales) },
    { label: 'CMV', value: money(accrued.cogs) },
    { label: 'UTILIDAD BRUTA', value: money(accrued.grossProfit), tone: 'success' },
    { label: 'MARGEN BRUTO', value: percent(accrued.grossMarginPercent) },
    {
      label: 'AJUSTES DE REDONDEO',
      value: money(accrued.settlementAdjustments),
      tone: settlementTone,
      hint: 'Ajustes de redondeo incluidos en la utilidad del período',
    },
    { label: 'COMISIONES DE SERVICIO', value: money(accrued.serviceCommissions) },
    ...(summary?.isSingleCurrency === true
      ? []
      : [{ label: 'DIFERENCIA FX (INFORMATIVA)', value: money(accrued.fxDifferenceInformational) }]),
    { label: 'CAJA CHICA', value: money(accrued.pettyCashExpenses), tone: 'warning' },
    { label: 'COMISIONES DE MEDIOS DE PAGO', value: money(accrued.paymentMethodFees), tone: 'warning' },
    { label: 'GASTOS OPERATIVOS', value: money(accrued.operatingExpenses), tone: 'warning' },
    { label: 'UTILIDAD NETA', value: money(accrued.netProfit) },
    { label: 'MARGEN NETO', value: percent(accrued.netMarginPercent) },
  ];

  return (
    <div className="profitability-dashboard" data-testid="profitability-dashboard">
      {periodCard ?? (
        <section className="ent-card profitability-period-card" aria-label="Período y vista">
          <div className="profitability-period-row">
            <span className="profitability-filter-label">Vista:</span>
            <ViewModeToggle viewMode={viewMode} onChange={onViewModeChange} />
          </div>
        </section>
      )}

      {error && (
        <div className="alert alert-danger profitability-error" role="alert">
          <AlertTriangle size={16} aria-hidden="true" />
          <span>{error}</span>
        </div>
      )}

      {isLoading && (
        <div className="ent-loading profitability-loading" role="status">
          <Loader2 size={18} className="animate-spin" aria-hidden="true" /> Cargando rentabilidad...
        </div>
      )}

      <section className="ent-kpi-grid profitability-kpis-headline" aria-label="Resultados principales">
        <KpiCard
          tone="accrued"
          testId="kpi-utilidad-devengada"
          label="UTILIDAD DEVENGADA"
          value={money(accrued.netProfit)}
          hint="Resultado neto del período por ventas y gastos devengados"
        />
        <KpiCard
          tone="realized"
          testId="kpi-utilidad-percibida"
          label="UTILIDAD PERCIBIDA EN CAJA"
          value={money(realized.netProfit)}
          hint="Resultado neto de los cobros efectivamente realizados"
        />
      </section>

      <section className="ent-kpi-grid profitability-kpis" aria-label="Indicadores del período">
        {detailKpis.map((kpi, index) => (
          <KpiCard
            key={kpi.label}
            label={kpi.label}
            value={kpi.value}
            tone={kpi.tone}
            hint={kpi.hint}
            spanClass={kpiSpanClass(index, detailKpis.length)}
          />
        ))}
      </section>

      {summary && (
        <CoverageBanner
          coverage={coverage}
          summary={summary}
          globalCostsNote={summary.globalCostsNote}
        />
      )}

      {summary && !empty && (
        <ProfitabilitySeriesChart points={breakdown.series || []} viewMode={viewMode} />
      )}

      {summary && !empty && (
        <SeriesTable
          points={breakdown.series || []}
          viewMode={viewMode}
          money={money}
        />
      )}

      {summary && !empty && (
        <div className="profitability-grid">
          <PaymentMethodsTable rows={breakdown.paymentMethods || []} money={money} percent={percent} />
          <ProductsTable rows={breakdown.products || []} money={money} percent={percent} />
          <CategoriesTable rows={breakdown.categories || []} money={money} percent={percent} />
          <SellersTable rows={breakdown.sellers || []} money={money} />
        </div>
      )}

      {summary && !empty && <AlertsPanel alerts={alerts} percent={percent} />}

      {summary && empty && (
        <section className="profitability-empty-card">
          <div className="ent-empty profitability-empty" data-testid="profitability-empty">
            <span className="ent-empty-icon" aria-hidden="true">
              <TrendingUp size={26} />
            </span>
            <p className="ent-empty-title">Sin movimientos para el período seleccionado</p>
            <p className="ent-empty-subtitle">
              Ajuste el rango de fechas o los filtros para ver el Estado de Resultados.
            </p>
          </div>
        </section>
      )}
    </div>
  );
}

function KpiCard({ label, value, hint, tone = 'default', testId, spanClass = '' }) {
  const toneClass = tone === 'success'
    ? ' is-success'
    : tone === 'warning'
      ? ' is-warning'
      : '';

  return (
    <div
      className={`ent-kpi-card profitability-kpi profitability-kpi--${tone}${toneClass}${spanClass ? ` ${spanClass}` : ''}`}
      data-testid={testId}
    >
      <span className="ent-kpi-label profitability-kpi-label">{label}</span>
      <strong className="ent-kpi-value profitability-kpi-value">{value}</strong>
      {hint && <span className="profitability-kpi-hint">{hint}</span>}
    </div>
  );
}

function CoverageBanner({ coverage, summary, globalCostsNote }) {
  const warning = hasCoverageWarnings(coverage);

  return (
    <section
      className={`ent-card profitability-coverage${warning ? ' is-warning' : ''}`}
      data-testid="coverage-banner"
    >
      <div className="ent-table-header-strip">
        <div>
          <h3 className="profitability-coverage-title">
            <AlertTriangle size={16} aria-hidden="true" /> Cobertura de datos históricos
          </h3>
          <p>Los valores desconocidos se informan sin inventar ni reprocesar datos históricos.</p>
        </div>
        {warning && <span className="ent-chip is-warning">Cobertura parcial</span>}
      </div>

      <div className="profitability-coverage-body">
        <div className="profitability-coverage-items">
          <span><strong>Costo:</strong> {formatProfitabilityPercent(coverage.costCoveragePercent)}</span>
          <span><strong>Comisiones:</strong> {formatProfitabilityPercent(coverage.feeCoveragePercent)}</span>
          <span>
            <strong>Ingreso sin costo:</strong> {formatProfitabilityMoney(summary, coverage.unknownCostRevenue)}
            {' '}{`(${coverage.unknownCostLinesCount || 0} líneas)`}
          </span>
          <span>
            <strong>Cobros sin comisión:</strong> {formatProfitabilityMoney(summary, coverage.unknownFeePaymentAmount)}
            {' '}{`(${coverage.unknownFeePaymentsCount || 0} pagos)`}
          </span>
        </div>
        {globalCostsNote && (
          <p className="profitability-coverage-note profitability-coverage-global">
            {globalCostsNote}
          </p>
        )}
      </div>
    </section>
  );
}

function ViewModeToggle({ viewMode, onChange }) {
  return (
    <div className="ent-tabs profitability-view-toggle" role="group" aria-label="Vista de rentabilidad">
      {VIEW_MODE_OPTIONS.map((option) => (
        <button
          key={option.value}
          type="button"
          className={`ent-tab${viewMode === option.value ? ' is-active' : ''}`}
          aria-pressed={viewMode === option.value}
          onClick={() => onChange?.(option.value)}
        >
          {option.label}
        </button>
      ))}
    </div>
  );
}

export function ProfitabilitySeriesChart({ points = [], viewMode = PROFITABILITY_VIEW_MODE.Both }) {
  const safePoints = Array.isArray(points) ? points : [];
  const showAccrued = viewMode !== PROFITABILITY_VIEW_MODE.Realized;
  const showRealized = viewMode !== PROFITABILITY_VIEW_MODE.Accrued;
  const max = Math.max(
    1,
    ...safePoints.map((point) => Math.max(
      showAccrued ? Math.abs(Number(point.accruedNetProfit) || 0) : 0,
      showRealized ? Math.abs(Number(point.realizedNetProfit) || 0) : 0
    ))
  );

  const width = 720;
  const height = 240;
  const padding = { top: 20, right: 16, bottom: 38, left: 16 };
  const plotWidth = width - padding.left - padding.right;
  const plotHeight = height - padding.top - padding.bottom;
  const zeroY = padding.top + plotHeight / 2;
  const slot = safePoints.length > 0 ? plotWidth / safePoints.length : plotWidth;
  const barWidth = Math.max(3, Math.min(20, slot / (showAccrued && showRealized ? 3 : 2)));
  const labelStep = safePoints.length > 12 ? Math.ceil(safePoints.length / 12) : 1;

  return (
    <section className="ent-table-card profitability-chart-card">
      <div className="ent-table-header-strip">
        <div>
          <h3>Serie temporal: utilidad neta</h3>
          <p>Devengado vs. percibido por período agrupado</p>
        </div>
        <div className="profitability-chart-legend" aria-hidden="true">
          {showAccrued && (
            <span className="profitability-legend-item">
              <span className="profitability-legend-dot is-accrued" /> Devengado
            </span>
          )}
          {showRealized && (
            <span className="profitability-legend-item">
              <span className="profitability-legend-dot is-realized" /> Percibido
            </span>
          )}
        </div>
      </div>

      <div className="profitability-chart-body">
        <div className="profitability-chart-scroll">
          <svg
            data-testid="profitability-series-chart"
            role="img"
            aria-label="Serie temporal de utilidad neta"
            viewBox={`0 0 ${width} ${height}`}
            className="profitability-series-svg"
          >
            <line
              x1={padding.left}
              y1={zeroY}
              x2={width - padding.right}
              y2={zeroY}
              className="profitability-zero-line"
            />
            {safePoints.map((point, index) => {
              const center = padding.left + slot * index + slot / 2;
              const accrued = Number(point.accruedNetProfit) || 0;
              const realized = Number(point.realizedNetProfit) || 0;
              const accruedHeight = (Math.abs(accrued) / max) * (plotHeight / 2);
              const realizedHeight = (Math.abs(realized) / max) * (plotHeight / 2);
              const accruedX = showAccrued && showRealized
                ? center - barWidth - 1
                : center - barWidth / 2;
              const realizedX = showAccrued && showRealized
                ? center + 1
                : center - barWidth / 2;

              return (
                <g key={`${point.label || 'period'}-${index}`}>
                  {showAccrued && (
                    <rect
                      data-series="accrued"
                      x={accruedX}
                      y={accrued >= 0 ? zeroY - accruedHeight : zeroY}
                      width={barWidth}
                      height={Math.max(1, accruedHeight)}
                      rx="2"
                      className={accrued < 0 ? 'profitability-bar-negative' : 'profitability-bar-accrued'}
                    />
                  )}
                  {showRealized && (
                    <rect
                      data-series="realized"
                      x={realizedX}
                      y={realized >= 0 ? zeroY - realizedHeight : zeroY}
                      width={barWidth}
                      height={Math.max(1, realizedHeight)}
                      rx="2"
                      className={realized < 0 ? 'profitability-bar-negative' : 'profitability-bar-realized'}
                    />
                  )}
                  {index % labelStep === 0 && (
                    <text
                      x={center}
                      y={height - 12}
                      textAnchor="middle"
                      className="profitability-axis-label"
                    >
                      {point.label}
                    </text>
                  )}
                </g>
              );
            })}
          </svg>
        </div>
      </div>
    </section>
  );
}

function SeriesTable({ points, viewMode, money }) {
  const showAccrued = viewMode !== PROFITABILITY_VIEW_MODE.Realized;
  const showRealized = viewMode !== PROFITABILITY_VIEW_MODE.Accrued;

  return (
    <section className="ent-table-card profitability-table-card">
      <div className="ent-table-header-strip">
        <div>
          <h3>Serie temporal</h3>
          <p>Detalle por período agrupado</p>
        </div>
      </div>
      <div className="ent-table-scroll">
        <table className="ent-table ent-table--caps" data-testid="series-table">
          <thead>
            <tr>
              <th>Período</th>
              {showAccrued && <th className="is-right">Utilidad devengada</th>}
              {showAccrued && <th className="is-right">Ventas netas</th>}
              {showRealized && <th className="is-right">Utilidad percibida</th>}
              {showRealized && <th className="is-right">Cobros</th>}
            </tr>
          </thead>
          <tbody>
            {points.map((point, index) => (
              <tr key={`${point.label || 'period'}-${index}`}>
                <td className="ent-cell-main">{point.label}</td>
                {showAccrued && <td className="ent-cell-num">{money(point.accruedNetProfit)}</td>}
                {showAccrued && <td className="ent-cell-num">{money(point.accruedNetSales)}</td>}
                {showRealized && <td className="ent-cell-num">{money(point.realizedNetProfit)}</td>}
                {showRealized && <td className="ent-cell-num">{money(point.realizedCollectedRevenue)}</td>}
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}

function PaymentMethodsTable({ rows, money, percent }) {
  const max = Math.max(
    1,
    ...rows.map((row) => Math.abs(Number(row.collectedAmount) || 0))
  );

  return (
    <section className="ent-table-card profitability-table-card">
      <div className="ent-table-header-strip">
        <div>
          <h3>Métodos de pago</h3>
          <p>Cobros y comisión neta del período</p>
        </div>
      </div>
      <div className="ent-table-scroll">
        <table className="ent-table ent-table--caps">
          <thead>
            <tr>
              <th>Método</th>
              <th className="is-right">Cobros</th>
              <th className="is-right">Comisión</th>
              <th className="is-right">Cobertura comisión</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((row) => {
              const ratio = Math.max(
                2,
                (Math.abs(Number(row.collectedAmount) || 0) / max) * 100
              );
              return (
                <tr key={row.paymentMethodId}>
                  <td className="ent-cell-main">{row.paymentMethodName}</td>
                  <td>
                    <div className="profitability-bar-cell">
                      <span className="profitability-bar-track">
                        <span
                          data-testid="payment-method-bar"
                          className="profitability-bar profitability-bar-primary"
                          style={{ width: `${ratio}%` }}
                        />
                      </span>
                      <span className="profitability-amount">{money(row.collectedAmount)}</span>
                    </div>
                  </td>
                  <td className="ent-cell-num">{money(row.feeAmount)}</td>
                  <td className="ent-cell-num">{percent(row.feeCoveragePercent)}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
    </section>
  );
}

function ProductsTable({ rows, money, percent }) {
  const max = Math.max(1, ...rows.map((row) => Math.abs(Number(row.revenue) || 0)));

  return (
    <section className="ent-table-card profitability-table-card">
      <div className="ent-table-header-strip">
        <div>
          <h3>Productos</h3>
          <p>Ranking por ingreso del período</p>
        </div>
      </div>
      <div className="ent-table-scroll">
        <table className="ent-table ent-table--caps">
          <thead>
            <tr>
              <th>Producto</th>
              <th>Categoría</th>
              <th className="is-right">Cantidad</th>
              <th className="is-right">Ingreso</th>
              <th className="is-right">Utilidad</th>
              <th className="is-right">Margen</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((row) => (
              <tr key={row.productId} data-testid="product-row">
                <td className="ent-cell-main">{row.productName}</td>
                <td>{row.categoryName || 'Sin categoría'}</td>
                <td className="ent-cell-num">{formatNumberEs(row.quantitySold, 2)}</td>
                <td>
                  <div className="profitability-bar-cell">
                    <span className="profitability-bar-track">
                      <span
                        className="profitability-bar profitability-bar-success"
                        style={{
                          width: `${Math.max(2, (Math.abs(Number(row.revenue) || 0) / max) * 100)}%`,
                        }}
                      />
                    </span>
                    <span className="profitability-amount">{money(row.revenue)}</span>
                  </div>
                </td>
                <td className="ent-cell-num">{money(row.grossProfit)}</td>
                <td className="ent-cell-num">{percent(row.grossMarginPercent)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}

function CategoriesTable({ rows, money, percent }) {
  return (
    <section className="ent-table-card profitability-table-card">
      <div className="ent-table-header-strip">
        <div>
          <h3>Categorías</h3>
          <p>Ingreso, utilidad y contribución del período</p>
        </div>
      </div>
      <div className="ent-table-scroll">
        <table className="ent-table ent-table--caps">
          <thead>
            <tr>
              <th>Categoría</th>
              <th className="is-right">Ingreso</th>
              <th className="is-right">Utilidad</th>
              <th className="is-right">Margen</th>
              <th className="is-right">Contribución</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((row) => (
              <tr key={row.categoryId}>
                <td className="ent-cell-main">{row.categoryName}</td>
                <td className="ent-cell-num">{money(row.revenue)}</td>
                <td className="ent-cell-num">{money(row.grossProfit)}</td>
                <td className="ent-cell-num">{percent(row.grossMarginPercent)}</td>
                <td className="ent-cell-num">{percent(row.contributionPercent)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}

function SellersTable({ rows, money }) {
  return (
    <section className="ent-table-card profitability-table-card">
      <div className="ent-table-header-strip">
        <div>
          <h3>Vendedores / cajeros</h3>
          <p>Ventas netas y utilidad bruta por cajero</p>
        </div>
      </div>
      <div className="ent-table-scroll">
        <table className="ent-table ent-table--caps">
          <thead>
            <tr>
              <th>Cajero</th>
              <th className="is-right">Ventas netas</th>
              <th className="is-right">Utilidad bruta</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((row) => (
              <tr key={row.cashierId ?? row.cashierName}>
                <td className="ent-cell-main">{row.cashierName || 'Sin cajero'}</td>
                <td className="ent-cell-num">{money(row.netSales)}</td>
                <td className="ent-cell-num">{money(row.grossProfit)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}

function AlertsPanel({ alerts, percent }) {
  const severityLabel = (severity) => {
    if (Number(severity) === 2) return 'Crítico';
    if (Number(severity) === 1) return 'Advertencia';
    return 'Información';
  };

  const severityClass = (severity) => {
    if (Number(severity) === 2) return 'critical';
    if (Number(severity) === 1) return 'warning';
    return 'info';
  };

  return (
    <section className="ent-card profitability-alerts">
      <div className="ent-table-header-strip">
        <div>
          <h3>Alertas de erosión de margen</h3>
          <p>Variaciones de margen detectadas frente al período anterior.</p>
        </div>
        {alerts.length > 0 && (
          <span className="ent-chip is-warning">{alerts.length} alertas</span>
        )}
      </div>

      <div className="profitability-alerts-body">
        {alerts.length === 0 ? (
          <p className="profitability-alerts-empty">Sin alertas de erosión de margen en el período.</p>
        ) : (
          <div className="profitability-alert-list" data-testid="alerts-table">
            {alerts.map((alert, index) => {
              const tone = severityClass(alert.severity);
              return (
                <article
                  key={`${alert.code || 'alert'}-${index}`}
                  className={`profitability-alert-card is-${tone}`}
                >
                  <span className="profitability-alert-icon" aria-hidden="true">
                    <AlertTriangle size={16} />
                  </span>
                  <div className="profitability-alert-body">
                    <div className="profitability-alert-head">
                      <span className="profitability-alert-severity">{severityLabel(alert.severity)}</span>
                      <span className="profitability-alert-message">{alert.message}</span>
                    </div>
                    <p className="profitability-alert-detail">
                      {`${percent(alert.currentValue)} vs. ${percent(alert.previousValue)} (Δ ${percent(alert.delta)})`}
                    </p>
                  </div>
                </article>
              );
            })}
          </div>
        )}
      </div>
    </section>
  );
}
