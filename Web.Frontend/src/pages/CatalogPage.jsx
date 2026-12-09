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
import { useMediaQuery } from '../utils/useMediaQuery';
import Pagination from '../components/ui/Pagination';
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
  useEffect(() => {
    const previousRate = previousRateRef.current;
    previousRateRef.current = exchangeRate;
    if (shouldRefetchOnRateChange(previousRate, exchangeRate)) {
      setReloadToken((t) => t + 1);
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

  return (
    <div className="catalog-page">
      {/* ── Encabezado Principal ── */}
      <div className="catalog-header flex-between mb-4">
        <h2 className="catalog-title flex-align-center gap-2">
          <Package size={26} className="color-primary flex-shrink-0" />
          <span>Catálogo de Productos</span>
        </h2>
        <div className="flex-align-center gap-2">
          <button
            type="button"
            className="btn btn-outline btn-sm flex-align-center cat-gap-6"
            onClick={() => setReloadToken((t) => t + 1)}
            disabled={loading}
          >
            <RefreshCw size={16} className={loading ? 'animate-spin' : ''} /> Actualizar
          </button>
        </div>
      </div>

      {/* ── Barra de Búsqueda, Selector de Moneda y Botón de Precio al Mayor ── */}
      <div className="card p-3 cat-card-mb">
        <div className="catalog-controls-row d-flex align-center gap-3 w-full">
          <form onSubmit={handleSearchSubmit} className="flex-1 w-full">
            <div className="form-group mb-0 cat-search-wrap w-full">
              <input
                id="catalog-search-input"
                type="text"
                className="form-control cat-search-input"
                placeholder="Buscar por nombre o SKU..."
                value={search}
                onChange={handleSearchChange}
              />
              <Search size={18} className="cat-search-icon opacity-50" />
            </div>
          </form>

          {/* ── Filtro de Categorías del Catálogo (incluye subcategorías) ── */}
          <div className="flex-align-center cat-gap-6">
            <span className="text-xs text-muted font-medium text-nowrap">Categoría:</span>
            <select
              className="form-control form-control-sm cat-select-category"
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
          </div>

          {/* ── 1. Selector Desplegable de Moneda (moneda local del perfil por defecto) ── */}
          <div className="flex-align-center cat-gap-6">
            <span className="text-xs text-muted font-medium text-nowrap">Moneda:</span>
            <select
              className="form-control form-control-sm font-bold cat-select-currency"
              value={currency}
              onChange={(e) => setCurrency(e.target.value)}
            >
              {currencyOptions.map((option) => (
                <option key={option.value} value={option.value}>{option.label}</option>
              ))}
            </select>
          </div>

          {/* ── 2. Selector de Ordenamiento ── */}
          <div className="flex-align-center cat-gap-6">
            <span className="text-xs text-muted font-medium text-nowrap">Ordenar:</span>
            <select
              className="form-control form-control-sm cat-select-sort"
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
          </div>

          {/* Botón para mostrar / ocultar Precios al Mayor (Desactivado por defecto) */}
          <button
            type="button"
            className={`btn ${showWholesale ? 'btn-primary' : 'btn-outline'} btn-sm catalog-wholesale-toggle-btn cat-wholesale-btn`}
            onClick={() => setShowWholesale(!showWholesale)}
          >
            <Tag size={16} /> {showWholesale ? 'Ocultar Precios al Mayor' : 'Mostrar Precios al Mayor'}
          </button>
        </div>
      </div>

      {/* ── Estado de Carga / Sin Resultados ── */}
      {loading ? (
        <div className="card text-center flex-column flex-align-center justify-center gap-3 cat-loading-pad">
          <Loader2 size={36} className="animate-spin color-primary mx-auto" />
          <p className="text-muted font-medium">Cargando productos del catálogo...</p>
        </div>
      ) : products.length === 0 ? (
        <div className="card text-center text-muted cat-empty-pad">
          <Package size={48} className="mx-auto mb-3 text-muted opacity-50" />
          <h3 className="font-bold text-lg mb-1 cat-empty-title">No hay productos encontrados</h3>
          <p className="text-sm cat-empty-text">
            {search ? 'No se encontraron productos que coincidan con la búsqueda.' : 'El inventario de productos está vacío.'}
          </p>
        </div>
      ) : (
        <>
          {/* ── 3A. VISTA ESCRITORIO (COLUMNAS DE PRECIO SEGÚN MONEDA SELECCIONADA) ── */}
          {!isMobile && (
          <div className="catalog-desktop-view card padding-none overflow-hidden cat-desktop-card">
            <table className="cart-table text-left">
              <thead>
                <tr className="cat-th-row">
                  <th
                    className="cat-th cat-th-sku"
                    tabIndex={0}
                    aria-sort={getAriaSort('sku')}
                    onClick={() => handleSort('sku')}
                    onKeyDown={(e) => handleHeaderKeyDown(e, 'sku')}
                    title="Ordenar por cantidad de dígitos del código de barras"
                  >
                    <div className="d-inline-flex align-center gap-1">
                      SKU {renderSortIcon('sku')}
                    </div>
                  </th>
                  <th
                    className="cat-th"
                    tabIndex={0}
                    aria-sort={getAriaSort('name')}
                    onClick={() => handleSort('name')}
                    onKeyDown={(e) => handleHeaderKeyDown(e, 'name')}
                    title="Ordenar alfabéticamente por nombre"
                  >
                    <div className="d-inline-flex align-center gap-1">
                      Producto {renderSortIcon('name')}
                    </div>
                  </th>
                  <th
                    className="cat-th text-right text-nowrap"
                    tabIndex={0}
                    aria-sort={getAriaSort('price')}
                    onClick={() => handleSort('price')}
                    onKeyDown={(e) => handleHeaderKeyDown(e, 'price')}
                    title="Ordenar por precio al detal"
                  >
                    <div className="d-inline-flex align-center justify-end gap-1">
                      Precio Detal ({activeCurrencyLabel}) {renderSortIcon('price')}
                    </div>
                  </th>
                  
                  {/* Columnas dinámicas de Precio al Mayor */}
                  {showWholesale && (
                    <>
                      <th className="cat-th-wholesale-price">
                        Precio Mayor ({activeCurrencyLabel})
                      </th>
                      <th className="cat-th-wholesale-min">
                        Cant. Mín. Mayor
                      </th>
                    </>
                  )}

                  <th
                    className="cat-th text-center cat-th-stock"
                    tabIndex={0}
                    aria-sort={getAriaSort('stock')}
                    onClick={() => handleSort('stock')}
                    onKeyDown={(e) => handleHeaderKeyDown(e, 'stock')}
                    title="Ordenar por cantidad en stock"
                  >
                    <div className="d-inline-flex align-center justify-center gap-1">
                      Stock {renderSortIcon('stock')}
                    </div>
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

                  const isIndepParent = p.isGroupHeader && p.hasIndependentPricing;

                  // Formato según Moneda seleccionada
                  const displayRetail = isIndepParent ? '—' : (isPrimaryCurrency ? monetary.formatPrimary(retailUSD) : monetary.formatSecondary(retailBsS));
                  const displayWholesale = isIndepParent ? '—' : (isPrimaryCurrency ? monetary.formatPrimary(wholesaleUSD) : monetary.formatSecondary(wholesaleBsS));

                  return (
                    <tr key={p.id} className="cat-td-row">
                      <td className="cat-td font-mono text-muted">{p.sku || '-'}</td>
                      <td className="cat-td font-medium">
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

                      <td className="cat-td text-right text-nowrap font-mono font-bold" title={isIndepParent ? 'Precios individuales definidos en cada variante' : undefined}>
                        {displayRetail}
                      </td>

                      {/* Celdas dinámicas de Precio al Mayor */}
                      {showWholesale && (
                        <>
                          <td className="cat-td-wholesale-price font-bold font-mono" title={isIndepParent ? 'Precios individuales definidos en cada variante' : undefined}>
                            <span style={{ color: isIndepParent ? 'inherit' : wholesaleColor }}>
                              {displayWholesale}
                            </span>
                            {!isIndepParent && !hasRealWholesale && (
                              <span className="cat-wholesale-detal-note">
                                (Detal)
                              </span>
                            )}
                          </td>
                          <td className="cat-td-wholesale-min font-bold">
                            <span style={{ color: (isIndepParent || hasRealWholesale) ? 'inherit' : 'var(--warning)' }}>
                              {isIndepParent ? '—' : `${minQty} ${unitStr}`}
                            </span>
                          </td>
                        </>
                      )}
                      <td className="cat-td text-center">
                        {p.isCashAdvance ? (
                          <span className="badge cat-badge-service">
                            Servicio
                          </span>
                        ) : (
                          <>
                            <span 
                              className={`badge ${stockQty > 0 ? 'badge-success' : 'badge-danger'}`} 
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
          <div className="catalog-mobile-view">
            {products.map((p) => {
              // 8.186-T2 (S1/S3): Detal/Mayor efectivos proyectados server-side (motor único);
              // el canónico local queda solo como fallback documentado si el campo no viene.
              const { retailUSD, retailBsS, hasRealWholesale, wholesaleUSD, wholesaleBsS } = resolveCatalogProductPrices(p, exchangeRate);

              const minQty = Math.round(hasRealWholesale ? (p.minWholesaleQuantity || 1) : 1);
              const wholesaleColor = hasRealWholesale ? 'var(--primary-color)' : 'var(--warning)';

              const stockQty = p.isGroupHeader ? (p.consolidatedStock ?? 0) : (p.stockQuantity ?? p.stock ?? 0);
              const unitStr = p.unitOfMeasureStr || (p.unitOfMeasure !== undefined && p.unitOfMeasure !== 0 ? p.unitOfMeasure : 'Und');

              const displayRetail = isPrimaryCurrency ? monetary.formatPrimary(retailUSD) : monetary.formatSecondary(retailBsS);
              const displayWholesale = isPrimaryCurrency ? monetary.formatPrimary(wholesaleUSD) : monetary.formatSecondary(wholesaleBsS);

              return (
                <div key={p.id} className="catalog-mobile-card">
                  {/* Renglón 1: SKU a la izquierda, STOCK a la derecha */}
                  <div className="catalog-mobile-card-row1">
                    <span className="font-mono text-xs text-muted">
                      SKU: <strong>{p.sku || '-'}</strong>
                    </span>
                    {p.isCashAdvance ? (
                      <span className="badge cat-badge-service-lg">
                        Servicio
                      </span>
                    ) : (
                      <span className={`badge ${stockQty > 0 ? 'badge-success' : 'badge-danger'} cat-badge-stock-lg`}>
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
                      <span className="font-bold font-mono text-nowrap text-base">
                        {displayRetail}
                      </span>
                    </div>

                    <div className="text-right d-flex flex-column align-end">
                      <span className="text-xs text-muted">Stock Disponible</span>
                      <span className="font-bold cat-mobile-stock-num">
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
                          <div className="font-bold font-mono text-nowrap cat-wholesale-num" style={{ color: wholesaleColor }}>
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

          {/* ── 5. BARRA DE PAGINACIÓN AVANZADA CENTRADA (Ambas Versiones) ── */}
          <Pagination
            currentPage={currentPage}
            totalPages={totalPages}
            totalCount={totalCount}
            onPageChange={(p) => setCurrentPage(p)}
            loading={loading}
            itemLabel="productos"
          />
        </>
      )}
    </div>
  );
}
