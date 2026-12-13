import { createContext, useContext, useState, useEffect, useCallback, useMemo, useRef } from 'react';
import { useExchangeRate } from './ExchangeRateContext';
import { useAuth } from './AuthContext';
import { useExchangeReturn } from './ExchangeReturnContext';
import {
  startSale,
  getSale,
  addItemToSale,
  updateItemQuantity,
  removeItemFromSale,
  updateSaleExchangeRate,
  updateSaleCustomer,
  updatePriceList,
} from '../services/salesApi';
import { getLineAmounts } from '../utils/formatters';
import { bsToUsd } from '../utils/money';
import { hasOrphanedSnapshot, readRecoverySnapshot, saveRecoverySnapshot, clearRecoverySnapshot, isSnapshotOwnedByCashier } from '../utils/saleRecovery';
import { detectOtherTab, startTabPresenceResponder } from '../utils/tabPresence';

const CartStateContext = createContext(null);
const CartActionsContext = createContext(null);

export function resolveSaleResponse(updatedSale, requestId, latestRequestId) {
  if (!updatedSale) return null;
  return requestId === latestRequestId ? updatedSale : null;
}

export function selectEffectiveRate(exchangeRate, appliedRate) {
  return exchangeRate > 0 ? exchangeRate : (appliedRate || 1);
}

const CART_STORAGE_KEYS = ['active_pos_sale_id', 'active_pos_sale_cache', 'active_pos_has_items'];

/**
 * LOTE 22C (S4): solo se limpia el carrito cuando hubo un usuario autenticado y el id cambió
 * (logout o cambio de cajero). Así la restauración inicial del mismo usuario no se descarta.
 * @param {number|string|null|undefined} previousUserId
 * @param {number|string|null|undefined} nextUserId
 * @returns {boolean}
 */
export function shouldClearCartOnSessionChange(previousUserId, nextUserId) {
  if (previousUserId === null || previousUserId === undefined) return false;
  return previousUserId !== (nextUserId ?? null);
}

/**
 * #12: el snapshot de recuperación solo se expone a su cajero dueño (o a cualquiera
 * si es legado sin cashierId). Ocultarlo nunca borra el snapshot almacenado.
 * @param {object|null} snapshot
 * @param {number|string|null|undefined} userId
 * @returns {object|null}
 */
export function resolveVisiblePendingRecovery(snapshot, userId) {
  if (!snapshot || !isSnapshotOwnedByCashier(snapshot, userId)) return null;
  return snapshot;
}

/**
 * Borra el estado persistido del carrito para que el siguiente cajero no vea la venta anterior.
 * @param {Storage|null} [storage]
 */
export function clearPersistedCartState(storage = (typeof sessionStorage !== 'undefined' ? sessionStorage : null)) {
  if (!storage) return;
  for (const key of CART_STORAGE_KEYS) {
    try {
      storage.removeItem(key);
    } catch {
      // Storage puede no estar disponible (modo privado); el estado en memoria ya se limpia.
    }
  }
}

/**
 * LOTE 22C (S4): limpieza exacta que ejecuta el provider en logout/cambio de cajero. Se exporta
 * para poder verificar (sin DOM) que se cubren todas las superficies, incluido `pendingExchange`.
 * @param {object} state - setters del provider, ref de peticiones y limpiadores inyectables.
 */
export function clearCartForSessionChange({
  cartRequestIdRef,
  setCurrentSale = () => {},
  setSelectedItemId = () => {},
  setPendingRecovery = () => {},
  setRecoveryResolved = () => {},
  setRecoveryError = () => {},
  setRecoveryProcessing = () => {},
  setError = () => {},
  setLoading = () => {},
  clearSnapshot = clearRecoverySnapshot,
  storage,
  clearExchange,
} = {}) {
  if (cartRequestIdRef) cartRequestIdRef.current += 1;
  setCurrentSale(null);
  setSelectedItemId(null);
  setPendingRecovery(null);
  setRecoveryResolved(true);
  setRecoveryError(null);
  setRecoveryProcessing(false);
  setError(null);
  setLoading(false);
  clearSnapshot();
  clearPersistedCartState(storage);
  clearExchange?.();
}

/**
 * 8.186-T4 (S2/S3): USD EFECTIVO de la venta activa — inverso del Total Bs.S EFECTIVO que el
 * servidor cobra (monto real transado), cero desfase de display (2dp al mostrar) y 4dp contable.
 * Server-first: 1) `effectiveTotalUSD` derivado por el backend (SaleDto ← TotalBsS+AppliedRate
 * persistidos, ANEXO XII B1); 2) SOLO si el servidor no lo envía, inversa de display Bs.S/tasa a
 * 4dp delegada en `bsToUsd`; 3) canónico `totalUSD` (gates/contratos). NO replica la política de
 * redondeo (S3): el motor Core es la única autoridad; acá se consume/formatea, no se redondea
 * quirúrgicamente.
 * @param {object} sale SaleDto actual (puede traer effectiveTotalUSD)
 * @param {number} totalBsS Total Bs.S efectivo exhibido
 * @param {number} rateToUse Tasa activa (selectEffectiveRate)
 * @param {number} canonicalTotalUSD Total USD canónico (fallback final, nunca se altera)
 * @returns {number} USD efectivo (4dp)
 */
export function resolveEffectiveTotalUSD(sale, totalBsS, rateToUse, canonicalTotalUSD = 0) {
  const serverEffective = Number(sale?.effectiveTotalUSD);
  if (Number.isFinite(serverEffective) && serverEffective > 0) {
    return serverEffective;
  }

  const effectiveBsS = Number(totalBsS);
  const rate = Number(rateToUse);
  if (Number.isFinite(effectiveBsS) && effectiveBsS > 0 && Number.isFinite(rate) && rate > 0) {
    return bsToUsd(effectiveBsS, rate);
  }

  const canonical = Number(canonicalTotalUSD);
  return Number.isFinite(canonical) ? canonical : 0;
}

/**
 * Guarded customer update shared by CartContext and unit tests.
 * Monotonic requestIdRef prevents out-of-order responses from overwriting newer cart state.
 */
export async function updateCustomerWithGuard({
  saleId,
  customerId,
  requestIdRef,
  updateCustomerRequest = updateSaleCustomer,
  setCurrentSale = () => {},
  setLoading = () => {},
  setError = () => {},
}) {
  if (!saleId) return undefined;
  const reqId = ++requestIdRef.current;
  setLoading(true);
  setError(null);
  try {
    const updatedSale = await updateCustomerRequest(saleId, customerId);
    if (reqId !== requestIdRef.current) return null;
    setCurrentSale(updatedSale);
    return updatedSale;
  } catch (err) {
    console.error('[CartContext] Error actualizando cliente:', err);
    if (reqId === requestIdRef.current) {
      setError(err?.message || 'Error al actualizar el cliente de la venta');
    }
    return undefined;
  } finally {
    if (reqId === requestIdRef.current) {
      setLoading(false);
    }
  }
}

export function CartProvider({ children }) {
  const { exchangeRate } = useExchangeRate();
  const { user } = useAuth();
  const exchangeCtx = useExchangeReturn();
  const clearExchange = exchangeCtx?.clearExchange;
  const [currentSale, setCurrentSale] = useState(() => {
    try {
      if (typeof window !== 'undefined') {
        const cached = sessionStorage.getItem('active_pos_sale_cache');
        if (cached) {
          const parsed = JSON.parse(cached);
          if (parsed && parsed.status === 'Pending') {
            return parsed;
          }
        }
      }
    } catch (e) {
      console.warn('[CartContext] Error cargando caché de venta:', e);
    }
    return null;
  });
  const [pendingRecovery, setPendingRecovery] = useState(() => (hasOrphanedSnapshot(Date.now(), user?.id) ? readRecoverySnapshot() : null));
  const [recoveryResolved, setRecoveryResolved] = useState(() => !hasOrphanedSnapshot(Date.now(), user?.id));
  const [selectedItemId, setSelectedItemId] = useState(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState(null);
  const [recoveryError, setRecoveryError] = useState(null);
  const [recoveryProcessing, setRecoveryProcessing] = useState(false);

  const cartRequestIdRef = useRef(0);
  const inFlightCreateRef = useRef(null);
  const currentSaleRef = useRef(currentSale);
  currentSaleRef.current = currentSale;
  const recoveryUnresolvedRef = useRef(Boolean(pendingRecovery));
  recoveryUnresolvedRef.current = Boolean(resolveVisiblePendingRecovery(pendingRecovery, user?.id));
  // S4: id vigente y cajero previo para detectar logout/cambio de usuario también en callbacks
  // async ya en vuelo (un response tardío no debe repoblar el carrito del usuario anterior).
  const userIdRef = useRef(user?.id ?? null);
  userIdRef.current = user?.id ?? null;
  const previousUserIdRef = useRef(user?.id ?? null);

  // LOTE 22C (S4): logout o cambio de cajero limpian de inmediato venta activa, recuperación,
  // selección, caché persistida y `pendingExchange` (que vive en ExchangeReturnContext).
  useEffect(() => {
    const nextUserId = user?.id ?? null;
    const previousUserId = previousUserIdRef.current;
    previousUserIdRef.current = nextUserId;
    if (!shouldClearCartOnSessionChange(previousUserId, nextUserId)) return;

    clearCartForSessionChange({
      cartRequestIdRef,
      setCurrentSale,
      setSelectedItemId,
      setPendingRecovery,
      setRecoveryResolved,
      setRecoveryError,
      setRecoveryProcessing,
      setError,
      setLoading,
      clearExchange,
    });
  }, [user?.id, clearExchange]);

  // #12: al montar sin usuario (o como otro cajero) el snapshot ajeno queda oculto;
  // cuando inicia sesión su dueño, se le vuelve a ofrecer sin haberlo borrado.
  useEffect(() => {
    if (!user?.id || pendingRecovery) return;
    if (hasOrphanedSnapshot(Date.now(), user.id)) {
      setPendingRecovery(readRecoverySnapshot());
      setRecoveryResolved(false);
    }
  }, [user?.id, pendingRecovery]);

  const persistSaleState = useCallback((saleOverride) => {
    if (typeof window === 'undefined') return;
    const sale = saleOverride ?? currentSaleRef.current;

    if (!sale && recoveryUnresolvedRef.current) {
      return;
    }

    if (sale?.status === 'OnHold') {
      sessionStorage.removeItem('active_pos_sale_id');
      sessionStorage.removeItem('active_pos_sale_cache');
      sessionStorage.removeItem('active_pos_has_items');
      return;
    }

    const hasItems = (sale?.items?.length || 0) > 0;
    try {
      if (sale?.id && sale.status === 'Pending') {
        sessionStorage.setItem('active_pos_sale_id', String(sale.id));
        sessionStorage.setItem('active_pos_sale_cache', JSON.stringify(sale));
        sessionStorage.setItem('active_pos_has_items', hasItems ? 'true' : 'false');
      } else if (!sale) {
        sessionStorage.removeItem('active_pos_sale_cache');
        sessionStorage.removeItem('active_pos_has_items');
        sessionStorage.removeItem('active_pos_sale_id');
      }
    } catch (e) {
      console.warn('[CartContext] Error persistiendo la venta activa:', e);
    }

    // #12: persistir la venta de B nunca pisa ni borra el snapshot crasheado de A.
    const storedSnapshot = readRecoverySnapshot();
    const mayTouchSnapshot = !storedSnapshot || isSnapshotOwnedByCashier(storedSnapshot, user?.id);
    if (sale?.id && sale.status === 'Pending' && hasItems) {
      if (mayTouchSnapshot) {
        saveRecoverySnapshot({
          saleId: sale.id,
          cashierId: sale.cashierId ?? user?.id ?? null,
          cashierName: user?.name ?? null,
          customerName: sale.customerName ?? null,
          itemCount: sale.items.length,
          totalUSD: sale.totalUSD ?? 0,
          status: sale.status,
        });
      }
    } else if (mayTouchSnapshot) {
      clearRecoverySnapshot();
    }
  }, [user?.id, user?.name]);

// Sincronizar la venta activa en sessionStorage para persistencia en recargas.
  // 8.5-WEB2: Debounce de 400ms — evita JSON.stringify en cada render intermedio (ráfagas de
  // actualizaciones de tasa/ítems producen una sola escritura persistida).
  useEffect(() => {
    const timer = setTimeout(() => persistSaleState(), 400);
    return () => clearTimeout(timer);
  }, [currentSale, persistSaleState]);

  useEffect(() => {
    if (typeof document === 'undefined') return;
    const handleVisibilityChange = () => {
      if (document.visibilityState === 'hidden') {
        persistSaleState();
      }
    };
    document.addEventListener('visibilitychange', handleVisibilityChange);
    return () => document.removeEventListener('visibilitychange', handleVisibilityChange);
  }, [persistSaleState]);

  useEffect(() => startTabPresenceResponder(), []);

  useEffect(() => {
    if (!pendingRecovery) return undefined;

    let cancelled = false;

    detectOtherTab().then((otherTabOpen) => {
      if (cancelled || !otherTabOpen) return;
      setPendingRecovery(null);
      setRecoveryResolved(true);
    });

    return () => {
      cancelled = true;
    };
  }, [pendingRecovery]);

// Inicializar o crear nueva venta
  const createNewSale = useCallback(async () => {
    // 8.7-M10: sin usuario autenticado NO se crean ventas Pending huérfanas (cashierId null).
    if (!user?.id) {
      setError('Inicie sesión para iniciar una venta.');
      return null;
    }
    if (inFlightCreateRef.current) {
      return inFlightCreateRef.current;
    }
    setLoading(true);
    setError(null);
    const saleUserId = user?.id;
    const promise = (async () => {
      try {
        const sale = await startSale(saleUserId);
        // S4: si el cajero cambió mientras se creaba la venta, no se publica en el carrito nuevo.
        if (userIdRef.current !== saleUserId) return null;
        setCurrentSale(sale);
        setSelectedItemId(null);
        setError(null);
        if (sale?.id) {
          sessionStorage.setItem('active_pos_sale_id', String(sale.id));
          sessionStorage.setItem('active_pos_sale_cache', JSON.stringify(sale));
          sessionStorage.setItem('active_pos_has_items', (sale.items?.length > 0) ? 'true' : 'false');
        }
        return sale;
      } catch (err) {
        console.error('[CartContext] Error al crear nueva venta:', err);
        setError('No se pudo iniciar la sesión de venta. Intente de nuevo.');
      } finally {
        setLoading(false);
        inFlightCreateRef.current = null;
      }
    })();
    inFlightCreateRef.current = promise;
    return promise;
  }, [user?.id]);

  // Cargar venta existente (para editar pedido en espera)
  const loadExistingSale = useCallback(async (saleId) => {
    setLoading(true);
    setError(null);
    try {
      const sale = await getSale(saleId);
      if (sale?.status === 'OnHold') {
        setError('Los pedidos en espera se editan desde Pedidos Guardados.');
        sessionStorage.removeItem('active_pos_sale_id');
        sessionStorage.removeItem('active_pos_sale_cache');
        sessionStorage.removeItem('active_pos_has_items');
        createNewSale();
        return null;
      }
      setCurrentSale(sale);
      setSelectedItemId(null);
      if (sale?.id) {
        sessionStorage.setItem('active_pos_sale_id', String(sale.id));
      }
      return sale;
    } catch (err) {
      console.error('[CartContext] Error cargando venta para edición:', err);
      setError('No se pudo cargar la venta solicitada.');
    } finally {
      setLoading(false);
    }
  }, [createNewSale]);

// Al montar, restaurar venta activa de la sesión o crear una nueva.
  // 8.7-M10: SOLO cuando hay usuario autenticado (user.id). En la pantalla de login no se crean
  // ventas Pending huérfanas sin cajero asignado; al iniciar sesión el efecto se re-ejecuta.
  useEffect(() => {
    if (!user?.id || !recoveryResolved || currentSaleRef.current?.id) return;
    // #12: mientras exista un snapshot recuperable para este cajero no se crea una
    // venta nueva (su persistencia vacía borraría el snapshot antes de resolverlo).
    if (hasOrphanedSnapshot(Date.now(), user.id)) return;

    const restoreOrStartSale = async () => {
      const restoreUserId = user?.id;
      const savedSaleId = sessionStorage.getItem('active_pos_sale_id');
      if (savedSaleId) {
        try {
          const sale = await getSale(Number(savedSaleId));
          // S4: el usuario cambió durante la restauración; no restaurar la venta del anterior.
          if (userIdRef.current !== restoreUserId) return;
          if (sale?.status === 'OnHold') {
            setError('Los pedidos en espera se editan desde Pedidos Guardados.');
            sessionStorage.removeItem('active_pos_sale_id');
            sessionStorage.removeItem('active_pos_sale_cache');
            sessionStorage.removeItem('active_pos_has_items');
            createNewSale();
            return;
          }
          if (sale && sale.status === 'Pending') {
            setCurrentSale(sale);
            return;
          }
        } catch {
          if (userIdRef.current !== restoreUserId) return;
          sessionStorage.removeItem('active_pos_sale_id');
          sessionStorage.removeItem('active_pos_sale_cache');
          sessionStorage.removeItem('active_pos_has_items');
        }
      }
      if (userIdRef.current !== restoreUserId) return;
      createNewSale();
    };

    restoreOrStartSale();
  }, [user?.id, recoveryResolved, createNewSale]);

// Si cambia la tasa global de cambio y hay venta pendiente o en espera, notificar al backend o actualizar
  // 8.5-WEB2: Debounce trailing de 1500ms — cada ráfaga de SignalR (o cambios rápidos de tasa) produce
  // UNA escritura al final, no un write por evento.
  useEffect(() => {
    if (!currentSale?.id || !(exchangeRate > 0) || currentSale.status !== 'Pending') {
      return;
    }

    const timer = setTimeout(() => {
      const reqId = ++cartRequestIdRef.current;
      updateSaleExchangeRate(currentSale.id, exchangeRate)
        .then(updatedSale => {
          const resolved = resolveSaleResponse(updatedSale, reqId, cartRequestIdRef.current);
          if (resolved) setCurrentSale(resolved);
        })
        .catch(err => console.warn('[CartContext] Error actualizando tasa en venta:', err.message));
    }, 1500);

    return () => clearTimeout(timer);
  }, [exchangeRate, currentSale?.id, currentSale?.status]);

  const validateOnHoldRules = useCallback((prospectiveTotalUSD) => {
    if (currentSale?.status !== 'OnHold') return true;
    const totalPaidUSD = currentSale.totalPaidUSD || (currentSale.payments?.reduce((acc, p) => acc + (p.amount || 0), 0)) || 0;
    if (prospectiveTotalUSD < (totalPaidUSD - 0.01)) {
      setError(`No se puede reducir el total del pedido por debajo de lo ya abonado por el cliente ($${totalPaidUSD.toFixed(2)} USD).`);
      return false;
    }
    return true;
  }, [currentSale?.status, currentSale?.totalPaidUSD, currentSale?.payments]);

  // Eliminar ítem
  const removeItem = useCallback(async (itemId) => {
    if (!currentSale?.id) return;

    if (currentSale.status === 'OnHold') {
      const currentItems = currentSale.items || [];
      const prospectiveItems = currentItems.filter(i => i.id !== itemId);
      const prospectiveTotal = prospectiveItems.reduce((acc, i) => acc + i.subtotal, 0);
      if (!validateOnHoldRules(prospectiveTotal)) {
        return;
      }
    }

    const reqId = ++cartRequestIdRef.current;
    setLoading(true);
    setError(null);
    try {
      const rateToUse = selectEffectiveRate(exchangeRate, currentSale.appliedRate);
      const updatedSale = await removeItemFromSale(currentSale.id, itemId, rateToUse);
      if (reqId === cartRequestIdRef.current) {
        setCurrentSale(updatedSale);
        if (selectedItemId === itemId) {
          setSelectedItemId(null);
        }
      }
    } catch (err) {
      console.error('[CartContext] Error eliminando item:', err);
      if (reqId === cartRequestIdRef.current) {
        setError(err.message || 'Error al eliminar producto del carrito');
      }
    } finally {
      if (reqId === cartRequestIdRef.current) {
        setLoading(false);
      }
    }
  }, [currentSale?.id, currentSale?.status, currentSale?.items, currentSale?.appliedRate, exchangeRate, selectedItemId, validateOnHoldRules]);

  // Agregar ítem al carrito
  const addItem = useCallback(async (product, quantity = 1) => {
    let sale = currentSale;
    if (!sale || (sale.status !== 'Pending' && sale.status !== 'OnHold')) {
      sale = await createNewSale();
    }
    if (!sale?.id) return;

    if (sale.status === 'OnHold') {
      const price = product.priceUSD || product.unitPriceUSD || 0;
      const currentTotal = (sale.items || []).reduce((acc, i) => acc + (i.subtotal || 0), 0);
      if (!validateOnHoldRules(currentTotal + (price * quantity))) {
        return;
      }
    }

    const reqId = ++cartRequestIdRef.current;
    setLoading(true);
    setError(null);
    try {
      const rateToUse = selectEffectiveRate(exchangeRate, sale.appliedRate);
      const updatedSale = await addItemToSale(sale.id, product.id, quantity, rateToUse);
      if (reqId === cartRequestIdRef.current) {
        setCurrentSale(updatedSale);
      }
      return updatedSale;
    } catch (err) {
      console.error('[CartContext] Error agregando item:', err);
      if (reqId === cartRequestIdRef.current) {
        setError(err.message || 'Error al agregar producto al carrito');
      }
    } finally {
      if (reqId === cartRequestIdRef.current) {
        setLoading(false);
      }
    }
  }, [currentSale, createNewSale, exchangeRate, validateOnHoldRules]);

  // Cambiar cantidad
  const updateQuantity = useCallback(async (itemId, newQuantity) => {
    if (!currentSale?.id) return;

    if (newQuantity === '' || newQuantity === null || newQuantity === undefined || typeof newQuantity !== 'number' || isNaN(newQuantity)) {
      return;
    }

    // Regla de negocio POS: Reducir cantidad nunca debe eliminar el producto del carrito.
    // Para eliminar un ítem, el usuario debe utilizar explícitamente la acción de eliminar (removeItem).
    if (newQuantity <= 0) {
      return;
    }

    const currentItems = currentSale.items || [];
    const targetItem = currentItems.find(i => i.id === itemId);
    const isFrac = Boolean(targetItem?.isFractional);
    const validatedQty = isFrac ? Math.round(newQuantity * 1000) / 1000 : Math.max(1, Math.trunc(newQuantity));

    if (currentSale.status === 'OnHold') {
      const prospectiveItems = currentItems.map(i => i.id === itemId ? { ...i, quantity: validatedQty, subtotal: validatedQty * i.unitPrice } : i);
      const prospectiveTotal = prospectiveItems.reduce((acc, i) => acc + i.subtotal, 0);
      if (!validateOnHoldRules(prospectiveTotal)) {
        return;
      }
    }

    const reqId = ++cartRequestIdRef.current;
    setLoading(true);
    setError(null);
    try {
      const rateToUse = selectEffectiveRate(exchangeRate, currentSale.appliedRate);
      const updatedSale = await updateItemQuantity(currentSale.id, itemId, validatedQty, rateToUse);
      if (reqId === cartRequestIdRef.current) {
        setCurrentSale(updatedSale);
      }
    } catch (err) {
      console.error('[CartContext] Error modificando cantidad:', err);
      if (reqId === cartRequestIdRef.current) {
        setError(err.message || 'Error al modificar la cantidad');
      }
    } finally {
      if (reqId === cartRequestIdRef.current) {
        setLoading(false);
      }
    }
  }, [currentSale?.id, currentSale?.status, currentSale?.items, currentSale?.appliedRate, exchangeRate, validateOnHoldRules]);

  // Cambiar lista de precios ("Retail" | "Wholesale")
  const changePriceList = useCallback(async (priceListType) => {
    if (!currentSale?.id) return;
    const reqId = ++cartRequestIdRef.current;
    setLoading(true);
    setError(null);
    try {
      const updatedSale = await updatePriceList(currentSale.id, priceListType);
      if (reqId === cartRequestIdRef.current) {
        setCurrentSale(updatedSale);
      }
      return updatedSale;
    } catch (err) {
      console.error('[CartContext] Error cambiando lista de precios:', err);
      const msg = err.message || 'Error al cambiar lista de precios';
      if (reqId === cartRequestIdRef.current) {
        setError(msg);
      }
      throw err;
    } finally {
      if (reqId === cartRequestIdRef.current) {
        setLoading(false);
      }
    }
  }, [currentSale?.id]);

  // Limpiar carrito / Iniciar nueva venta
const resetCart = useCallback(async () => {
    // 8.5-WEB5: retorna si se pudo iniciar la nueva venta; el caller decide anunciar éxito o avisar.
    const sale = await createNewSale();
    return !!sale;
  }, [createNewSale]);

  const recoverPendingSale = useCallback(async () => {
    const snapshot = pendingRecovery;

    // #12: otro cajero no recupera ni borra el snapshot ajeno; solo se oculta.
    if (snapshot && !isSnapshotOwnedByCashier(snapshot, userIdRef.current)) {
      setPendingRecovery(null);
      setRecoveryResolved(true);
      return false;
    }

    if (!snapshot?.saleId) {
      // #12: con pendingRecovery visible en null (snapshot ajeno filtrado para B),
      // recuperar no debe borrar el snapshot almacenado de A; solo se oculta.
      const storedSnapshot = readRecoverySnapshot();
      if (storedSnapshot && !isSnapshotOwnedByCashier(storedSnapshot, userIdRef.current)) {
        setPendingRecovery(null);
        setRecoveryResolved(true);
        return false;
      }
      clearRecoverySnapshot();
      setPendingRecovery(null);
      setRecoveryResolved(true);
      return false;
    }

    setRecoveryProcessing(true);
    setRecoveryError(null);
    const recoveryUserId = userIdRef.current;

    try {
      const sale = await getSale(Number(snapshot.saleId));
      if (userIdRef.current !== recoveryUserId) return false;
      if (sale?.id && sale.status === 'Pending') {
        setCurrentSale(sale);
        setSelectedItemId(null);
        persistSaleState(sale);
        setPendingRecovery(null);
        setRecoveryResolved(true);
        return true;
      }

      clearRecoverySnapshot();
      setPendingRecovery(null);
      setRecoveryResolved(true);
      return false;
    } catch (err) {
      console.warn('[CartContext] No se pudo recuperar la venta pendiente:', err);
      setRecoveryError('No se pudo recuperar la venta pendiente. Verifique la conexión e intente nuevamente.');
      return false;
    } finally {
      setRecoveryProcessing(false);
    }
  }, [pendingRecovery, persistSaleState]);

  const discardPendingRecovery = useCallback(() => {
    // #12: descartar solo aplica al dueño; ante un snapshot ajeno se oculta sin borrarlo.
    // Si el visible es null (filtrado para otro cajero), manda el almacenado: descartar
    // desde B nunca borra el snapshot crasheado de A.
    const storedSnapshot = pendingRecovery ?? readRecoverySnapshot();
    if (storedSnapshot && !isSnapshotOwnedByCashier(storedSnapshot, userIdRef.current)) {
      setPendingRecovery(null);
      setRecoveryResolved(true);
      setRecoveryError(null);
      return;
    }
    clearRecoverySnapshot();
    setPendingRecovery(null);
    setRecoveryResolved(true);
    setRecoveryError(null);
  }, [pendingRecovery]);

  const flushSaleState = useCallback(() => persistSaleState(), [persistSaleState]);

  // Actualizar cliente de la venta
  const updateCustomer = useCallback(
    (customerId) =>
      updateCustomerWithGuard({
        saleId: currentSale?.id,
        customerId,
        requestIdRef: cartRequestIdRef,
        setCurrentSale,
        setLoading,
        setError,
      }),
    [currentSale?.id]
  );

const items = useMemo(() => currentSale?.items || [], [currentSale?.items]);
  const subtotalUSD = useMemo(
    () => currentSale?.subtotal ?? items.reduce((acc, item) => acc + (item.subtotal || 0), 0),
    [currentSale?.subtotal, items]
  );
  const totalUSD = currentSale?.totalUSD ?? subtotalUSD;
  const rateToUse = selectEffectiveRate(exchangeRate, currentSale?.appliedRate);

  const { subtotalBsS, totalBsS } = useMemo(() => {
    const calculated = items.reduce((acc, item) => acc + getLineAmounts(item, rateToUse).subtotalBsS, 0);
    return {
      subtotalBsS: (currentSale?.subtotalBsS > 0) ? currentSale.subtotalBsS : calculated,
      totalBsS: (currentSale?.totalBsS > 0) ? currentSale.totalBsS : calculated,
    };
  }, [items, rateToUse, currentSale?.subtotalBsS, currentSale?.totalBsS]);

  // 8.186-T4 (S2/S3): Gran Total $ efectivo del carrito, server-first (ver resolver). El
  // `totalUSD` canónico queda intacto para gates/contratos internos.
  const effectiveTotalUSD = resolveEffectiveTotalUSD(currentSale, totalBsS, rateToUse, totalUSD);

  const stateValue = useMemo(() => ({
    currentSale,
    pendingRecovery: resolveVisiblePendingRecovery(pendingRecovery, user?.id),
    recoveryError,
    recoveryProcessing,
    items,
    selectedItemId,
    setSelectedItemId,
    loading,
    error,
    setError,
    subtotalUSD,
    totalUSD,
    subtotalBsS,
    totalBsS,
    effectiveTotalUSD,
  }), [currentSale, pendingRecovery, user?.id, recoveryError, recoveryProcessing, items, selectedItemId, loading, error, subtotalUSD, totalUSD, subtotalBsS, totalBsS, effectiveTotalUSD]);

  const applySaleUpdate = useCallback((updatedSale) => {
    if (!updatedSale?.id) return;
    setCurrentSale(updatedSale);
    setError(null);
    persistSaleState(updatedSale);
  }, [persistSaleState]);

  const actionsValue = useMemo(() => ({
    addItem,
    applySaleUpdate,
    updateQuantity,
    removeItem,
    resetCart,
    createNewSale,
    loadExistingSale,
    updateCustomer,
    changePriceList,
    recoverPendingSale,
    discardPendingRecovery,
    flushSaleState,
  }), [addItem, applySaleUpdate, updateQuantity, removeItem, resetCart, createNewSale, loadExistingSale, updateCustomer, changePriceList, recoverPendingSale, discardPendingRecovery, flushSaleState]);

  return (
    <CartStateContext.Provider value={stateValue}>
      <CartActionsContext.Provider value={actionsValue}>
        {children}
      </CartActionsContext.Provider>
    </CartStateContext.Provider>
  );
}

export function useCartState() {
  const context = useContext(CartStateContext);
  if (!context) {
    throw new Error('useCartState debe ser usado dentro de un CartProvider');
  }
  return context;
}

export function useCartActions() {
  const context = useContext(CartActionsContext);
  if (!context) {
    throw new Error('useCartActions debe ser usado dentro de un CartProvider');
  }
  return context;
}

export function useCart() {
  const state = useCartState();
  const actions = useCartActions();
  return { ...state, ...actions };
}
