import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  AlertTriangle,
  ArrowLeft,
  CheckCircle2,
  ClipboardList,
  Eye,
  ListChecks,
  Loader2,
  Minus,
  Plus,
  RefreshCw,
  ScanLine,
  Search,
  Trash2,
  X,
  XCircle,
} from 'lucide-react';
import {
  applyStockCount,
  cancelStockCount,
  closeStockCount,
  createStockCount,
  getReview,
  getStockCount,
  listStockCounts,
  removeItem,
  scanCode,
  setItemQuantity,
} from '../services/stockCountApi';
import { getCategories, toCategoryOptions } from '../services/categoriesApi';
import { useAuth } from '../context/AuthContext';
import { normalizeRole } from '../navigation/roleViews';
import RoleGuard from '../navigation/RoleGuard';
import BarcodeScannerModal from '../components/pos/BarcodeScannerModal';
import { useTopbarConfig } from '../context/TopbarContext';
import ConfirmModal from '../components/ui/ConfirmModal';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import ProductPickerModal from '../components/stockcount/ProductPickerModal';
import { formatDate, formatQuantity, formatTime, formatUSD } from '../utils/formatters';
import { sanitizeQuantityInput, QUANTITY_FRACTIONAL_MAX_LENGTH } from '../utils/inputSanitizers';
import { resolveUserFacingError } from '../utils/userFacingError';
import './StockCountPage.css';

/**
 * 8.180-T2 (S5): Paso 6 — conteo físico ciego en una sola vista (lista → detalle).
 * El flujo de conteo NUNCA muestra existencia teórica ni costo: solo producto + cantidad contada.
 * El descuadre (teórico, Δ, valores) vive exclusivamente en el panel review Admin/Manager.
 */

const STOCK_COUNT_STATUS_META = Object.freeze({
  0: Object.freeze({ label: 'Abierta', tone: 'open', hint: 'Sesión abierta: escanee y corrija cantidades.' }),
  1: Object.freeze({ label: 'Cerrada', tone: 'closed', hint: 'Teórico congelado: liste el descuadre para aplicar.' }),
  2: Object.freeze({ label: 'Aplicada', tone: 'applied', hint: 'Ajustes aplicados al stock (terminal).' }),
  3: Object.freeze({ label: 'Cancelada', tone: 'cancelled', hint: 'Sesión descartada (terminal).' }),
});

const UNKNOWN_STATUS_META = Object.freeze({ label: 'Desconocida', tone: 'unknown', hint: '' });

const STATUS_NAME_TO_CODE = Object.freeze({
  open: 0,
  closed: 1,
  applied: 2,
  cancelled: 3,
  canceled: 3,
});

const STATUS_FILTERS = Object.freeze([
  { value: '', label: 'Todos los estados' },
  { value: 'Open', label: 'Abiertas' },
  { value: 'Closed', label: 'Cerradas' },
  { value: 'Applied', label: 'Aplicadas' },
  { value: 'Cancelled', label: 'Canceladas' },
]);

/** Paginación estándar del sistema (misma densidad que Catálogo/Historial). */
export const PAGE_SIZE = 25;

/** El backend serializa `StockCountStatus` como numérico (0=Open … 3=Cancelled); tolera nombres. */
export function getStatusMeta(status) {
  if (typeof status === 'number') {
    return STOCK_COUNT_STATUS_META[status] ?? UNKNOWN_STATUS_META;
  }
  const raw = String(status ?? '').trim();
  if (raw !== '' && Number.isInteger(Number(raw))) {
    return STOCK_COUNT_STATUS_META[Number(raw)] ?? UNKNOWN_STATUS_META;
  }
  const code = STATUS_NAME_TO_CODE[raw.toLowerCase()];
  return code === undefined ? UNKNOWN_STATUS_META : STOCK_COUNT_STATUS_META[code];
}

/** Label + tono del estado, con contexto temporal de closedAt/appliedAt (appliedAt manda). */
export function buildStatusMeta(session) {
  const meta = getStatusMeta(session?.status);
  const stamp = session?.appliedAt || session?.closedAt || null;
  const context = stamp ? `${formatDate(stamp)} ${formatTime(stamp)}`.trim() : null;
  return { ...meta, context: context || null };
}

/** Crear/cerrar/aplicar/cancelar y ver el descuadre es exclusivo de Admin/Manager. */
export function canManageStockCount(role) {
  const normalized = normalizeRole(role);
  return normalized === 'Admin' || normalized === 'Manager';
}

/** Plural exacto de la lista: `1 sesión`, `0 sesiones`, `{n} sesiones`. */
export function formatSessionsCount(count) {
  const total = Number(count) || 0;
  return total === 1 ? '1 sesión' : `${total} sesiones`;
}

export function formatSignedQuantity(value) {
  const numeric = Number(value) || 0;
  if (numeric > 0) return `+${formatQuantity(numeric)}`;
  if (numeric < 0) return `-${formatQuantity(Math.abs(numeric))}`;
  return formatQuantity(0);
}

export function getDifferenceTone(value) {
  const numeric = Number(value) || 0;
  if (numeric > 0) return 'surplus';
  if (numeric < 0) return 'shortage';
  return 'even';
}

export const STOCK_COUNT_SCOPE = Object.freeze({
  All: 0,
  Category: 1,
  Products: 2,
});

export const MAX_SCOPE_PRODUCTS = 1000;

/** Etiqueta de alcance compartida: el backend ya calcula scopeDisplay. */
export function resolveStockCountScopeDisplay(session) {
  return session?.scopeDisplay || session?.scopeCategoryPath || 'Todo el inventario';
}

/** Body limpio del alta: exclusividad por scopeType y lista solo para Products. */
export function buildStockCountCreatePayload({
  name,
  scopeType,
  scopeCategoryId,
  scopeProducts,
  notes,
}) {
  const numericScope = Number(scopeType);
  const resolvedScope =
    numericScope === STOCK_COUNT_SCOPE.Category || numericScope === STOCK_COUNT_SCOPE.Products
      ? numericScope
      : STOCK_COUNT_SCOPE.All;
  const numericCategory = Number(scopeCategoryId);
  const productIds =
    resolvedScope === STOCK_COUNT_SCOPE.Products && Array.isArray(scopeProducts)
      ? scopeProducts
          .map((product) => Number(product?.id))
          .filter((id) => Number.isInteger(id) && id > 0)
      : null;

  return {
    name: String(name ?? '').trim(),
    scopeType: resolvedScope,
    scopeCategoryId:
      resolvedScope === STOCK_COUNT_SCOPE.Category &&
      Number.isInteger(numericCategory) &&
      numericCategory > 0
        ? numericCategory
        : null,
    scopeProductIds: productIds,
    notes: String(notes ?? '').trim() || null,
  };
}

/** 409 del backend cuando el SKU escaneado quedó fuera del alcance Products. */
export function isOutOfScopeScanError(error) {
  if (error?.status !== 409) return false;
  return /productos seleccionados|alcance de la sesi[oó]n/i.test(error?.message || '');
}

/**
 * Puente entre el POST /scan y el resolver del HUD del escáner: consume la MISMA promesa ya
 * lanzada (identidad por código), garantizando un único POST por escaneo.
 */
export function resolvePendingScanRequest(request, code) {
  if (!request || request.code !== String(code ?? '').trim()) return null;
  return request.promise;
}

export default function StockCountPage() {
  return (
    <RoleGuard view="stock-count">
      <StockCountPageContent />
    </RoleGuard>
  );
}

function StockCountPageContent() {
  const { user } = useAuth();
  const isElevated = canManageStockCount(user?.role);

  const [sessions, setSessions] = useState([]);
  const [sessionsLoading, setSessionsLoading] = useState(true);
  const [sessionsError, setSessionsError] = useState(null);
  const [statusFilter, setStatusFilter] = useState('');
  const [sessionSearch, setSessionSearch] = useState('');
  const [sessionPage, setSessionPage] = useState(1);
  const [itemsPage, setItemsPage] = useState(1);
  const [selectedSessionId, setSelectedSessionId] = useState(null);
  const [detail, setDetail] = useState(null);
  const [items, setItems] = useState([]);
  const [detailLoading, setDetailLoading] = useState(false);
  const [detailError, setDetailError] = useState(null);
  const [reloadToken, setReloadToken] = useState(0);
  const [scanFeedback, setScanFeedback] = useState(null);
  const [isScannerOpen, setIsScannerOpen] = useState(false);
  const [manualCode, setManualCode] = useState('');
  const [itemPendingId, setItemPendingId] = useState(null);
  const [isCreateOpen, setIsCreateOpen] = useState(false);
  const [createForm, setCreateForm] = useState({ name: '', scopeCategoryId: '', notes: '' });
  const [createScopeType, setCreateScopeType] = useState(STOCK_COUNT_SCOPE.All);
  const [scopeProducts, setScopeProducts] = useState([]);
  const [isProductPickerOpen, setIsProductPickerOpen] = useState(false);
  const [createError, setCreateError] = useState(null);
  const [isCreating, setIsCreating] = useState(false);
  const [categories, setCategories] = useState([]);
  const [review, setReview] = useState(null);
  const [reviewLoading, setReviewLoading] = useState(false);
  const [reviewError, setReviewError] = useState(null);
  const [pendingAction, setPendingAction] = useState(null);
  const [confirmState, setConfirmState] = useState(null);

  // El modal del escáner resuelve su HUD aparte del POST; este ref une ambas rutas a UNA promesa.
  const scanRequestRef = useRef(null);
  const manualInputRef = useRef(null);

  const selectedSession = detail?.session || sessions.find((s) => s.id === selectedSessionId) || null;
  const statusMeta = buildStatusMeta(selectedSession);
  const categoryOptions = useMemo(() => toCategoryOptions(categories), [categories]);

  // WPF `SessionSearchText`: filtra la lista ya cargada; el estado sigue resolviéndose en el backend.
  const normalizedSessionSearch = sessionSearch.trim().toLowerCase();
  const visibleSessions = useMemo(() => {
    const list = Array.isArray(sessions) ? sessions : [];
    if (!normalizedSessionSearch) return list;
    return list.filter((session) => String(session?.name || '').toLowerCase().includes(normalizedSessionSearch));
  }, [sessions, normalizedSessionSearch]);

  // Paginación estándar del sistema: sesiones e ítems contados, 25 por página.
  const sessionTotalPages = Math.ceil(visibleSessions.length / PAGE_SIZE) || 1;
  const pagedSessions = useMemo(
    () => visibleSessions.slice((sessionPage - 1) * PAGE_SIZE, sessionPage * PAGE_SIZE),
    [visibleSessions, sessionPage]
  );
  const itemsTotalPages = Math.ceil(items.length / PAGE_SIZE) || 1;
  const pagedItems = useMemo(
    () => items.slice((itemsPage - 1) * PAGE_SIZE, itemsPage * PAGE_SIZE),
    [items, itemsPage]
  );

  // Filtrar/buscar vuelve a la primera página; si el listado mengua, la página se recorta.
  useEffect(() => {
    setSessionPage(1);
  }, [statusFilter, normalizedSessionSearch]);

  useEffect(() => {
    if (sessionPage > sessionTotalPages) setSessionPage(sessionTotalPages);
  }, [sessionPage, sessionTotalPages]);

  // Cada sesión arranca en la primera página de ítems del detalle.
  useEffect(() => {
    setItemsPage(1);
  }, [selectedSessionId]);

  useEffect(() => {
    if (itemsPage > itemsTotalPages) setItemsPage(itemsTotalPages);
  }, [itemsPage, itemsTotalPages]);

  const loadSessions = useCallback(async (filter) => {
    setSessionsLoading(true);
    setSessionsError(null);
    try {
      setSessions(await listStockCounts(filter || undefined));
    } catch (err) {
      console.error('[StockCountPage] Error cargando sesiones:', err);
      setSessionsError(resolveUserFacingError(err, 'No se pudieron cargar las sesiones de conteo.'));
    } finally {
      setSessionsLoading(false);
    }
  }, []);

  useEffect(() => {
    loadSessions(statusFilter);
  }, [loadSessions, statusFilter]);

  // Categorías para el alcance de la sesión: carga no bloqueante (si falla solo queda "Todo el inventario").
  useEffect(() => {
    let cancelled = false;
    getCategories()
      .then((list) => {
        if (!cancelled) setCategories(list);
      })
      .catch((err) => console.error('[StockCountPage] Error cargando categorías:', err));
    return () => {
      cancelled = true;
    };
  }, []);

  useEffect(() => {
    // Al cambiar de sesión se resetea todo el estado del detalle para no arrastrar datos
    // de otra sesión (ítems, review y feedback incluidos).
    setDetail(null);
    setItems([]);
    setReview(null);
    setReviewError(null);
    setScanFeedback(null);
    setDetailError(null);

    if (!selectedSessionId) return undefined;

    let cancelled = false;
    setDetailLoading(true);
    getStockCount(selectedSessionId)
      .then((data) => {
        if (cancelled) return;
        setDetail(data || null);
        setItems(Array.isArray(data?.items) ? data.items : []);
      })
      .catch((err) => {
        if (cancelled) return;
        console.error('[StockCountPage] Error cargando detalle:', err);
        setDetailError(err?.message || 'No se pudo cargar el detalle de la sesión.');
      })
      .finally(() => {
        if (!cancelled) setDetailLoading(false);
      });

    return () => {
      cancelled = true;
    };
  }, [selectedSessionId, reloadToken]);

  const refreshDetail = useCallback(() => setReloadToken((token) => token + 1), []);

  const applyScannedItem = useCallback((item) => {
    if (!item) return;
    setItems((prev) => {
      const next = prev.filter((i) => i.productId !== item.productId);
      next.push(item);
      next.sort((a, b) => String(a.productName || '').localeCompare(String(b.productName || '')));
      return next;
    });
    setScanFeedback({
      type: 'success',
      text: `${item.productName} (${item.sku}) — contado: ${formatQuantity(item.countedQuantity)}`,
    });
  }, []);

  const runScan = useCallback(
    (rawCode, quantityDelta = 1) => {
      const code = String(rawCode ?? '').trim();
      if (!code || !selectedSessionId) return null;
      const promise = scanCode(selectedSessionId, code, quantityDelta)
        .then((item) => {
          applyScannedItem(item);
          return item;
        })
        .catch((err) => {
          const outOfScope = isOutOfScopeScanError(err);
          setScanFeedback({
            type: outOfScope ? 'scope' : 'error',
            text: outOfScope
              ? `Fuera de alcance: ${err?.message || 'el producto no pertenece a esta sesión.'}`
              : err?.message || `No se pudo procesar el código ${code}.`,
          });
          throw err;
        });
      scanRequestRef.current = { code, promise };
      return promise;
    },
    [selectedSessionId, applyScannedItem]
  );

  const handleScannedCode = useCallback(
    (code) => {
      // Único POST por escaneo: el modal también pide resolver el producto, y resolveScannedProduct
      // consume la promesa de ESTE mismo scan (ver scanRequestRef), nunca dispara otro fetch.
      runScan(code)?.catch(() => {});
    },
    [runScan]
  );

  const resolveScannedProduct = useCallback(async (code) => {
    const pending = resolvePendingScanRequest(scanRequestRef.current, code);
    if (!pending) return null;
    try {
      const item = await pending;
      return {
        id: item.productId,
        sku: item.sku,
        name: item.productName,
        // El contrato ciego no expone precio: el HUD del escáner muestra $0.00 como confirmación.
        priceUSD: 0,
        priceBsS: 0,
        isActive: true,
      };
    } catch {
      return null;
    }
  }, []);

  const handleManualSubmit = async (event) => {
    event.preventDefault();
    const code = manualCode.trim();
    if (!code) return;
    setManualCode('');
    try {
      await runScan(code);
    } catch {
      // El feedback no bloqueante ya quedó registrado en runScan.
    } finally {
      manualInputRef.current?.focus();
    }
  };

  const updateItemQuantity = useCallback(
    async (productId, quantity) => {
      if (!selectedSessionId) return false;
      setItemPendingId(productId);
      setScanFeedback(null);
      try {
        const updated = await setItemQuantity(selectedSessionId, productId, quantity);
        setItems((prev) => prev.map((i) => (i.productId === updated.productId ? updated : i)));
        return true;
      } catch (err) {
        setScanFeedback({ type: 'error', text: err?.message || 'No se pudo actualizar la cantidad contada.' });
        return false;
      } finally {
        setItemPendingId(null);
      }
    },
    [selectedSessionId]
  );

  const handleAdjustItem = (item, delta) => {
    const next = Math.max(0, Number(item.countedQuantity) + delta);
    if (next === Number(item.countedQuantity)) return;
    updateItemQuantity(item.productId, next);
  };

  const handleBackToList = () => {
    setIsScannerOpen(false);
    setManualCode('');
    setSelectedSessionId(null);
  };

  const handleConfirmRemoveItem = async (productId) => {
    if (!selectedSessionId || productId == null) return;
    setItemPendingId(productId);
    try {
      await removeItem(selectedSessionId, productId);
      setItems((prev) => prev.filter((i) => i.productId !== productId));
      setScanFeedback({ type: 'success', text: 'Producto quitado de la sesión de conteo.' });
    } catch (err) {
      setScanFeedback({ type: 'error', text: err?.message || 'No se pudo quitar el producto.' });
    } finally {
      setItemPendingId(null);
    }
  };

  const handleOpenCreate = () => {
    setCreateForm({ name: '', scopeCategoryId: '', notes: '' });
    setCreateScopeType(STOCK_COUNT_SCOPE.All);
    setScopeProducts([]);
    setIsProductPickerOpen(false);
    setCreateError(null);
    setIsCreateOpen(true);
  };

  const handleCreateSession = async (event) => {
    event.preventDefault();
    const name = createForm.name.trim();
    if (!name) {
      setCreateError('Ingrese un nombre para la sesión.');
      return;
    }

    if (createScopeType === STOCK_COUNT_SCOPE.Category && !createForm.scopeCategoryId) {
      setCreateError('Seleccione una categoría para el alcance.');
      return;
    }

    if (createScopeType === STOCK_COUNT_SCOPE.Products && scopeProducts.length === 0) {
      setCreateError('Seleccione al menos un producto para el alcance.');
      return;
    }

    if (scopeProducts.length > MAX_SCOPE_PRODUCTS) {
      setCreateError(`La selección no puede exceder ${MAX_SCOPE_PRODUCTS} productos.`);
      return;
    }

    setIsCreating(true);
    setCreateError(null);
    try {
      const payload = buildStockCountCreatePayload({
        name,
        scopeType: createScopeType,
        scopeCategoryId: createForm.scopeCategoryId,
        scopeProducts,
        notes: createForm.notes,
      });
      const created = await createStockCount(payload);
      setIsCreateOpen(false);
      setIsProductPickerOpen(false);
      await loadSessions(statusFilter);
      if (created?.id) setSelectedSessionId(created.id);
    } catch (err) {
      setCreateError(err?.message || 'No se pudo crear la sesión de conteo.');
    } finally {
      setIsCreating(false);
    }
  };

  const handleLoadReview = useCallback(async () => {
    if (!isElevated || !selectedSessionId) return;
    setReviewLoading(true);
    setReviewError(null);
    try {
      setReview(await getReview(selectedSessionId));
    } catch (err) {
      setReviewError(err?.message || 'No se pudo cargar el descuadre de la sesión.');
    } finally {
      setReviewLoading(false);
    }
  }, [isElevated, selectedSessionId]);

  const runSessionAction = async (kind) => {
    if (!selectedSessionId) return;
    setPendingAction(kind);
    setScanFeedback(null);
    try {
      const mutate = kind === 'close' ? closeStockCount : kind === 'apply' ? applyStockCount : cancelStockCount;
      const updated = await mutate(selectedSessionId);
      setDetail((prev) => (prev ? { ...prev, session: updated } : prev));
      setReview(null);
      await loadSessions(statusFilter);
      setReloadToken((token) => token + 1);
    } catch (err) {
      const verb = kind === 'close' ? 'cerrar' : kind === 'apply' ? 'aplicar' : 'cancelar';
      setScanFeedback({ type: 'error', text: err?.message || `No se pudo ${verb} la sesión.` });
    } finally {
      setPendingAction(null);
    }
  };

  const requestClose = () =>
    setConfirmState({
      kind: 'close',
      title: '¿Cerrar el conteo?',
      message:
        'Al cerrar se congela el teórico y el costo de cada ítem para el descuadre. Ya no se podrán escanear ni editar cantidades en esta sesión.',
      confirmText: 'Cerrar conteo',
      variant: 'warning',
    });

  const requestApply = () =>
    setConfirmState({
      kind: 'apply',
      title: '¿Aplicar los ajustes al stock?',
      message:
        'El stock quedará exactamente en las cantidades contadas y se registrará un movimiento de Kardex por cada diferencia. Esta acción es irreversible.',
      confirmText: 'Aplicar ajustes',
      variant: 'warning',
    });

  const requestCancel = () =>
    setConfirmState({
      kind: 'cancel',
      title: '¿Cancelar la sesión?',
      message: 'La sesión quedará descartada y no se aplicará ningún ajuste al stock.',
      confirmText: 'Sí, cancelar',
      variant: 'danger',
    });

  const requestRemoveItem = (item) =>
    setConfirmState({
      kind: 'remove',
      productId: item.productId,
      title: '¿Quitar el producto del conteo?',
      message: `${item.productName} (${item.sku}) se quitará de la sesión. Podrá volver a escanearlo después.`,
      confirmText: 'Quitar',
      variant: 'danger',
    });

  const handleConfirmAction = () => {
    const state = confirmState;
    setConfirmState(null);
    if (!state) return;
    if (state.kind === 'remove') {
      void handleConfirmRemoveItem(state.productId);
      return;
    }
    void runSessionAction(state.kind);
  };

  const sessionsErrorBlock = sessionsError ? (
    <div className="alert alert-danger sc-list-alert" role="alert">
      <span>{sessionsError}</span>
      <button
        type="button"
        className="ent-btn ent-btn-secondary ent-btn-sm"
        onClick={() => loadSessions(statusFilter)}
      >
        Reintentar
      </button>
    </div>
  ) : null;

  useTopbarConfig(() => {
    if (selectedSessionId) {
      return {
        icon: ClipboardList,
        title: 'Conteo Físico',
        subtitle: 'Conteo ciego por escáner: producto y cantidad contada. El descuadre se revisa al cerrar la sesión.',
      };
    }

    return {
      icon: ClipboardList,
      title: 'Conteo Físico',
      subtitle: 'Conteo ciego por escáner: producto y cantidad contada. El descuadre se revisa al cerrar la sesión.',
      actions: (
        <button
          type="button"
          className="ent-btn ent-btn-secondary ent-btn-sm"
          onClick={() => loadSessions(statusFilter)}
          disabled={sessionsLoading}
        >
          <RefreshCw size={15} className={sessionsLoading ? 'spin' : ''} aria-hidden="true" /> Actualizar
        </button>
      ),
    };
  }, [selectedSessionId, sessionsLoading, statusFilter, loadSessions]);

  return (
    <div className="ent-page sc-page">
      {!selectedSessionId ? (
        <>
          {sessionsErrorBlock}

          {isElevated && isCreateOpen && (
            <form className="ent-card sc-create-form" onSubmit={handleCreateSession}>
              <h2 className="sc-section-title">
                <ClipboardList size={18} aria-hidden="true" /> Nueva sesión de conteo
              </h2>

              <div className="sc-create-grid">
                <div className="sc-create-field">
                  <label className="ent-field-label" htmlFor="sc-create-name">
                    Nombre
                  </label>
                  <input
                    id="sc-create-name"
                    type="text"
                    className="ent-input"
                    maxLength={80}
                    value={createForm.name}
                    onChange={(e) => setCreateForm((prev) => ({ ...prev, name: e.target.value }))}
                    placeholder="Ej: Conteo octubre 2026"
                    required
                  />
                </div>

                <div className="sc-create-field">
                  <label className="ent-field-label" htmlFor="sc-create-scope-type">
                    Alcance
                  </label>
                  <select
                    id="sc-create-scope-type"
                    className="ent-select"
                    value={createScopeType}
                    onChange={(e) => setCreateScopeType(Number(e.target.value))}
                  >
                    <option value={STOCK_COUNT_SCOPE.All}>Todo el inventario</option>
                    <option value={STOCK_COUNT_SCOPE.Category}>Por categoría</option>
                    <option value={STOCK_COUNT_SCOPE.Products}>Productos seleccionados</option>
                  </select>
                </div>

                <div className="sc-create-field">
                  <label className="ent-field-label" htmlFor="sc-create-notes">
                    Notas (opcional)
                  </label>
                  <textarea
                    id="sc-create-notes"
                    className="ent-input sc-create-textarea"
                    rows={2}
                    maxLength={300}
                    value={createForm.notes}
                    onChange={(e) => setCreateForm((prev) => ({ ...prev, notes: e.target.value }))}
                  />
                </div>
              </div>

              {createScopeType === STOCK_COUNT_SCOPE.Category && (
                <div className="sc-create-field sc-create-field--category">
                  <label className="ent-field-label" htmlFor="sc-create-scope">
                    Categoría (incluye subcategorías)
                  </label>
                  <select
                    id="sc-create-scope"
                    className="ent-select"
                    value={createForm.scopeCategoryId}
                    onChange={(e) => setCreateForm((prev) => ({ ...prev, scopeCategoryId: e.target.value }))}
                  >
                    <option value="">Seleccione una categoría</option>
                    {categoryOptions.map((option) => (
                      <option key={option.value} value={option.value} title={option.path}>
                        {option.label}
                      </option>
                    ))}
                  </select>
                </div>
              )}

              {createScopeType === STOCK_COUNT_SCOPE.Products && (
                <div className="sc-create-field">
                  <label className="ent-field-label" htmlFor="sc-create-products">
                    Productos seleccionados ({scopeProducts.length} / {MAX_SCOPE_PRODUCTS})
                  </label>
                  <div className="sc-scope-panel">
                    <div className="sc-scope-toolbar">
                      <button
                        id="sc-create-products"
                        type="button"
                        className="ent-btn ent-btn-secondary ent-btn-sm"
                        onClick={() => setIsProductPickerOpen(true)}
                      >
                        <ListChecks size={16} aria-hidden="true" /> Seleccionar productos
                      </button>
                      <span className="sc-scope-hint">
                        Solo los productos elegidos podrán escanearse en esta sesión.
                      </span>
                    </div>
                    {scopeProducts.length > 0 ? (
                      <div className="sc-scope-chips">
                        {scopeProducts.map((product) => (
                          <span key={product.id} className="ent-chip is-accent sc-scope-chip">
                            <span className="sc-scope-chip-name">{product.name}</span>
                            <span className="sc-scope-chip-sku">{product.sku}</span>
                            <button
                              type="button"
                              onClick={() =>
                                setScopeProducts((prev) => prev.filter((item) => item.id !== product.id))
                              }
                              aria-label={`Quitar ${product.name}`}
                            >
                              <X size={12} aria-hidden="true" />
                            </button>
                          </span>
                        ))}
                      </div>
                    ) : (
                      <p className="sc-scope-empty">Seleccione al menos un producto para continuar.</p>
                    )}
                  </div>
                </div>
              )}

              {createError && (
                <div className="sc-feedback sc-feedback--error" role="alert">
                  {createError}
                </div>
              )}

              <div className="sc-create-footer">
                <button
                  type="button"
                  className="ent-btn ent-btn-secondary ent-btn-sm"
                  onClick={() => {
                    setIsCreateOpen(false);
                    setIsProductPickerOpen(false);
                  }}
                  disabled={isCreating}
                >
                  Cancelar
                </button>
                <button type="submit" className="ent-btn ent-btn-primary ent-btn-sm" disabled={isCreating}>
                  {isCreating ? <Loader2 size={16} className="spin" /> : <CheckCircle2 size={16} />} Crear sesión
                </button>
              </div>
            </form>
          )}

          <div className="ent-toolbar-card sc-toolbar">
            <div className="ent-search sc-session-search">
              <Search size={16} className="ent-search-icon" aria-hidden="true" />
              <input
                type="text"
                maxLength={120}
                value={sessionSearch}
                onChange={(e) => setSessionSearch(e.target.value)}
                placeholder="Buscar por nombre..."
                aria-label="Buscar sesión por nombre"
              />
              {sessionSearch && (
                <button
                  type="button"
                  className="ent-search-clear"
                  onClick={() => setSessionSearch('')}
                  title="Limpiar búsqueda"
                  aria-label="Limpiar búsqueda"
                >
                  <X size={15} aria-hidden="true" />
                </button>
              )}
            </div>

            <select
              id="sc-status-filter"
              className="ent-select sc-status-filter"
              value={statusFilter}
              onChange={(e) => setStatusFilter(e.target.value)}
              aria-label="Filtrar sesiones por estado"
            >
              {STATUS_FILTERS.map((option) => (
                <option key={option.value} value={option.value}>
                  {option.label}
                </option>
              ))}
            </select>

            {isElevated && (
              <button type="button" className="ent-btn ent-btn-primary sc-toolbar-new" onClick={handleOpenCreate}>
                <Plus size={16} aria-hidden="true" /> Nueva sesión
              </button>
            )}
          </div>

          <section className="ent-table-card sc-sessions-card">
            <div className="ent-table-header-strip">
              <div>
                <h3>Sesiones de conteo</h3>
              </div>
              <span className="ent-pill sc-count-pill">{formatSessionsCount(visibleSessions.length)}</span>
            </div>

            {sessionsLoading && sessions.length === 0 ? (
              <div className="ent-loading" role="status">
                <Loader2 size={20} className="spin" aria-hidden="true" />
                Cargando sesiones...
              </div>
            ) : sessions.length === 0 && !sessionsError ? (
              <div className="ent-empty">
                <span className="ent-empty-icon" aria-hidden="true">
                  <ClipboardList size={26} />
                </span>
                <p className="ent-empty-title">
                  {statusFilter ? 'No hay sesiones con ese estado' : 'Aún no hay sesiones de conteo'}
                </p>
                <p className="ent-empty-subtitle">
                  {statusFilter
                    ? 'Cambie el filtro de estado o cree una nueva sesión para iniciar el conteo.'
                    : 'Cree una nueva sesión para iniciar el conteo ciego por escáner.'}
                </p>
              </div>
            ) : visibleSessions.length === 0 && !sessionsError ? (
              <div className="ent-empty">
                <span className="ent-empty-icon" aria-hidden="true">
                  <Search size={26} />
                </span>
                <p className="ent-empty-title">Sin coincidencias</p>
                <p className="ent-empty-subtitle">Pruebe con otro nombre o limpie la búsqueda.</p>
                <div className="ent-empty-actions">
                  <button
                    type="button"
                    className="ent-btn ent-btn-secondary ent-btn-sm"
                    onClick={() => setSessionSearch('')}
                  >
                    <X size={14} aria-hidden="true" /> Limpiar búsqueda
                  </button>
                </div>
              </div>
            ) : (
              <div className="ent-table-scroll">
                <table className="ent-table ent-table--caps sc-sessions-table">
                  <thead>
                    <tr>
                      <th>Nombre</th>
                      <th>Alcance</th>
                      <th>Estado</th>
                      <th className="is-right">Ítems</th>
                      <th>Creada</th>
                      <th className="is-right" />
                    </tr>
                  </thead>
                  <tbody>
                    {pagedSessions.map((session) => {
                      const meta = buildStatusMeta(session);
                      const scope = resolveStockCountScopeDisplay(session);
                      return (
                        <tr
                          key={session.id}
                          className="is-clickable"
                          tabIndex={0}
                          onClick={() => setSelectedSessionId(session.id)}
                          onKeyDown={(e) => {
                            if (e.target !== e.currentTarget) return;
                            if (e.key === 'Enter' || e.key === ' ') {
                              e.preventDefault();
                              setSelectedSessionId(session.id);
                            }
                          }}
                        >
                          <td>
                            <span className="ent-cell-main sc-row-name" title={session.name}>
                              {session.name}
                            </span>
                          </td>
                          <td>
                            <span className="sc-scope-cell" title={scope}>
                              {scope}
                            </span>
                          </td>
                          <td>
                            <span className={`ent-pill sc-status-pill sc-status-pill--${meta.tone}`}>
                              {meta.label}
                            </span>
                            {meta.context && <span className="ent-cell-meta sc-status-context">{meta.context}</span>}
                          </td>
                          <td className="ent-cell-num">{Number(session.itemsCount) || 0}</td>
                          <td>
                            <span className="sc-created-date">{formatDate(session.createdAt)}</span>
                            <span className="ent-cell-meta">{formatTime(session.createdAt)}</span>
                          </td>
                          <td className="ent-cell-actions">
                            <button
                              type="button"
                              className="ent-btn ent-btn-secondary ent-btn-sm sc-open-btn"
                              onClick={(e) => {
                                e.stopPropagation();
                                setSelectedSessionId(session.id);
                              }}
                            >
                              Abrir
                            </button>
                          </td>
                        </tr>
                      );
                    })}
                  </tbody>
                </table>
              </div>
            )}

            <EnterprisePagination
              currentPage={sessionPage}
              totalPages={sessionTotalPages}
              totalCount={visibleSessions.length}
              pageSize={PAGE_SIZE}
              onPageChange={setSessionPage}
              loading={sessionsLoading}
              itemLabel="sesiones"
              itemLabelSingular="sesión"
            />
          </section>
        </>
      ) : (
        <>
          <div className="sc-detail-header">
            <div className="sc-detail-head">
              <button
                type="button"
                className="ent-btn ent-btn-secondary ent-btn-sm sc-back-btn"
                onClick={handleBackToList}
              >
                <ArrowLeft size={15} aria-hidden="true" /> Volver a la lista
              </button>
              <div className="sc-detail-title-row">
                <h1 className="sc-title">
                  <ClipboardList size={20} aria-hidden="true" />{' '}
                  {selectedSession?.name || `Sesión #${selectedSessionId}`}
                </h1>
                <span className={`ent-pill sc-status-pill sc-status-pill--${statusMeta.tone}`}>
                  {statusMeta.label}
                </span>
              </div>
              <div className="sc-detail-meta">
                {statusMeta.context && <span className="sc-status-context">{statusMeta.context}</span>}
                <span className="sc-detail-scope">{resolveStockCountScopeDisplay(selectedSession)}</span>
              </div>
            </div>
            <button type="button" className="ent-btn ent-btn-secondary" onClick={refreshDetail} disabled={detailLoading}>
              <RefreshCw size={16} className={detailLoading ? 'spin' : ''} aria-hidden="true" /> Actualizar
            </button>
          </div>

          {sessionsErrorBlock}

          {detailError && (
            <div className="alert alert-danger" role="alert">
              {detailError}
            </div>
          )}

          {scanFeedback && (
            <div
              className={`sc-feedback sc-feedback--${scanFeedback.type}`}
              role={scanFeedback.type === 'scope' ? 'alert' : 'status'}
              aria-live={scanFeedback.type === 'scope' ? 'assertive' : 'polite'}
            >
              {scanFeedback.type === 'scope' && <AlertTriangle size={16} aria-hidden="true" />}
              <span>{scanFeedback.text}</span>
            </div>
          )}

          {detailLoading && !detail ? (
            <div className="ent-card">
              <div className="ent-loading" role="status">
                <Loader2 size={20} className="spin" aria-hidden="true" />
                Cargando detalle...
              </div>
            </div>
          ) : (
            <>
              {selectedSession?.status === 0 && (
                <form className="ent-toolbar-card sc-scan-bar" onSubmit={handleManualSubmit}>
                  <input
                    ref={manualInputRef}
                    type="text"
                    className="ent-input sc-scan-input"
                    placeholder="Escanee o escriba el SKU / código de barras y presione Enter"
                    value={manualCode}
                    onChange={(e) => setManualCode(e.target.value)}
                    aria-label="Código de producto a contar"
                    autoFocus
                  />
                  <button type="submit" className="ent-btn ent-btn-primary sc-scan-add" disabled={!manualCode.trim()}>
                    <Plus size={16} aria-hidden="true" /> Contar
                  </button>
                  <button
                    type="button"
                    className="ent-btn ent-btn-secondary sc-scan-camera"
                    onClick={() => setIsScannerOpen(true)}
                    aria-label="Escanear código de barras con la cámara"
                    title="Escanear código de barras con la cámara"
                  >
                    <ScanLine size={18} aria-hidden="true" />
                  </button>
                </form>
              )}

              <section className="ent-table-card sc-items-card">
                {items.length === 0 ? (
                  <div className="ent-empty">
                    <span className="ent-empty-icon" aria-hidden="true">
                      <ScanLine size={26} />
                    </span>
                    <p className="ent-empty-title">Aún no hay ítems contados</p>
                    <p className="ent-empty-subtitle">Escanee o escriba un código para comenzar el conteo.</p>
                  </div>
                ) : (
                  <div className="ent-table-scroll">
                    <table className="ent-table ent-table--caps sc-items-table">
                      <thead>
                        <tr>
                          <th>SKU</th>
                          <th>Producto</th>
                          <th className="is-right">Contado</th>
                          <th>Actualizado</th>
                          <th className="is-right" />
                        </tr>
                      </thead>
                      <tbody>
                        {pagedItems.map((item) => {
                          const busy = itemPendingId === item.productId;
                          const isOpen = selectedSession?.status === 0;
                          return (
                            <tr key={item.productId}>
                              <td>
                                <span className="sc-item-sku">{item.sku}</span>
                              </td>
                              <td>
                                <span className="ent-cell-main">{item.productName}</span>
                              </td>
                              <td className="is-right">
                                <span className="sc-item-stepper">
                                  <button
                                    type="button"
                                    className="ent-btn ent-btn-icon sc-stepper-btn"
                                    aria-label={`Restar una unidad a ${item.productName}`}
                                    disabled={!isOpen || busy}
                                    onClick={() => handleAdjustItem(item, -1)}
                                  >
                                    <Minus size={14} aria-hidden="true" />
                                  </button>
                                  <CountedQuantityInput
                                    item={item}
                                    disabled={!isOpen || busy}
                                    onCommit={updateItemQuantity}
                                  />
                                  <button
                                    type="button"
                                    className="ent-btn ent-btn-icon sc-stepper-btn"
                                    aria-label={`Sumar una unidad a ${item.productName}`}
                                    disabled={!isOpen || busy}
                                    onClick={() => handleAdjustItem(item, 1)}
                                  >
                                    <Plus size={14} aria-hidden="true" />
                                  </button>
                                </span>
                              </td>
                              <td>
                                <span className="sc-created-date">{formatDate(item.updatedAt)}</span>
                                <span className="ent-cell-meta">{formatTime(item.updatedAt)}</span>
                              </td>
                              <td className="ent-cell-actions">
                                <button
                                  type="button"
                                  className="ent-btn ent-btn-secondary ent-btn-sm sc-danger-btn"
                                  aria-label={`Quitar ${item.productName} del conteo`}
                                  disabled={!isOpen || busy}
                                  onClick={() => requestRemoveItem(item)}
                                >
                                  <Trash2 size={14} aria-hidden="true" /> Quitar
                                </button>
                              </td>
                            </tr>
                          );
                        })}
                      </tbody>
                    </table>
                  </div>
                )}

                {/* Pie estándar del sistema, también visible con 0 ítems. */}
                <EnterprisePagination
                  currentPage={itemsPage}
                  totalPages={itemsTotalPages}
                  totalCount={items.length}
                  pageSize={PAGE_SIZE}
                  onPageChange={setItemsPage}
                  loading={detailLoading}
                  itemLabel="ítems"
                  itemLabelSingular="ítem"
                />
              </section>

              {selectedSession && selectedSession.status !== 0 && (
                <div className="sc-terminal-note">{getStatusMeta(selectedSession.status).hint}</div>
              )}
            </>
          )}

          {/* REVIEW_PANEL_START — único punto de la vista que expone teórico/costo (solo Admin/Manager). */}
          {isElevated && selectedSession && (selectedSession.status === 0 || selectedSession.status === 1) && (
            <section className="ent-table-card sc-review">
              <div className="ent-table-header-strip sc-review-head">
                <div className="sc-review-title">
                  <Eye size={17} aria-hidden="true" />
                  <h3>Descuadre (Admin/Manager)</h3>
                </div>
                <button
                  type="button"
                  className="ent-btn ent-btn-secondary ent-btn-sm"
                  onClick={handleLoadReview}
                  disabled={reviewLoading || pendingAction !== null}
                >
                  {reviewLoading ? (
                    <Loader2 size={15} className="spin" aria-hidden="true" />
                  ) : (
                    <RefreshCw size={15} aria-hidden="true" />
                  )}
                  {review ? 'Actualizar revisión' : 'Revisar descuadre'}
                </button>
              </div>

              <div className="sc-review-body">
                {reviewError && (
                  <div className="sc-feedback sc-feedback--error" role="alert">
                    {reviewError}
                  </div>
                )}

                {review && (
                  <>
                    {review.theoreticalIsPreview && (
                      <div className="sc-preview-note">
                        <AlertTriangle size={15} aria-hidden="true" />
                        <span>Teórico EN VIVO (sesión abierta): los valores pueden cambiar hasta cerrar la sesión.</span>
                      </div>
                    )}

                    <div className="ent-kpi-grid is-4 sc-kpi-grid">
                      <div className="ent-kpi-card is-success">
                        <span className="ent-kpi-label">Sobrantes</span>
                        <span className="ent-kpi-value sc-kpi-value--success">
                          {formatUSD(review.totalSurplusValueUsd)}
                        </span>
                        <span className="ent-kpi-sub">{formatQuantity(review.totalSurplusQuantity)} und</span>
                      </div>
                      <div className="ent-kpi-card is-danger">
                        <span className="ent-kpi-label">Faltantes</span>
                        <span className="ent-kpi-value sc-kpi-value--danger">
                          {formatUSD(review.totalShortageValueUsd)}
                        </span>
                        <span className="ent-kpi-sub">{formatQuantity(review.totalShortageQuantity)} und</span>
                      </div>
                      <div className="ent-kpi-card is-muted">
                        <span className="ent-kpi-label">Neto</span>
                        <span className="ent-kpi-value sc-kpi-value--neutral">{formatUSD(review.netValueUsd)}</span>
                        <span className="ent-kpi-sub">Sobrantes − Faltantes</span>
                      </div>
                      <div className="ent-kpi-card is-warning">
                        <span className="ent-kpi-label">No escaneados</span>
                        <span className="ent-kpi-value sc-kpi-value--warning">{review.unscannedInScopeCount}</span>
                        <span className="ent-kpi-sub">del alcance</span>
                      </div>
                    </div>

                    {review.items.length === 0 ? (
                      <div className="ent-empty sc-review-empty">
                        <span className="ent-empty-icon" aria-hidden="true">
                          <ListChecks size={24} />
                        </span>
                        <p className="ent-empty-title">Sin productos contados</p>
                        <p className="ent-empty-subtitle">Escanee productos para ver el descuadre de la sesión.</p>
                      </div>
                    ) : (
                      <div className="ent-table-scroll sc-table-wrap">
                        <table className="ent-table ent-table--caps sc-review-table">
                          <thead>
                            <tr>
                              <th>SKU</th>
                              <th>Producto</th>
                              <th className="is-right">Contado</th>
                              <th className="is-right">Teórico</th>
                              <th className="is-right">Δ</th>
                              <th className="is-right">Costo</th>
                              <th className="is-right">Valor Δ</th>
                            </tr>
                          </thead>
                          <tbody>
                            {review.items.map((row) => (
                              <tr key={row.productId}>
                                <td>
                                  <span className="sc-item-sku">{row.sku}</span>
                                </td>
                                <td>
                                  <span className="ent-cell-main">{row.productName}</span>
                                </td>
                                <td className="ent-cell-num">{formatQuantity(row.countedQuantity)}</td>
                                <td className="ent-cell-num">
                                  {formatQuantity(row.theoreticalStock)}
                                  {row.theoreticalIsPreview && (
                                    <span className="ent-chip is-accent sc-preview-chip">preview</span>
                                  )}
                                </td>
                                <td className={`ent-cell-num sc-diff-${getDifferenceTone(row.difference)}`}>
                                  {formatSignedQuantity(row.difference)}
                                </td>
                                <td className="ent-cell-num">{formatUSD(row.unitCostUSD)}</td>
                                <td className={`ent-cell-num sc-diff-${getDifferenceTone(row.differenceValueUsd)}`}>
                                  {formatUSD(row.differenceValueUsd)}
                                </td>
                              </tr>
                            ))}
                          </tbody>
                        </table>
                      </div>
                    )}

                    {review.unscannedInScopeCount > 0 && (
                      <div className="sc-warn-note" role="status">
                        <AlertTriangle size={15} aria-hidden="true" />
                        <span>
                          {review.unscannedInScopeCount} producto(s) del alcance sin escanear: no se aplicarán ajustes
                          sobre ellos (conteo rotativo parcial).
                        </span>
                      </div>
                    )}
                  </>
                )}

                <div className="sc-review-actions">
                  {selectedSession.status === 0 && (
                    <button
                      type="button"
                      className="ent-btn ent-btn-primary"
                      onClick={requestClose}
                      disabled={pendingAction !== null}
                    >
                      {pendingAction === 'close' ? (
                        <Loader2 size={16} className="spin" aria-hidden="true" />
                      ) : (
                        <CheckCircle2 size={16} aria-hidden="true" />
                      )}
                      Cerrar conteo
                    </button>
                  )}
                  {selectedSession.status === 1 && (
                    <button
                      type="button"
                      className="ent-btn ent-btn-primary"
                      onClick={requestApply}
                      disabled={pendingAction !== null}
                    >
                      {pendingAction === 'apply' ? (
                        <Loader2 size={16} className="spin" aria-hidden="true" />
                      ) : (
                        <CheckCircle2 size={16} aria-hidden="true" />
                      )}
                      Aplicar ajustes
                    </button>
                  )}
                  {(selectedSession.status === 0 || selectedSession.status === 1) && (
                    <button
                      type="button"
                      className="ent-btn ent-btn-secondary sc-danger-btn"
                      onClick={requestCancel}
                      disabled={pendingAction !== null}
                    >
                      {pendingAction === 'cancel' ? (
                        <Loader2 size={16} className="spin" aria-hidden="true" />
                      ) : (
                        <XCircle size={16} aria-hidden="true" />
                      )}
                      Cancelar sesión
                    </button>
                  )}
                </div>
              </div>
            </section>
          )}
        </>
      )}

      <BarcodeScannerModal
        isOpen={isScannerOpen}
        onClose={() => {
          setIsScannerOpen(false);
          manualInputRef.current?.focus();
        }}
        onCodeScanned={handleScannedCode}
        resolveProduct={resolveScannedProduct}
      />

      <ConfirmModal
        isOpen={Boolean(confirmState)}
        onClose={() => setConfirmState(null)}
        onConfirm={handleConfirmAction}
        title={confirmState?.title || ''}
        message={confirmState?.message || ''}
        confirmText={confirmState?.confirmText || 'Confirmar'}
        variant={confirmState?.variant || 'warning'}
      />

      {isProductPickerOpen && (
        <ProductPickerModal
          categories={categories}
          selectedProducts={scopeProducts}
          onClose={() => setIsProductPickerOpen(false)}
          onConfirm={(products) => {
            setScopeProducts(products);
            setIsProductPickerOpen(false);
          }}
        />
      )}
    </div>
  );
}

/** Input de cantidad contada con commit por blur/Enter (PUT absoluto al backend). */
function CountedQuantityInput({ item, disabled, onCommit }) {
  const [draft, setDraft] = useState(() => formatQuantity(item.countedQuantity));
  const savingRef = useRef(false);

  useEffect(() => {
    setDraft(formatQuantity(item.countedQuantity));
  }, [item.productId, item.countedQuantity]);

  const commit = async () => {
    // Enter y blur pueden dispararse juntos (el input se deshabilita al guardar): un solo PUT.
    if (savingRef.current) return;
    const raw = String(draft).trim().replace(',', '.');
    const parsed = Number(raw);
    if (raw === '' || !Number.isFinite(parsed) || parsed < 0) {
      setDraft(formatQuantity(item.countedQuantity));
      return;
    }
    if (parsed === Number(item.countedQuantity)) return;
    savingRef.current = true;
    try {
      const saved = await onCommit(item.productId, parsed);
      if (!saved) setDraft(formatQuantity(item.countedQuantity));
    } finally {
      savingRef.current = false;
    }
  };

  // The blind StockCountItemDto carries no isFractional flag, so the field accepts the
  // fractional shape (<= 3dp) and the backend SetCountedQuantity integer check remains
  // the authority for non-fractional products; letters/e/+/- never survive here.
  const allowsDecimals = item.isFractional === true || !Number.isInteger(Number(item.countedQuantity));

  return (
    <input
      type="text"
      inputMode={allowsDecimals ? 'decimal' : 'numeric'}
      maxLength={QUANTITY_FRACTIONAL_MAX_LENGTH}
      className="sc-qty-input ent-input"
      value={draft}
      disabled={disabled}
      aria-label={`Cantidad contada de ${item.productName}`}
      onChange={(e) => setDraft(sanitizeQuantityInput(e.target.value, { allowDecimal: true }))}
      onPaste={(e) => {
        e.preventDefault();
        setDraft(sanitizeQuantityInput(e.clipboardData?.getData('text') ?? '', { allowDecimal: true }));
      }}
      onBlur={commit}
      onKeyDown={(e) => {
        if (e.key === 'Enter') {
          e.preventDefault();
          commit();
        }
      }}
    />
  );
}
