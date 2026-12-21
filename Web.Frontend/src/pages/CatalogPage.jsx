import { useState, useEffect, useCallback, useRef, useMemo } from 'react';
import { api } from '../services/api';
import { getCategories, toCategoryOptions } from '../services/categoriesApi';
import { Package, Search, Loader2, RefreshCw, Tag, ArrowUpDown, ArrowUp, ArrowDown } from 'lucide-react';
import { useExchangeRate } from '../context/ExchangeRateContext';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import {
  MONETARY_MODE_DUAL,
  displayCurrencyCode,
  normalizeCurrencyCode,
  normalizeMonetaryProfile,
} from '../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../components/register/registerFormLogic';
import { resolveBsSPrice, resolveEffectiveBsS, shouldRefetchOnRateChange } from '../utils/formatters';
import { createCoalescedTrigger } from '../utils/signalrDebounce';
import { useMediaQuery } from '../utils/useMediaQuery';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import { useTopbarConfig } from '../context/TopbarContext';
import RoleGuard from '../navigation/RoleGuard';
import './CatalogPage.css';

/**
 * 8.211-T4b2b2b (S9): opciones del filtro de moneda del catálogo. En `Dual` se ofrecen primaria y
 * secundaria; en `Single` sólo la primaria. El valor interno es el código ISO canónico.
 * @param {object} [profile]
 */
export function buildCatalogCurrencyOptions(profile) {
  const normalized = normalizeMonetaryProfile(profile);
  const options = [{
    value: normalizeCurrencyCode(normalized.primaryCurrencyCode),
    label: displayCurrencyCode(normalized.primaryCurrencyCode),
  }];

  if (normalized.mode === MONETARY_MODE_DUAL) {
    options.push({
      value: normalizeCurrencyCode(normalized.secondaryCurrencyCode),
      label: displayCurrencyCode(normalized.secondaryCurrencyCode),
    });
  }

  return options;
}

/**
 * Moneda local del perfil: secundaria en `Dual`, primaria en `Single`.
 * @param {object} [profile]
 */
export function resolveCatalogCurrencySelection(profile) {
  const normalized = normalizeMonetaryProfile(profile);
  const local = resolveLocalCurrencyProfile(normalized);
  return local.code || normalizeCurrencyCode(normalized.primaryCurrencyCode) || 'USD';
}

/**
 * 8.179-T3 (S4): URL del fetch paginado del catálogo. `categoryId` viaja sólo cuando hay
 * selección; el backend filtra por la categoría y todo su subárbol.
 */
export function buildProductsQuery({ page, pageSize, filter, sortBy, isDescending, categoryId }) {
  const filterParam = filter ? `&filter=${encodeURIComponent(filter)}` : '';
  const sortParam = sortBy ? `&sortBy=${encodeURIComponent(sortBy)}&isDescending=${isDescending}` : '';
  const categoryParam = categoryId ? `&categoryId=${encodeURIComponent(categoryId)}` : '';
  return `/api/products?page=${page}&pageSize=${pageSize}${filterParam}${sortParam}${categoryParam}`;
}

/** Al cambiar el filtro de categoría ('' = Todas las categorías) se vuelve a la página 1. */
export function resolveCategorySelection(value) {
  return { categoryId: value || '', page: 1 };
}

/** Al cambiar el término de búsqueda, aplica el filtro y reinicia la paginación a 1. */
export function resolveCatalogSearchUpdate(searchValue, currentAppliedSearch) {
  const nextFilter = searchValue ?? '';
  if (nextFilter === (currentAppliedSearch ?? '')) {
    return null;
  }
  return { debouncedSearch: nextFilter, page: 1 };
}

/**
 * 8.186-T2 (S1/S3): precios que muestran las grillas del catálogo (escritorio y móvil). El Bs.S
 * Detal/Mayor es el EFECTIVO proyectado por el servidor con el motor único de redondeo
 * (`effectivePriceBsS` / `effectiveWholesalePriceBsS` + tasa vigente); web NO replica la política
 * en JS. Solo si el campo falta o viene <= 0 se usa el fallback canónico de legado (USD × tasa con
 * techo / snapshot persistido, 8.143). Regla Mayor vigente: con mayor real se muestra el efectivo
 * Mayor; sin mayor real hereda el Detal.
 */
export function resolveCatalogProductPrices(product, exchangeRate) {
  const retailUSD = product.priceUSD || 0;
  const retailBsS = resolveEffectiveBsS(
    product.effectivePriceBsS,
    resolveBsSPrice(product.priceUSD, product.priceBsS, exchangeRate)
  );

  // Regla 2: ¿Tiene descuento de precio al mayor real configurado?
  const hasRealWholesale = (product.hasWholesale || product.priceWholesaleUSD > 0) && product.priceWholesaleUSD > 0 && product.priceWholesaleUSD < retailUSD;

  // Regla 2: Si NO tiene precio al mayor, hereda el precio al detal
  const wholesaleUSD = hasRealWholesale ? product.priceWholesaleUSD : retailUSD;
  const wholesaleBsS = hasRealWholesale
    ? resolveEffectiveBsS(
        product.effectiveWholesalePriceBsS,
        resolveBsSPrice(product.priceWholesaleUSD, 0, exchangeRate)
      )
    : retailBsS;

  return { retailUSD, retailBsS, hasRealWholesale, wholesaleUSD, wholesaleBsS };
}

/**
 * S6: tono WCAG del pill de stock. `out` si no hay unidades, `low` dentro del umbral del
 * producto (fallback 5 cuando falta o es <= 0) y `ok` por encima. Compartido por escritorio
 * y móvil para que color y texto nunca divergan.
 */
export function resolveStockTone(stockQty, lowStockThreshold) {
  const quantity = Number(stockQty);
  if (!Number.isFinite(quantity) || quantity <= 0) return 'out';

  const threshold = Number(lowStockThreshold);
  const safeThreshold = Number.isFinite(threshold) && threshold > 0 ? threshold : 5;
  return quantity <= safeThreshold ? 'low' : 'ok';
}

export default function CatalogPage() {
  return (
    <RoleGuard view="catalog">
      <CatalogPageContent />
    </RoleGuard>
  );
}

function CatalogPageContent() {
  const { exchangeRate } = useExchangeRate();
  const monetary = useMonetaryProfile();
  const isMobile = useMediaQuery('(max-width: 640px)');
  const [products, setProducts] = useState([]);
  const [loading, setLoading] = useState(false);
  const [search, setSearch] = useState('');
  const [debouncedSearch, setDebouncedSearch] = useState('');
  const debouncedSearchRef = useRef(debouncedSearch);
  debouncedSearchRef.current = debouncedSearch;
  const searchTimerRef = useRef(null);

  const currencyOptions = useMemo(
    () => buildCatalogCurrencyOptions(monetary.profile),
    [monetary.profile]
  );
  const defaultCurrency = useMemo(
    () => resolveCatalogCurrencySelection(monetary.profile),
    [monetary.profile]
  );

  // Filtro de Moneda: arranca en la moneda local del perfil (Bs.S/COP en Dual, primaria en Single).
  const [currency, setCurrency] = useState(defaultCurrency);

  // Botón desactivado por defecto al entrar al catálogo
  const [showWholesale, setShowWholesale] = useState(false);

  // Ordenamiento dinámico
  const [sortBy, setSortBy] = useState('name');
  const [sortDescending, setSortDescending] = useState(false);

  // Paginación de 25 elementos por página
  const [currentPage, setCurrentPage] = useState(1);
  const [totalCount, setTotalCount] = useState(0);
  const [totalPages, setTotalPages] = useState(1);
  const pageSize = 25;

  // 8.7-M9: un SOLO efecto orquestador por página con AbortController. Los handlers de
  // sort/paginación/búsqueda solo cambian estado; el efecto dispara un único fetch por cambio.
  const [reloadToken, setReloadToken] = useState(0);

  // 8.179-T3 (S4): filtro de categorías. La carga es no bloqueante: si falla, el select
  // queda sólo con "Todas las categorías" y el catálogo sigue operativo.
  const [categories, setCategories] = useState([]);
  const [categoryId, setCategoryId] = useState('');
  const categoryOptions = toCategoryOptions(categories);

  const primaryCurrency = normalizeCurrencyCode(monetary.primaryCurrencyCode);
  const activeCurrencyLabel = currencyOptions.find((option) => option.value === currency)?.label
    || displayCurrencyCode(currency);
  const isPrimaryCurrency = currency === primaryCurrency;

  // Un cambio de perfil (p. ej. Dual USD/VES → Single COP) invalida la selección anterior.
  useEffect(() => {
    if (!currencyOptions.some((option) => option.value === currency)) {
      setCurrency(defaultCurrency);
    }
  }, [currency, currencyOptions, defaultCurrency]);

  // 8.186-T2 (S1): la proyección del efectivo es server-side con la tasa vigente; cuando la tasa
  // cambia (SignalR) el catálogo refetchea para reproyectar. La transición inicial 0 → tasa no
  // refetchea: el fetch de montaje ya usó la tasa del servidor (evita el doble fetch inicial).
  const previousRateRef = useRef(exchangeRate);
  const rateRefreshTriggerRef = useRef(null);
  useEffect(() => {
    const trigger = createCoalescedTrigger(() => {
      setReloadToken((t) => t + 1);
    });
    rateRefreshTriggerRef.current = trigger;
    return () => {
      trigger.cancel();
      rateRefreshTriggerRef.current = null;
    };
  }, []);
  useEffect(() => {
    const previousRate = previousRateRef.current;
    previousRateRef.current = exchangeRate;
    if (shouldRefetchOnRateChange(previousRate, exchangeRate)) {
      rateRefreshTriggerRef.current?.schedule();
    }
  }, [exchangeRate]);

  useEffect(() => {
    const controller = new AbortController();
    getCategories(controller.signal)
      .then((data) => {
        if (!controller.signal.aborted) setCategories(data);
      })
      .catch((err) => {
        if (err?.name !== 'AbortError') {
          console.error('[CatalogPage] Error cargando categorías:', err);
        }
      });
    return () => controller.abort();
  }, []);

  // Al cambiar el término de búsqueda, aplica el filtro y reinicia la página a 1 en el mismo lote
  // para emitir un único fetch sin resetear en el montaje inicial ni ante otros filtros.
  useEffect(() => {
    const next = resolveCatalogSearchUpdate(search, debouncedSearchRef.current);
    if (!next) return undefined;

    searchTimerRef.current = setTimeout(() => {
      searchTimerRef.current = null;
      setDebouncedSearch(next.debouncedSearch);
      setCurrentPage(next.page);
    }, 300);

    return () => {
      if (searchTimerRef.current) {
        clearTimeout(searchTimerRef.current);
        searchTimerRef.current = null;
      }
    };
  }, [search]);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    const url = buildProductsQuery({
      page: currentPage,
      pageSize,
      filter: debouncedSearch,
      sortBy,
      isDescending: sortDescending,
      categoryId,
    });

    api.get(url, controller.signal)
      .then((data) => {
        const items = data?.items || (Array.isArray(data) ? data : []);
        const total = data?.totalCount ?? items.length;
        const pages = data?.totalPages ?? (Math.ceil(total / pageSize) || 1);

        setProducts(items);
        setTotalCount(total);
        setTotalPages(pages);

        window.scrollTo({ top: 0, behavior: 'smooth' });
        const mainContent = document.querySelector('.app-content') || document.querySelector('.catalog-page');
        if (mainContent) {
          mainContent.scrollTo({ top: 0, behavior: 'smooth' });
        }
      })
      .catch((err) => {
        if (err?.name !== 'AbortError') {
          console.error('[CatalogPage] Error cargando catálogo:', err);
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });

    return () => controller.abort();
  }, [debouncedSearch, sortBy, sortDescending, currentPage, reloadToken, categoryId]);

  const handleSort = useCallback((column) => {
    if (sortBy === column) {
      setSortDescending((d) => !d);
    } else {
      setSortBy(column);
      setSortDescending(false);
    }
    setCurrentPage(1);
  }, [sortBy]);

  const renderSortIcon = (column) => {
    if (sortBy !== column) {
      return <ArrowUpDown size={14} className="text-muted cat-sort-icon-muted" />;
    }
    return sortDescending
      ? <ArrowDown size={14} className="color-primary cat-sort-icon" />
      : <ArrowUp size={14} className="color-primary cat-sort-icon" />;
  };

  const getAriaSort = (column) => (
    sortBy === column ? (sortDescending ? 'descending' : 'ascending') : 'none'
  );

  const handleHeaderKeyDown = (e, column) => {
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault();
      handleSort(column);
    }
  };

  const handleSearchChange = (e) => {
    setSearch(e.target.value);
  };

  const handleSearchSubmit = (e) => {
    e.preventDefault();
    if (searchTimerRef.current) {
      clearTimeout(searchTimerRef.current);
      searchTimerRef.current = null;
    }
    setDebouncedSearch(search);
    setCurrentPage(1);
  };

  const handleCategoryChange = (e) => {
    const next = resolveCategorySelection(e.target.value);
    setCategoryId(next.categoryId);
    setCurrentPage(next.page);
  };

  const handleRefresh = useCallback(() => {
    setReloadToken((t) => t + 1);
  }, []);

  // S4: el título y la acción viven en el slot derecho del Topbar; la página ya no pinta
  // un segundo encabezado con su propio botón flotante.
  useTopbarConfig(() => ({
    icon: Package,
    title: 'Catálogo de Productos',
    subtitle: 'Productos con precio de detalle, precio al mayor y stock disponible.',
    actions: (
      <button
        type="button"
        className="ent-btn ent-btn-secondary ent-btn-sm"
        onClick={handleRefresh}
        disabled={loading}
      >
        <RefreshCw size={15} className={loading ? 'spin' : ''} aria-hidden="true" /> Actualizar
      </button>
    ),
  }), [handleRefresh, loading]);

  return (
    <div className="catalog-page">
      <section className="ent-table-card cat-table-card">
        {/* ── Toolbar: búsqueda, categoría, moneda (solo Dual), orden y precios al mayor ── */}
        <div className="ent-table-toolbar catalog-controls-row cat-toolbar">
          <form onSubmit={handleSearchSubmit} className="ent-search cat-search" role="search">
            <Search size={16} className="ent-search-icon" aria-hidden="true" />
            <input
              id="catalog-search-input"
              type="text"
              maxLength={120}
              value={search}
              onChange={handleSearchChange}
              placeholder="Buscar por nombre o SKU..."
              aria-label="Buscar productos por nombre o SKU"
            />
          </form>

          {/* ── Filtro de Categorías del Catálogo (incluye subcategorías) ── */}
          <label className="cat-filter cat-filter-category">
            <span className="cat-filter-label">Categoría:</span>
            <select
              className="ent-select is-compact"
              value={categoryId}
              onChange={handleCategoryChange}
              title="Filtrar por categoría (incluye subcategorías)"
            >
              <option value="">Todas las categorías</option>
              {categoryOptions.map((option) => (
                <option key={option.value} value={option.value} title={option.path}>
                  {option.label}
                </option>
              ))}
            </select>
          </label>

          {/* ── Selector de Moneda (solo existe cuando el perfil es Dual) ── */}
          {currencyOptions.length > 1 && (
            <label className="cat-filter cat-filter-currency">
              <span className="cat-filter-label">Moneda:</span>
              <select
                className="ent-select is-compact"
                value={currency}
                onChange={(e) => setCurrency(e.target.value)}
              >
                {currencyOptions.map((option) => (
                  <option key={option.value} value={option.value}>{option.label}</option>
                ))}
              </select>
            </label>
          )}

          {/* ── Selector de Ordenamiento ── */}
          <label className="cat-filter cat-filter-sort">
            <span className="cat-filter-label">Ordenar:</span>
            <select
              className="ent-select is-compact"
              value={`${sortBy}_${sortDescending ? 'desc' : 'asc'}`}
              onChange={(e) => {
                const [col, dir] = e.target.value.split('_');
                const isDesc = dir === 'desc';
                setSortBy(col);
                setSortDescending(isDesc);
                setCurrentPage(1);
              }}
            >
              <option value="name_asc">Nombre (A-Z)</option>
              <option value="name_desc">Nombre (Z-A)</option>
              <option value="price_asc">Precio (Menor a Mayor)</option>
              <option value="price_desc">Precio (Mayor a Menor)</option>
              <option value="stock_asc">Stock (Menor a Mayor)</option>
              <option value="stock_desc">Stock (Mayor a Menor)</option>
              <option value="sku_asc">SKU (Menos dígitos)</option>
              <option value="sku_desc">SKU (Más dígitos)</option>
            </select>
          </label>

          {/* Toggle de Precios al Mayor (desactivado por defecto) */}
          <button
            type="button"
            className={`ent-btn catalog-wholesale-toggle-btn cat-wholesale-btn ${showWholesale ? 'ent-btn-primary' : 'ent-btn-secondary'}`}
            aria-pressed={showWholesale}
            onClick={() => setShowWholesale(!showWholesale)}
          >
            <Tag size={15} aria-hidden="true" />
            {showWholesale ? 'Ocultar precios al mayor' : 'Mostrar precios al mayor'}
          </button>
        </div>

        {/* ── Estado de Carga / Sin Resultados ── */}
        {loading ? (
          <div className="ent-loading" role="status">
            <Loader2 size={20} className="animate-spin" aria-hidden="true" />
            Cargando productos del catálogo...
          </div>
        ) : products.length === 0 ? (
          <div className="ent-empty">
            <span className="ent-empty-icon" aria-hidden="true">
              <Package size={26} />
            </span>
            <p className="ent-empty-title">No hay productos encontrados</p>
            <p className="ent-empty-subtitle">
              {search ? 'No se encontraron productos que coincidan con la búsqueda.' : 'El inventario de productos está vacío.'}
            </p>
          </div>
        ) : (
        <>
          {/* ── 3A. VISTA ESCRITORIO (COLUMNAS DE PRECIO SEGÚN MONEDA SELECCIONADA) ── */}
          {!isMobile && (
          <div className="ent-table-scroll catalog-desktop-view">
            <table className="ent-table ent-table--caps cat-table">
              <thead>
                <tr>
                  <th
                    className="cat-th cat-th-sku"
                    tabIndex={0}
                    aria-sort={getAriaSort('sku')}
                    onClick={() => handleSort('sku')}
                    onKeyDown={(e) => handleHeaderKeyDown(e, 'sku')}
                    title="Ordenar por cantidad de dígitos del código de barras"
                  >
                    <span className="cat-th-inner">SKU {renderSortIcon('sku')}</span>
                  </th>
                  <th
                    className="cat-th"
                    tabIndex={0}
                    aria-sort={getAriaSort('name')}
                    onClick={() => handleSort('name')}
                    onKeyDown={(e) => handleHeaderKeyDown(e, 'name')}
                    title="Ordenar alfabéticamente por nombre"
                  >
                    <span className="cat-th-inner">Producto {renderSortIcon('name')}</span>
                  </th>
                  <th
                    className="cat-th is-right"
                    tabIndex={0}
                    aria-sort={getAriaSort('price')}
                    onClick={() => handleSort('price')}
                    onKeyDown={(e) => handleHeaderKeyDown(e, 'price')}
                    title="Ordenar por precio al detal"
                  >
                    <span className="cat-th-inner">Precio Detal ({activeCurrencyLabel}) {renderSortIcon('price')}</span>
                  </th>

                  {/* Columnas dinámicas de Precio al Mayor */}
                  {showWholesale && (
                    <>
                      <th className="is-right">
                        Precio Mayor ({activeCurrencyLabel})
                      </th>
                      <th className="is-center">
                        Cant. Mín. Mayor
                      </th>
                    </>
                  )}

                  <th
                    className="cat-th is-center cat-th-stock"
                    tabIndex={0}
                    aria-sort={getAriaSort('stock')}
                    onClick={() => handleSort('stock')}
                    onKeyDown={(e) => handleHeaderKeyDown(e, 'stock')}
                    title="Ordenar por cantidad en stock"
                  >
                    <span className="cat-th-inner">Stock {renderSortIcon('stock')}</span>
                  </th>
                </tr>
              </thead>
              <tbody>
                {products.map((p) => {
                  // 8.186-T2 (S1/S3): Detal/Mayor efectivos proyectados server-side (motor único);
                  // el canónico local queda solo como fallback documentado si el campo no viene.
                  const { retailUSD, retailBsS, hasRealWholesale, wholesaleUSD, wholesaleBsS } = resolveCatalogProductPrices(p, exchangeRate);

                  // Regla 3: Si hereda detal, unidades mínimas por defecto en "1" (en lugar de "0"), siempre entero sin decimales
                  const minQty = Math.round(hasRealWholesale ? (p.minWholesaleQuantity || 1) : 1);

                  // [8.103]
                  const wholesaleColor = hasRealWholesale ? 'var(--primary-color)' : 'var(--warning)';

                  const stockQty = p.isGroupHeader ? (p.consolidatedStock ?? 0) : (p.stockQuantity ?? p.stock ?? 0);
                  const unitStr = p.unitOfMeasureStr || (p.unitOfMeasure !== undefined && p.unitOfMeasure !== 0 ? p.unitOfMeasure : 'Und');
                  const stockTone = resolveStockTone(stockQty, p.lowStockThreshold);

                  const isIndepParent = p.isGroupHeader && p.hasIndependentPricing;

                  // Formato según Moneda seleccionada
                  const displayRetail = isIndepParent ? '—' : (isPrimaryCurrency ? monetary.formatPrimary(retailUSD) : monetary.formatSecondary(retailBsS));
                  const displayWholesale = isIndepParent ? '—' : (isPrimaryCurrency ? monetary.formatPrimary(wholesaleUSD) : monetary.formatSecondary(wholesaleBsS));

                  return (
                    <tr key={p.id}>
                      <td><span className="cat-sku">{p.sku || '-'}</span></td>
                      <td>
                        <div className="d-inline-flex align-center gap-2 flex-wrap">
                          <span>{p.name}</span>
                          {p.isGroupHeader && (
                            <>
                              <span className="badge-variant-group">
                                {p.variantCount > 0 ? `${p.variantCount} variantes` : 'Grupo'}
                              </span>
                              {p.isStockShared && (
                                <span className="badge cat-badge-shared" title="Todas las presentaciones descuentan del stock centralizado del padre">
                                  Stock Compartido
                                </span>
                              )}
                              {p.hasIndependentPricing && (
                                <span className="badge cat-badge-indep" title="Cada presentación define su costo y precio individual">
                                  Precios Indep.
                                </span>
                              )}
                            </>
                          )}
                        </div>
                      </td>

                      <td className="is-right cat-money" title={isIndepParent ? 'Precios individuales definidos en cada variante' : undefined}>
                        {displayRetail}
                      </td>

                      {/* Celdas dinámicas de Precio al Mayor */}
                      {showWholesale && (
                        <>
                          <td className="is-right cat-money" title={isIndepParent ? 'Precios individuales definidos en cada variante' : undefined}>
                            <span style={{ color: isIndepParent ? 'inherit' : wholesaleColor }}>
                              {displayWholesale}
                            </span>
                            {!isIndepParent && !hasRealWholesale && (
                              <span className="cat-wholesale-detal-note">
                                (Detal)
                              </span>
                            )}
                          </td>
                          <td className="is-center font-bold">
                            <span style={{ color: (isIndepParent || hasRealWholesale) ? 'inherit' : 'var(--warning)' }}>
                              {isIndepParent ? '—' : `${minQty} ${unitStr}`}
                            </span>
                          </td>
                        </>
                      )}
                      <td className="is-center">
                        {p.isCashAdvance ? (
                          <span className="badge cat-badge-service">
                            Servicio
                          </span>
                        ) : (
                          <>
                            <span
                              className={`cat-stock-pill is-${stockTone}`}
                              title={p.isGroupHeader
                                ? (p.isStockShared ? 'Inventario centralizado en el producto padre' : 'Suma consolidada de todas las presentaciones')
                                : (p.parentProductId && p.parentIsStockShared ? 'Inventario centralizado del producto padre' : 'Inventario disponible')}
                            >
                              {stockQty} {unitStr !== 'Und' ? unitStr : ''}
                            </span>
                            {p.isGroupHeader && (
                              <div className="cat-consolidated-note">
                                (Consolidado)
                              </div>
                            )}
                          </>
                        )}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
          )}

          {/* ── 3B. VISTA MÓVIL (CARD LAYOUT CON FILTRO DE MONEDA Y ALERTAS VISUALES) ── */}
          {isMobile && (
          <div className="catalog-mobile-view cat-mobile-list">
            {products.map((p) => {
              // 8.186-T2 (S1/S3): Detal/Mayor efectivos proyectados server-side (motor único);
              // el canónico local queda solo como fallback documentado si el campo no viene.
              const { retailUSD, retailBsS, hasRealWholesale, wholesaleUSD, wholesaleBsS } = resolveCatalogProductPrices(p, exchangeRate);

              const minQty = Math.round(hasRealWholesale ? (p.minWholesaleQuantity || 1) : 1);
              const wholesaleColor = hasRealWholesale ? 'var(--primary-color)' : 'var(--warning)';

              const stockQty = p.isGroupHeader ? (p.consolidatedStock ?? 0) : (p.stockQuantity ?? p.stock ?? 0);
              const unitStr = p.unitOfMeasureStr || (p.unitOfMeasure !== undefined && p.unitOfMeasure !== 0 ? p.unitOfMeasure : 'Und');
              const stockTone = resolveStockTone(stockQty, p.lowStockThreshold);

              const displayRetail = isPrimaryCurrency ? monetary.formatPrimary(retailUSD) : monetary.formatSecondary(retailBsS);
              const displayWholesale = isPrimaryCurrency ? monetary.formatPrimary(wholesaleUSD) : monetary.formatSecondary(wholesaleBsS);

              return (
                <div key={p.id} className="catalog-mobile-card">
                  {/* Renglón 1: SKU a la izquierda, STOCK a la derecha */}
                  <div className="catalog-mobile-card-row1">
                    <span className="cat-sku">
                      SKU: {p.sku || '-'}
                    </span>
                    {p.isCashAdvance ? (
                      <span className="badge cat-badge-service-lg">
                        Servicio
                      </span>
                    ) : (
                      <span className={`cat-stock-pill is-${stockTone}`}>
                        {p.isGroupHeader ? `Total: ${stockQty}` : `Stock: ${stockQty}`} {unitStr}
                      </span>
                    )}
                  </div>

                  {/* Renglón 2: PRODUCTO en texto grande y negrita */}
                  <div className="catalog-mobile-card-title">
                    <div className="d-flex align-center cat-gap-6 flex-wrap">
                      <span>{p.name || p.productName || '-'}</span>
                      {p.isGroupHeader && (
                        <>
                          <span className="badge-variant-group">
                            {p.variantCount > 0 ? `${p.variantCount} variantes` : 'Grupo'}
                          </span>
                          {p.isStockShared && (
                            <span className="badge cat-badge-shared">
                              Stock Compartido
                            </span>
                          )}
                          {p.hasIndependentPricing && (
                            <span className="badge cat-badge-indep">
                              Precios Indep.
                            </span>
                          )}
                        </>
                      )}
                    </div>
                  </div>

                  {/* Renglón 3: PRECIO DETAL en Moneda seleccionada */}
                  <div className="catalog-mobile-card-prices">
                    <div className="d-flex flex-column">
                      <span className="text-xs text-muted">Precio Detal ({activeCurrencyLabel})</span>
                      <span className="cat-money text-nowrap text-base">
                        {displayRetail}
                      </span>
                    </div>

                    <div className="text-right d-flex flex-column align-end">
                      <span className="text-xs text-muted">Stock Disponible</span>
                      <span className="cat-money cat-mobile-stock-num">
                        {stockQty} {unitStr}
                      </span>
                    </div>
                  </div>

                  {/* Renglón 4 (Opcional): PRECIO AL MAYOR Y CANTIDAD MÍNIMA en Móvil */}
                  {showWholesale && (
                    <div className="catalog-wholesale-card-box mt-2" style={{ borderColor: hasRealWholesale ? 'var(--border)' : 'var(--warning)' }}>
                      <div className="d-flex justify-between align-center">
                        <div>
                          <div className="text-xs text-muted">
                            Precio al Mayor ({activeCurrencyLabel})
                            {!hasRealWholesale && <span className="cat-no-discount-note">(Sin Descuento)</span>}
                          </div>
                          <div className="cat-money text-nowrap cat-wholesale-num" style={{ color: wholesaleColor }}>
                            {displayWholesale}
                          </div>
                        </div>
                        <div className="text-right">
                          <div className="text-xs text-muted">Cant. Mínima</div>
                          <div className="font-bold text-nowrap" style={{ color: hasRealWholesale ? 'inherit' : 'var(--warning)' }}>
                            {minQty} {unitStr}
                          </div>
                        </div>
                      </div>
                    </div>
                  )}
                </div>
              );
            })}
          </div>
          )}

        </>
      )}

        {/* Paginador integrado al pie de la tarjeta (sin segunda tarjeta ni flecha morada) */}
        <EnterprisePagination
          currentPage={currentPage}
          totalPages={totalPages}
          totalCount={totalCount}
          onPageChange={(p) => setCurrentPage(p)}
          loading={loading}
          itemLabel="productos"
          itemLabelSingular="producto"
          pageSize={pageSize}
        />
      </section>
    </div>
  );
}
