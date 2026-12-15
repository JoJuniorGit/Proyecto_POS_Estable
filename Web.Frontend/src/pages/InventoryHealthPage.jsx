import { useCallback, useEffect, useRef, useState } from 'react';
import {
  AlertTriangle,
  BarChart3,
  Boxes,
  Loader2,
  RefreshCw,
  Tag,
  Tags,
  X,
} from 'lucide-react';
import RoleGuard from '../navigation/RoleGuard';
import useDebounce from '../hooks/useDebounce';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import { useTopbarConfig } from '../context/TopbarContext';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { getCategories, toCategoryOptions } from '../services/categoriesApi';
import {
  applyDeadStockPromotion,
  getDeadStockSelection,
  getInventoryHealthReport,
} from '../services/inventoryHealthApi';
import { formatNumberEs } from '../utils/formatters';
import { sanitizeIntegerInput } from '../utils/inputSanitizers';
import { resolveUserFacingError } from '../utils/userFacingError';
import './InventoryHealthPage.css';

const DEAD_STOCK_OPTIONS = Object.freeze([45, 60, 90]);
const SALES_WINDOW_OPTIONS = Object.freeze([30, 60, 90, 180]);
const ROTATION_CLASS_OPTIONS = Object.freeze([
  { value: '', label: 'Todas las rotaciones' },
  { value: 'High', label: 'Alta rotación' },
  { value: 'Medium', label: 'Media rotación' },
  { value: 'Low', label: 'Baja rotación' },
  { value: 'DeadStock', label: 'Stock muerto' },
]);
const EMPTY_PRODUCTS_COPY = 'Ajuste la categoría, la ventana de ventas o el umbral de stock muerto, o limpie la búsqueda para ampliar el universo analizado.';
const EMPTY_CATEGORIES_COPY = 'El reporte no encontró categorías con productos dentro del universo filtrado.';

export function formatHealthMoney(value, symbol = '$') {
  return `${symbol} ${formatNumberEs(Number(value) || 0, 2)}`;
}

/**
 * El CTA de promoción solo tiene sentido con al menos un producto elegible.
 * @param {{deadStockCount?: number}|null|undefined} summary
 * @returns {boolean}
 */
export function isPromotionAvailable(summary) {
  return Number(summary?.deadStockCount) > 0;
}

export function formatCategoryCount(count) {
  const value = Number(count) || 0;
  return `${value} ${value === 1 ? 'categoría' : 'categorías'}`;
}

export function formatHealthPercent(value) {
  return `${formatNumberEs(Number(value) || 0, 1)} %`;
}

export function clampHealthPercent(value) {
  const number = Number(value) || 0;
  return Math.min(100, Math.max(0, number));
}

export function inventoryHealthEmpty(report) {
  return !report || !Array.isArray(report.products) || report.products.length === 0;
}

export function rotationBadgeClass(rotationClass) {
  switch (rotationClass) {
    case 'High':
      return 'ih-badge ih-badge-high';
    case 'Medium':
      return 'ih-badge ih-badge-medium';
    case 'DeadStock':
      return 'ih-badge ih-badge-dead';
    default:
      return 'ih-badge ih-badge-low';
  }
}

/**
 * `dd/MM/yyyy HH:mm` en hora local, igual que el `GeneratedAtText` del dialogo WPF.
 * @param {string|Date|null|undefined} value
 * @returns {string}
 */
function formatGeneratedAt(value) {
  if (!value) return '';
  const date = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(date.getTime())) return '';

  const pad = (part) => String(part).padStart(2, '0');
  return `${pad(date.getDate())}/${pad(date.getMonth() + 1)}/${date.getFullYear()} `
    + `${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

/**
 * Resumen de filtros aplicados con el mismo formato base que `FilterSummary` del WPF,
 * ampliado con categoría, búsqueda y rotación cuando el usuario los define.
 * @param {object} filters
 * @param {Array<{value:string,label?:string,path?:string}>} categories
 * @returns {string}
 */
function buildFilterSummary(filters = {}, categories = []) {
  const salesWindowDays = filters.salesWindowDays ?? 90;
  const deadStockDays = filters.deadStockDays ?? 60;
  const parts = [`Ventana: ${salesWindowDays} días`, `Stock muerto ≥ ${deadStockDays} días`];

  if (filters.categoryId) {
    const match = categories.find((category) => String(category.value) === String(filters.categoryId));
    parts.push(`categoría: ${match?.path || match?.label || filters.categoryId}`);
  }

  const searchText = String(filters.searchText ?? '').trim();
  if (searchText) parts.push(`búsqueda: "${searchText}"`);

  if (filters.rotationClass) {
    const option = ROTATION_CLASS_OPTIONS.find((item) => item.value === filters.rotationClass);
    if (option) parts.push(`rotación: ${option.label.toLowerCase()}`);
  }

  return parts.join(' · ');
}

export function InventoryHealthDashboard({
  report,
  loading = false,
  error = '',
  filters,
  appliedFilters = filters,
  onFilterChange,
  categories = [],
  onPreviousPage,
  onNextPage,
  onPageChange,
}) {
  const [activeTab, setActiveTab] = useState('products');
  const { symbolFor } = useMonetaryProfile();

  const summary = report?.summary ?? {};
  const products = report?.products ?? [];
  const categoryRows = report?.categories ?? [];
  const totalCount = report?.totalCount ?? 0;
  const totalPages = report?.totalPages ?? 0;
  const currentPage = report?.page ?? 1;
  const pageSize = report?.pageSize ?? filters?.pageSize ?? 20;
  const usdSymbol = symbolFor('USD');

  const filterSummary = buildFilterSummary(appliedFilters ?? filters ?? {}, categories);
  let generatedAtText = '';
  if (report) {
    const generatedAt = formatGeneratedAt(report.generatedAtUtc);
    if (Number(summary.totalProducts) === 0) generatedAtText = 'Sin datos en el periodo';
    else generatedAtText = generatedAt ? `Actualizado ${generatedAt}` : 'Reporte actualizado';
  }

  const kpis = [
    {
      key: 'high',
      label: 'ALTA ROTACIÓN',
      tone: 'is-success',
      valueTone: 'is-high',
      value: String(summary.highRotationCount ?? 0),
      percent: formatHealthPercent(summary.highRotationPercent),
      percentSmall: false,
      barTone: 'ih-bar-high',
      barValue: clampHealthPercent(summary.highRotationPercent),
    },
    {
      key: 'medium',
      label: 'MEDIA ROTACIÓN',
      tone: 'is-warning',
      valueTone: 'is-medium',
      value: String(summary.mediumRotationCount ?? 0),
      percent: formatHealthPercent(summary.mediumRotationPercent),
      percentSmall: false,
      barTone: 'ih-bar-medium',
      barValue: clampHealthPercent(summary.mediumRotationPercent),
    },
    {
      key: 'dead',
      label: 'STOCK MUERTO',
      tone: 'is-danger',
      valueTone: 'is-dead',
      value: String(summary.deadStockCount ?? 0),
      percent: formatHealthPercent(summary.deadStockPercent),
      percentSmall: false,
      barTone: 'ih-bar-dead',
      barValue: clampHealthPercent(summary.deadStockPercent),
    },
    {
      key: 'capital',
      label: 'CAPITAL INMOVILIZADO',
      tone: 'is-danger',
      valueTone: 'is-dead',
      value: formatHealthMoney(summary.immobilizedCapitalUsd, usdSymbol),
      percent: `${formatHealthPercent(summary.immobilizedCapitalPercent)} del inventario`,
      percentSmall: true,
      barTone: 'ih-bar-capital',
      barValue: clampHealthPercent(summary.immobilizedCapitalPercent),
    },
  ];

  const distributionRows = [
    { key: 'high', label: 'Alta', value: summary.highRotationPercent, tone: 'high' },
    { key: 'medium', label: 'Media', value: summary.mediumRotationPercent, tone: 'medium' },
    { key: 'low', label: 'Baja', value: summary.lowRotationPercent, tone: 'low' },
    { key: 'dead', label: 'Inmovilizado', value: summary.immobilizedCapitalPercent, tone: 'dead' },
  ];

  const productsActive = activeTab === 'products';

  // `EnterprisePagination` informa la página destino; el fallback mantiene compatibilidad
  // con consumidores que solo exponen los callbacks anterior/siguiente.
  const handlePageChange = onPageChange ?? ((page) => {
    if (page < currentPage) onPreviousPage?.();
    else if (page > currentPage) onNextPage?.();
  });

  return (
    <div className="ent-page ih-container">
      <div className="ih-content-area" aria-busy={loading}>
        <section className="ent-toolbar-card ih-filters-card">
          <div className="ih-filters-head">
            <div>
              <span className="ih-filters-title">Filtros del reporte</span>
              <p className="ih-filters-summary">{filterSummary}</p>
            </div>
            {generatedAtText ? <span className="ih-generated-at">{generatedAtText}</span> : null}
          </div>

          <div className="ih-filter-row">
            <label className="ih-field">
              <span className="ent-field-label">Categoría</span>
              <select
                className="ent-select"
                value={filters.categoryId}
                onChange={(event) => onFilterChange({ categoryId: event.target.value, page: 1 })}
              >
                <option value="">Todas las categorías</option>
                {categories.map((category) => (
                  <option key={category.value} value={category.value}>
                    {category.path || category.label}
                  </option>
                ))}
              </select>
            </label>

            <label className="ih-field">
              <span className="ent-field-label">Ventana de ventas</span>
              <select
                className="ent-select"
                value={filters.salesWindowDays}
                onChange={(event) => onFilterChange({ salesWindowDays: Number(event.target.value), page: 1 })}
              >
                {SALES_WINDOW_OPTIONS.map((days) => (
                  <option key={days} value={days}>{days} días</option>
                ))}
              </select>
            </label>

            <label className="ih-field">
              <span className="ent-field-label">Stock muerto desde</span>
              <select
                className="ent-select"
                value={filters.deadStockDays}
                onChange={(event) => onFilterChange({ deadStockDays: Number(event.target.value), page: 1 })}
              >
                {DEAD_STOCK_OPTIONS.map((days) => (
                  <option key={days} value={days}>{days} días</option>
                ))}
              </select>
            </label>

            <label className="ih-field ih-field-search">
              <span className="ent-field-label">Producto o SKU</span>
              <input
                className="ent-input"
                maxLength={120}
                value={filters.searchText}
                placeholder="Buscar..."
                onChange={(event) => onFilterChange({ searchText: event.target.value, page: 1 })}
              />
            </label>

            <label className="ih-field">
              <span className="ent-field-label">Rotación</span>
              <select
                className="ent-select"
                value={filters.rotationClass}
                onChange={(event) => onFilterChange({ rotationClass: event.target.value, page: 1 })}
              >
                {ROTATION_CLASS_OPTIONS.map((option) => (
                  <option key={option.value} value={option.value}>{option.label}</option>
                ))}
              </select>
            </label>
          </div>
        </section>

        {error && (
          <div className="ih-alert" role="alert">
            <AlertTriangle size={16} aria-hidden="true" />
            <span>{error}</span>
          </div>
        )}

        <section className="ih-executive">
          <div className="ih-kpi-grid">
            {kpis.map((kpi) => (
              <article className={`ent-kpi-card ih-kpi-card ${kpi.tone}`} key={kpi.key}>
                <span className="ent-kpi-label">{kpi.label}</span>
                <div className="ih-kpi-figures">
                  <strong className={`ent-kpi-value ih-kpi-value ${kpi.valueTone}`}>{kpi.value}</strong>
                  <span className={`ih-kpi-percent ${kpi.valueTone}${kpi.percentSmall ? ' is-sm' : ''}`}>
                    {kpi.percent}
                  </span>
                </div>
                <div className={`ih-bar ${kpi.barTone}`}>
                  <i style={{ width: `${kpi.barValue}%` }} />
                </div>
              </article>
            ))}
          </div>

          <section className="ent-card ih-distribution-card">
            <div className="ih-distribution-header">
              <h2>Distribución del inventario</h2>
              <p>{formatNumberEs(Number(summary.totalProducts) || 0, 0)} productos analizados</p>
            </div>
            <div className="ih-chart-rows">
              {distributionRows.map((row) => (
                <div className={`ih-chart-row is-${row.tone}`} key={row.key}>
                  <span>{row.label}</span>
                  <div className={`ih-bar ih-bar-${row.tone}`}>
                    <i style={{ width: `${clampHealthPercent(row.value)}%` }} />
                  </div>
                  <strong>{formatHealthPercent(row.value)}</strong>
                </div>
              ))}
            </div>
            <div className="ih-distribution-separator" aria-hidden="true" />
            <div className="ih-distribution-total">
              Valor total: {formatHealthMoney(summary.totalInventoryValueUsd, usdSymbol)}
            </div>
          </section>
        </section>

        <section className="ent-table-card ih-table-card">
          <div className="ih-table-tabs">
            <div className="ent-tabs" role="tablist" aria-label="Detalle del reporte">
              <button
                type="button"
                role="tab"
                id="ih-tab-products"
                aria-controls="ih-panel-products"
                aria-selected={productsActive}
                className={`ent-tab${productsActive ? ' is-active' : ''}`}
                onClick={() => setActiveTab('products')}
              >
                Productos
                <span className="ent-tab-count">{totalCount}</span>
              </button>
              <button
                type="button"
                role="tab"
                id="ih-tab-categories"
                aria-controls="ih-panel-categories"
                aria-selected={!productsActive}
                className={`ent-tab${productsActive ? '' : ' is-active'}`}
                onClick={() => setActiveTab('categories')}
              >
                Categorías
                <span className="ent-tab-count">{categoryRows.length}</span>
              </button>
            </div>
            <span className="ih-table-hint">
              {productsActive ? `${totalCount} resultados` : 'Agregado del universo filtrado'}
            </span>
          </div>

          <div
            id="ih-panel-products"
            role="tabpanel"
            aria-labelledby="ih-tab-products"
            className="ih-table-panel"
            hidden={!productsActive}
          >
            {inventoryHealthEmpty(report) && !loading && !error ? (
              <div className="ent-empty">
                <span className="ent-empty-icon" aria-hidden="true">
                  <Boxes size={26} />
                </span>
                <p className="ent-empty-title">Sin productos para los filtros seleccionados</p>
                <p className="ent-empty-subtitle">{EMPTY_PRODUCTS_COPY}</p>
              </div>
            ) : (
              <div className="ent-table-scroll">
                <table className="ent-table ent-table--caps ih-table ih-products-table">
                  <thead>
                    <tr>
                      <th>Producto</th>
                      <th>Categoría</th>
                      <th className="is-right">Stock</th>
                      <th className="is-right">Valor USD</th>
                      <th className="is-right">Vendidos</th>
                      <th className="is-right">Vel./día</th>
                      <th className="is-right">Días inv.</th>
                      <th>Última venta</th>
                      <th className="is-right">Días sin venta</th>
                      <th>Estado</th>
                    </tr>
                  </thead>
                  <tbody>
                    {products.map((product) => (
                      <tr key={product.productId}>
                        <td>
                          <span className="ent-cell-main">{product.name}</span>
                          <span className="ent-cell-meta">{product.sku}</span>
                        </td>
                        <td>{product.categoryName || 'Sin categoría'}</td>
                        <td className="ent-cell-num">{formatNumberEs(product.stockQuantity, 2)}</td>
                        <td className="ent-cell-num">{formatHealthMoney(product.inventoryValueUsd, usdSymbol)}</td>
                        <td className="ent-cell-num">{formatNumberEs(product.unitsSold, 1)}</td>
                        <td className="ent-cell-num">{formatNumberEs(product.salesVelocityPerDay, 3)}</td>
                        <td className="ent-cell-num">
                          {product.averageInventoryDays == null ? '—' : formatNumberEs(product.averageInventoryDays, 1)}
                        </td>
                        <td>
                          {product.lastSaleDateUtc
                            ? new Date(product.lastSaleDateUtc).toLocaleDateString('es-VE')
                            : '—'}
                        </td>
                        <td className="ent-cell-num">{product.daysSinceLastSale}</td>
                        <td><span className={rotationBadgeClass(product.rotationClass)}>{product.rotationClassLabel}</span></td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </div>

          <div
            id="ih-panel-categories"
            role="tabpanel"
            aria-labelledby="ih-tab-categories"
            className="ih-table-panel"
            hidden={productsActive}
          >
            {categoryRows.length === 0 && !loading && !error ? (
              <div className="ent-empty">
                <span className="ent-empty-icon" aria-hidden="true">
                  <Tags size={26} />
                </span>
                <p className="ent-empty-title">Sin categorías para los filtros seleccionados</p>
                <p className="ent-empty-subtitle">{EMPTY_CATEGORIES_COPY}</p>
              </div>
            ) : (
              <div className="ent-table-scroll">
                <table className="ent-table ent-table--caps ih-table ih-categories-table">
                  <thead>
                    <tr>
                      <th>Categoría</th>
                      <th className="is-right">Productos</th>
                      <th className="is-right">Stock</th>
                      <th className="is-right">Valor USD</th>
                      <th className="is-right">Vendidos</th>
                      <th className="is-right">Días inv.</th>
                      <th className="is-right">Muertos</th>
                      <th className="is-right">Capital inmov.</th>
                      <th>Estado</th>
                    </tr>
                  </thead>
                  <tbody>
                    {categoryRows.map((category) => (
                      <tr key={category.categoryId ?? 'none'}>
                        <td><span className="ent-cell-main">{category.categoryName}</span></td>
                        <td className="ent-cell-num">{category.productCount}</td>
                        <td className="ent-cell-num">{formatNumberEs(category.stockQuantity, 2)}</td>
                        <td className="ent-cell-num">{formatHealthMoney(category.inventoryValueUsd, usdSymbol)}</td>
                        <td className="ent-cell-num">{formatNumberEs(category.unitsSold, 1)}</td>
                        <td className="ent-cell-num">
                          {category.averageInventoryDays == null ? '—' : formatNumberEs(category.averageInventoryDays, 1)}
                        </td>
                        <td className="ent-cell-num">{category.deadStockCount}</td>
                        <td className="ent-cell-num">{formatHealthMoney(category.immobilizedCapitalUsd, usdSymbol)}</td>
                        <td><span className={rotationBadgeClass(category.rotationClass)}>{category.rotationClassLabel}</span></td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </div>

          {productsActive ? (
            <EnterprisePagination
              currentPage={Math.max(currentPage, 1)}
              totalPages={Math.max(totalPages, 1)}
              totalCount={totalCount}
              onPageChange={handlePageChange}
              loading={loading}
              itemLabel="productos"
              itemLabelSingular="producto"
              pageSize={pageSize}
            />
          ) : (
            <div className="ent-pagination">
              <div className="ent-pagination-info">
                <span className="ent-pagination-count">
                  {formatCategoryCount(categoryRows.length)}
                </span>
              </div>
            </div>
          )}
        </section>

        {loading && (
          <div className="ih-loading-overlay" role="status" aria-live="polite">
            <div className="ent-loading ih-loading-block">
              <Loader2 size={22} className="animate-spin" aria-hidden="true" />
              <span>Calculando rotación de inventario...</span>
            </div>
          </div>
        )}
      </div>
    </div>
  );
}

export function PromotionModal({ selection, percentage, onPercentageChange, onClose, onApply, applying, error }) {
  const percentageInputRef = useRef(null);
  const count = Number(selection?.totalCount) || 0;
  const numericPercentage = Number(percentage);
  const hasValidPercentage = Number.isFinite(numericPercentage)
    && numericPercentage >= 1
    && numericPercentage <= 100;

  useEffect(() => {
    // El foco inicial debe caer en el campo editable, nunca en el cierre.
    const timer = setTimeout(() => percentageInputRef.current?.focus(), 20);
    return () => clearTimeout(timer);
  }, []);

  return (
    <div className="modal-overlay">
      <div
        className="modal-container ih-promotion-modal"
        role="dialog"
        aria-modal="true"
        aria-labelledby="ih-promotion-title"
      >
        <div className="ih-promotion-header">
          <div className="ih-promotion-header-main">
            <span className="ih-promotion-badge" aria-hidden="true">
              <Tag size={17} />
            </span>
            <h3 id="ih-promotion-title" className="ih-promotion-title">
              Aplicar promoción / descuento
            </h3>
          </div>
          <button
            type="button"
            className="ih-promotion-close"
            onClick={onClose}
            aria-label="Cerrar"
            disabled={applying}
          >
            <X size={18} aria-hidden="true" />
          </button>
        </div>

        <div className="ih-promotion-body">
          <p className="ih-promotion-copy">
            Se aplicará una rebaja porcentual al precio detal USD de{' '}
            <strong className="ih-promotion-count">{count} {count === 1 ? 'producto' : 'productos'}</strong>{' '}
            en stock muerto.
          </p>

          <div className="ih-promotion-field">
            <label htmlFor="ih-promotion-percentage" className="ih-promotion-label">
              Porcentaje de descuento *
            </label>
            <div className="ih-percentage-wrap">
              <input
                ref={percentageInputRef}
                id="ih-promotion-percentage"
                className="ih-percentage-input"
                type="text"
                inputMode="numeric"
                maxLength={6}
                value={percentage}
                onChange={(event) => onPercentageChange(sanitizeIntegerInput(event.target.value, { maxLength: 6 }))}
                onPaste={(event) => {
                  event.preventDefault();
                  onPercentageChange(sanitizeIntegerInput(event.clipboardData?.getData('text') ?? '', { maxLength: 6 }));
                }}
                disabled={applying}
              />
              <span className="ih-percentage-suffix" aria-hidden="true">%</span>
            </div>
          </div>

          {selection?.truncated && (
            <div className="ih-alert" role="alert">
              <AlertTriangle size={16} aria-hidden="true" />
              <span>
                La selección supera el máximo de 1000 productos del Paso 9. Refine la categoría o
                aumente el umbral.
              </span>
            </div>
          )}
          {error && (
            <div className="ih-alert" role="alert">
              <AlertTriangle size={16} aria-hidden="true" />
              <span>{error}</span>
            </div>
          )}
        </div>

        <div className="ih-promotion-footer">
          <button
            type="button"
            className="ih-promotion-btn-secondary"
            onClick={onClose}
            disabled={applying}
          >
            Cancelar
          </button>
          <button
            type="button"
            className="ih-promotion-btn-primary"
            onClick={onApply}
            disabled={applying || Boolean(selection?.truncated) || !hasValidPercentage}
          >
            {applying ? <Loader2 size={16} className="animate-spin" aria-hidden="true" /> : <Tag size={16} aria-hidden="true" />}
            Aplicar descuento
          </button>
        </div>
      </div>
    </div>
  );
}

export default function InventoryHealthPage() {
  return (
    <RoleGuard view="inventory-health">
      <InventoryHealthPageContent />
    </RoleGuard>
  );
}

function InventoryHealthPageContent() {
  const [filters, setFilters] = useState({
    salesWindowDays: 90,
    deadStockDays: 60,
    categoryId: '',
    searchText: '',
    rotationClass: '',
    page: 1,
    pageSize: 20,
  });
  // El reporte es caro; se espera 350ms para que escribir en el buscador no dispare una
  // consulta por tecla. Los cambios de página/categoría también se benefician del mismo margen.
  const queryFilters = useDebounce(filters, 350);

  const [report, setReport] = useState(null);
  const [categories, setCategories] = useState([]);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const [promotionSelection, setPromotionSelection] = useState(null);
  const [promotionPercent, setPromotionPercent] = useState(10);
  const [promotionError, setPromotionError] = useState('');
  const [applying, setApplying] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    getCategories(controller.signal)
      .then((data) => setCategories(toCategoryOptions(data)))
      .catch((loadError) => {
        if (loadError?.name !== 'AbortError') setError(resolveUserFacingError(loadError, 'No se pudieron cargar las categorías.'));
      });
    return () => controller.abort();
  }, []);

  const loadReport = useCallback(async (signal) => {
    setLoading(true);
    setError('');
    try {
      const data = await getInventoryHealthReport(queryFilters, signal);
      setReport(data);
    } catch (loadError) {
      if (loadError?.name !== 'AbortError') setError(resolveUserFacingError(loadError, 'No se pudo cargar el reporte.'));
    } finally {
      setLoading(false);
    }
  }, [queryFilters]);

  useEffect(() => {
    const controller = new AbortController();
    loadReport(controller.signal);
    return () => controller.abort();
  }, [loadReport]);

  const handleFilterChange = (patch) => {
    setFilters((current) => ({ ...current, ...patch }));
  };

  const handleOpenPromotion = useCallback(async () => {
    setPromotionError('');
    setNotice('');
    try {
      const selection = await getDeadStockSelection(queryFilters);
      setPromotionSelection(selection);
    } catch (selectionError) {
      setError(selectionError.message || 'No se pudo preparar la selección de stock muerto.');
    }
  }, [queryFilters]);

  const handleApplyPromotion = async () => {
    if (!promotionSelection) return;
    setApplying(true);
    setPromotionError('');
    try {
      const result = await applyDeadStockPromotion(
        promotionSelection.productIds,
        Number(promotionPercent)
      );
      setNotice(`Promoción aplicada a ${result?.updatedCount ?? promotionSelection.totalCount} producto(s).`);
      setPromotionSelection(null);
      await loadReport();
    } catch (applyError) {
      setPromotionError(applyError.message || 'No se pudo aplicar la promoción.');
    } finally {
      setApplying(false);
    }
  };

  const promotionAvailable = isPromotionAvailable(report?.summary);

  // S8: el título y las acciones viven en el Topbar; la página no pinta un segundo encabezado.
  useTopbarConfig(() => ({
    icon: BarChart3,
    title: 'Salud de inventario',
    subtitle: 'Rotación comercial, stock muerto y capital inmovilizado. La ventana de ventas y el umbral de estancamiento se calculan en el servidor.',
    actions: (
      <>
        <button
          type="button"
          className="ent-btn ent-btn-secondary ent-btn-sm"
          onClick={() => loadReport()}
          disabled={loading}
        >
          <RefreshCw size={15} aria-hidden="true" />
          Actualizar
        </button>
        <button
          type="button"
          className="ent-btn ent-btn-primary ih-promotion-cta"
          onClick={handleOpenPromotion}
          disabled={loading || !promotionAvailable}
          aria-disabled={loading || !promotionAvailable}
          title="Abrir la edición múltiple de precios del Paso 9 con los productos muertos"
        >
          <Tag size={16} aria-hidden="true" />
          Aplicar promoción / descuento
        </button>
      </>
    ),
  }), [loadReport, loading, promotionAvailable, handleOpenPromotion]);

  return (
    <>
      <InventoryHealthDashboard
        report={report}
        loading={loading}
        error={error}
        filters={filters}
        appliedFilters={queryFilters}
        categories={categories}
        onFilterChange={handleFilterChange}
        onPageChange={(page) => handleFilterChange({ page })}
        onPreviousPage={() => handleFilterChange({ page: Math.max(1, filters.page - 1) })}
        onNextPage={() => handleFilterChange({ page: filters.page + 1 })}
      />
      {notice && <div className="ih-notice">{notice}</div>}
      {promotionSelection && (
        <PromotionModal
          selection={promotionSelection}
          percentage={promotionPercent}
          onPercentageChange={setPromotionPercent}
          onClose={() => setPromotionSelection(null)}
          onApply={handleApplyPromotion}
          applying={applying}
          error={promotionError}
        />
      )}
    </>
  );
}
