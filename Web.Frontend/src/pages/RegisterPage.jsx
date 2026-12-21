import { useState, useEffect, useCallback, useMemo, useRef } from 'react';
import { api } from '../services/api';
import { 
  Landmark, 
  ArrowUpRight, 
  ArrowDownLeft, 
  FastForward, 
  Loader2, 
  RefreshCw, 
  ShieldAlert, 
  TrendingUp,
  TrendingDown,
  Clock,
  CheckCircle,
  Lock,
  AlertCircle,
  HandCoins
} from 'lucide-react';
import { useExchangeRate } from '../context/ExchangeRateContext';
import { useAuth } from '../context/AuthContext';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { useTopbarConfig } from '../context/TopbarContext';
import { displayCurrencyCode } from '../utils/monetaryProfile';
import { formatDate } from '../utils/formatters';
import './RegisterPage.css';

import CashInModal from '../components/register/CashInModal';
import CashOutModal from '../components/register/CashOutModal';
import CashAdvanceModal from '../components/register/CashAdvanceModal';
import PettyCashPanel from '../components/register/PettyCashPanel';
import PettyCashExpenseModal from '../components/register/PettyCashExpenseModal';
import PettyCashCancelModal from '../components/register/PettyCashCancelModal';
import CashDrawerOpenModal from '../components/register/CashDrawerOpenModal';
import { getPettyCashExpenses, getPettyCashPhysicalBalances } from '../services/pettyCashApi';
import { getPhysicalMethodBalances } from '../services/cashDrawerApi';
import {
  canUsePettyCash,
  resolveLocalCurrencyProfile,
  buildCashDrawerSessionSummary,
  summarizePettyCashExpenses,
} from '../components/register/registerFormLogic';
import EnterprisePagination from '../components/ui/enterprise/EnterprisePagination';
import RoleGuard from '../navigation/RoleGuard';
import { normalizeRole } from '../navigation/roleViews';
import { CashTransactionSource, getSourceLabel, matchesSourceFilter } from '../constants/cashTransactionSource';
import { SHIFT_LOCK_MESSAGES, useShiftOperationalLocks } from '../hooks/useShiftOperationalLocks';
import ShiftLockBanners from '../components/shared/ShiftLockBanners';
import { createCoalescedTrigger } from '../utils/signalrDebounce';

export function navigateToDailyClosure() {
  if (typeof window !== 'undefined' && window.location) {
    window.location.hash = 'closing';
  }
}

export default function RegisterPage({ initialOperationalLocks = null }) {
  return (
    <RoleGuard view="register" message="No tienes permisos para ver el registro de caja.">
      <RegisterPageContent initialOperationalLocks={initialOperationalLocks} />
    </RoleGuard>
  );
}

function RegisterPageContent({ initialOperationalLocks = null }) {
  const { exchangeRate } = useExchangeRate();
  const { user } = useAuth();
  const {
    profile,
    primaryCurrencyCode,
    formatPrimary,
    formatSecondary,
  } = useMonetaryProfile();
  const { isDual, label: localCurrencyLabel } = resolveLocalCurrencyProfile(profile);
  const primaryCurrencyLabel = displayCurrencyCode(primaryCurrencyCode);

  const role = normalizeRole(user?.role);
  const isAdmin = role === 'Admin';
  // Model A (S1/S3): balances, cash cards, movements and the petty-cash list are
  // Admin-only. Everything closes through the unified blind Daily Closure view
  // (RegisterClosePage); Caja no longer opens a monetary drawer-close modal.
  const showPettyCash = canUsePettyCash(role);
  const canViewTheoreticalBalance = role === 'Admin';
  const {
    locks: operationalLocks,
    refresh: refreshOperationalLocks,
  } = useShiftOperationalLocks({ initialLocks: initialOperationalLocks });
  const isCashOperationsLocked = operationalLocks.isCashOperationsLocked === true;
  const cashLockMessage = SHIFT_LOCK_MESSAGES.cashLocked;

  const [session, setSession] = useState(null);
  const [physicalMethodBalances, setPhysicalMethodBalances] = useState([]);
  const [historyTransactions, setHistoryTransactions] = useState([]);
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState(null);

  // Discrete filter states for movements
  const [typeFilter, setTypeFilter] = useState('all'); // 'all', 'income', 'expense'
  const [sourceFilter, setSourceFilter] = useState('all');

  // Pagination state for movements table
  const [currentPage, setCurrentPage] = useState(1);
  const ITEMS_PER_PAGE = 25;
  const HISTORY_FETCH_LIMIT = 300;

  // Reset pagination to page 1 whenever filters change
  useEffect(() => {
    setCurrentPage(1);
  }, [typeFilter, sourceFilter]);

  // Modal open states
  const [isCashInOpen, setIsCashInOpen] = useState(false);
  const [isCashOutOpen, setIsCashOutOpen] = useState(false);
  const [isCashAdvanceOpen, setIsCashAdvanceOpen] = useState(false);

  // Caja chica del turno (T5): listado, saldos físicos y modales de registro/anulación.
  const [pettyCashExpenses, setPettyCashExpenses] = useState([]);
  const [pettyCashBalances, setPettyCashBalances] = useState(null);
  const [pettyCashLoading, setPettyCashLoading] = useState(false);
  const [isPettyCashPanelOpen, setIsPettyCashPanelOpen] = useState(false);
  const [isPettyCashExpenseOpen, setIsPettyCashExpenseOpen] = useState(false);
  const [cancelTargetExpense, setCancelTargetExpense] = useState(null);
  const [isOpenCashDrawerOpen, setIsOpenCashDrawerOpen] = useState(false);
  const historyDirtyRef = useRef(false);
  const pettyCashSummary = summarizePettyCashExpenses(pettyCashExpenses);

  // Live SignalR lock arrivals must immediately close any in-flight cash operation modal.
  useEffect(() => {
    if (!isCashOperationsLocked) return;
    setIsCashInOpen(false);
    setIsCashOutOpen(false);
    setIsCashAdvanceOpen(false);
    setIsPettyCashExpenseOpen(false);
    setCancelTargetExpense(null);
  }, [isCashOperationsLocked]);

  // Si la sesión o el permiso desaparecen, no dejar la subsección activa sin contenido.
  useEffect(() => {
    if (!canViewTheoreticalBalance || !session?.id) {
      setIsPettyCashPanelOpen(false);
    }
  }, [canViewTheoreticalBalance, session?.id]);

  // Los gastos del turno se recargan junto con la sesión (el registro/anulación se reflejan de
  // inmediato). Los saldos físicos por gaveta solo se piden a supervisión: el Cashier conserva el
  // arqueo ciego y el servidor sigue validando la liquidez al registrar.
  const loadPettyCash = useCallback(async (sessionId) => {
    // Model A (S1): the petty-cash list and physical balances are Admin-only;
    // non-Admin users never call those endpoints (zero avoidable 403s).
    if (!sessionId || !canViewTheoreticalBalance) {
      setPettyCashExpenses([]);
      setPettyCashBalances(null);
      return;
    }

    setPettyCashLoading(true);
    try {
      const rows = await getPettyCashExpenses(sessionId);
      setPettyCashExpenses(Array.isArray(rows) ? rows : []);

      try {
        setPettyCashBalances(await getPettyCashPhysicalBalances(sessionId));
      } catch (balancesErr) {
        console.warn('[RegisterPage] No se pudieron cargar los saldos físicos de caja:', balancesErr);
        setPettyCashBalances(null);
      }
    } catch (err) {
      console.warn('[RegisterPage] No se pudieron cargar los gastos de caja chica:', err);
      setPettyCashExpenses([]);
      setPettyCashBalances(null);
    } finally {
      setPettyCashLoading(false);
    }
  }, [canViewTheoreticalBalance]);

  // Saldos de caja nunca sobreviven a un cambio de usuario/sesión ni a una carga fallida.
  const clearCashBalances = useCallback(() => {
    setSession(null);
    setPhysicalMethodBalances([]);
    setPettyCashBalances(null);
  }, []);

  useEffect(() => clearCashBalances, [user?.id, clearCashBalances]);

  const loadSession = useCallback(async ({ includeHistory = true } = {}) => {
    setLoading(true);
    setLoadError(null);
    try {
      const shouldFetchHistory = canViewTheoreticalBalance && includeHistory;
      const historyPromise = shouldFetchHistory
        ? api.get(`/api/cashdrawer/history?limit=${HISTORY_FETCH_LIMIT}`).catch((err) => {
          console.warn('[RegisterPage] No se pudo cargar historial de caja:', err);
          return [];
        })
        : Promise.resolve(includeHistory ? [] : null);
      const [sessionData, historyData] = await Promise.all([
        api.get('/api/cashdrawer/active-session'),
        historyPromise,
      ]);
      setSession(sessionData);
      if (historyData !== null) {
        historyDirtyRef.current = false;
        setHistoryTransactions(historyData || []);
      }

      let balances = Array.isArray(sessionData?.physicalMethodBalances)
        ? sessionData.physicalMethodBalances
        : null;
      if (!balances && sessionData?.id && canViewTheoreticalBalance) {
        try {
          balances = await getPhysicalMethodBalances(sessionData.id);
        } catch (balancesErr) {
          console.warn('[RegisterPage] No se pudieron cargar los saldos por método físico:', balancesErr);
          balances = [];
        }
      }
      setPhysicalMethodBalances(balances || []);

      await loadPettyCash(sessionData?.id);
    } catch (err) {
      console.error('[RegisterPage] Error al obtener sesión de caja:', err);
      clearCashBalances();
      const status = err?.status;
      const message = status === 404 || status === 204
        ? 'No hay una sesión de caja activa.'
        : status >= 500
          ? 'El servidor no está disponible. Intente nuevamente en unos segundos.'
          : (err?.message || 'Error al obtener la información de la sesión de caja');
      setLoadError(message);
    } finally {
      setLoading(false);
    }
  }, [loadPettyCash, canViewTheoreticalBalance, clearCashBalances]);

  useEffect(() => {
    loadSession();
  }, [loadSession]);

  const refreshCashData = useCallback(() => {
    loadSession();
    refreshOperationalLocks();
  }, [loadSession, refreshOperationalLocks]);

  useTopbarConfig(() => ({
    icon: Landmark,
    title: 'Caja Registradora',
    subtitle: 'Movimientos físicos del turno, ingresos, retiros, adelantos y caja chica.',
    tabs: canViewTheoreticalBalance && session ? (
      <span className="ent-tabs" role="tablist" aria-label="Secciones de caja">
        <button
          type="button"
          role="tab"
          aria-selected={!isPettyCashPanelOpen}
          className={`ent-tab${!isPettyCashPanelOpen ? ' is-active' : ''}`}
          onClick={() => {
            setIsPettyCashPanelOpen(false);
            if (historyDirtyRef.current) {
              loadSession({ includeHistory: true });
            }
          }}
        >
          Movimientos de caja
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={isPettyCashPanelOpen}
          className={`ent-tab${isPettyCashPanelOpen ? ' is-active' : ''}`}
          onClick={() => {
            setIsPettyCashPanelOpen(true);
            loadPettyCash(session.id);
          }}
        >
          Caja chica <span className="ent-tab-count">{pettyCashSummary.activeCount}</span>
        </button>
      </span>
    ) : null,
    actions: (
      <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={refreshCashData} disabled={loading}>
        <RefreshCw size={15} className={loading ? 'spin' : ''} aria-hidden="true" /> Actualizar
      </button>
    ),
  }), [canViewTheoreticalBalance, session, isPettyCashPanelOpen, pettyCashSummary.activeCount, loadPettyCash, refreshCashData, loading]);

  // 8.212-WU5: the server publishes CashDrawerChanged after a committed drawer operation.
  // Coalesce rapid bursts and skip automatic history?limit=300 reloads on SignalR ticks.
  useEffect(() => {
    const trigger = createCoalescedTrigger(() => {
      loadSession({ includeHistory: false });
    });
    const handleCashDrawerChanged = () => {
      historyDirtyRef.current = true;
      trigger.schedule();
    };
    window.addEventListener('onCashDrawerChanged', handleCashDrawerChanged);
    return () => {
      window.removeEventListener('onCashDrawerChanged', handleCashDrawerChanged);
      trigger.cancel();
    };
  }, [loadSession]);

  // Derived state calculations
  const transactions = useMemo(() => session?.transactions || [], [session]);

  // Resumen por moneda: el backend es la fuente de verdad. El helper cliente queda solo como
  // fallback para respuestas legacy que aún no traen currencySummaries.
  const sessionCurrencySummary = useMemo(() => {
    const backendRows = Array.isArray(session?.currencySummaries)
      ? session.currencySummaries
      : null;

    if (backendRows && backendRows.length > 0) {
      return backendRows.map((row) => ({
        code: row.currencyCode,
        label: displayCurrencyCode(row.currencyCode),
        symbol: row.currencySymbol || displayCurrencyCode(row.currencyCode),
        opening: Number(row.openingBalance) || 0,
        income: Number(row.totalPhysicalInflows) || 0,
        expense: Number(row.totalPhysicalOutflows) || 0,
        expected: Number(row.expectedCashBalance) || 0,
        isLocal: row.isLocal === true,
      }));
    }

    return buildCashDrawerSessionSummary(profile, session, transactions);
  }, [profile, session, transactions]);

  // El efectivo local disponible para retiros/adelantos/cierre sale de la fila local,
  // no de una suma global que mezcle montos USD convertidos.
  const localCurrencySummary = sessionCurrencySummary.find((currency) => currency.isLocal);
  const expectedCashBsS = localCurrencySummary?.expected ?? 0;

  // Single operates a single drawer: the USD row is a Dual-only presentation concept.
  const visibleCurrencySummary = isDual
    ? sessionCurrencySummary
    : sessionCurrencySummary.filter((currency) => currency.isLocal);

  // Last 7 received incomes (sorted most recent first)
  const recentIncomes = useMemo(() => [...transactions]
    .filter(t => t.type === 0 && t.source !== CashTransactionSource.Opening && t.isPhysicalCash)
    .sort((a, b) => new Date(b.transactionTimeLocal || b.transactionTime) - new Date(a.transactionTimeLocal || a.transactionTime))
    .slice(0, 7), [transactions]);

  // Historial completo de movimientos físicos (sesión activa + sesiones anteriores):
  // se conserva tras el cierre de caja para mantener la trazabilidad de auditoría.
  // La tabla de movimientos usa este historial; las tarjetas de resumen (INGRESOS/EGRESOS/ESPERADO)
  // siguen calculándose únicamente con la sesión activa, que inicia con acumuladores limpios.
  const orderedTransactions = useMemo(() => [...historyTransactions]
    .filter(t => t.isPhysicalCash)
    .sort((a, b) => new Date(b.transactionTimeLocal || b.transactionTime) - new Date(a.transactionTimeLocal || a.transactionTime)), [historyTransactions]);

  // Discrete filtered movements
  const filteredTransactions = useMemo(() => orderedTransactions.filter((tx) => {
    if (typeFilter === 'income' && tx.type !== 0) return false;
    if (typeFilter === 'expense' && tx.type !== 1) return false;

    if (!matchesSourceFilter(sourceFilter, tx.source)) return false;

    return true;
  }), [orderedTransactions, typeFilter, sourceFilter]);

  // Pagination derived calculations
  const totalPages = Math.ceil(filteredTransactions.length / ITEMS_PER_PAGE) || 1;
  const startIndex = (currentPage - 1) * ITEMS_PER_PAGE;
  const paginatedTransactions = useMemo(() => filteredTransactions.slice(startIndex, startIndex + ITEMS_PER_PAGE), [filteredTransactions, startIndex]);

  // Tras recargar el historial la página actual puede quedar fuera de rango: se ancla al último.
  useEffect(() => {
    if (currentPage > totalPages) setCurrentPage(totalPages);
  }, [currentPage, totalPages]);

  function formatTime(timeStr) {
    if (!timeStr) return '-';
    try {
      const d = new Date(timeStr);
      return d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
    } catch {
      return timeStr;
    }
  }

  return (
    <div className="register-page container-fluid p-4 reg-page-container">
      
      {/* Shell: the page keeps only the session pill; title, tabs and refresh live in the Topbar. */}
      <div className="register-header-container mb-4">
        <div className="register-session-meta flex-align-center gap-2 flex-wrap">
          {session ? (
            <span className="reg-session-pill">
              <span className="reg-session-dot" aria-hidden="true">•</span>
              {' '}Sesión activa #{session.id}
            </span>
          ) : (
            <span className="reg-session-pill is-empty">
              <span className="reg-session-dot" aria-hidden="true">•</span>
              {' '}Sin sesión abierta
            </span>
          )}
        </div>

        <div className="register-actions-grid">
          {!session && (
            <button
              type="button"
              className="btn btn-primary flex-align-center justify-content-center gap-2 register-action-btn"
              onClick={() => setIsOpenCashDrawerOpen(true)}
              disabled={loading || !(Number(exchangeRate) > 0)}
              title={`Declarar el fondo inicial en ${localCurrencyLabel}${isDual ? ` y ${primaryCurrencyLabel}` : ''} y abrir la sesión`}
            >
              <Landmark size={18} /> Abrir caja
            </button>
          )}

          <button
            type="button"
            className={`btn ${isAdmin ? 'reg-btn-income' : 'btn-outline text-muted'} flex-align-center justify-content-center gap-2 register-action-btn`}
            onClick={() => (isAdmin && !isCashOperationsLocked ? setIsCashInOpen(true) : null)}
            disabled={!session || !isAdmin || isCashOperationsLocked}
            title={isCashOperationsLocked
              ? cashLockMessage
              : (isAdmin ? 'Ingresar dinero a caja' : 'Solo usuarios Administradores')}
          >
            <ArrowDownLeft size={18} /> Ingreso de caja {!isAdmin && <span className="text-xs font-normal opacity-75">(Admin)</span>}
          </button>

          <button
            type="button"
            className={`btn ${isAdmin ? 'reg-btn-outcome' : 'btn-outline text-muted'} flex-align-center justify-content-center gap-2 register-action-btn`}
            onClick={() => (isAdmin && !isCashOperationsLocked ? setIsCashOutOpen(true) : null)}
            disabled={!session || !isAdmin || isCashOperationsLocked}
            title={isCashOperationsLocked
              ? cashLockMessage
              : (isAdmin ? 'Retirar dinero de caja' : 'Solo usuarios Administradores')}
          >
            <ArrowUpRight size={18} /> Retiro de caja {!isAdmin && <span className="text-xs font-normal opacity-75">(Admin)</span>}
          </button>

          <button
            type="button"
            className="btn reg-btn-advance flex-align-center justify-content-center gap-2 register-action-btn"
            onClick={() => (isCashOperationsLocked ? null : setIsCashAdvanceOpen(true))}
            disabled={!session || isCashOperationsLocked}
            title={isCashOperationsLocked ? cashLockMessage : 'Adelanto de efectivo'}
          >
            <FastForward size={18} /> Adelanto de efectivo
          </button>

          {showPettyCash && !isAdmin && (
            <button
              type="button"
              className="btn btn-outline flex-align-center justify-content-center gap-2 register-action-btn"
              onClick={() => (isCashOperationsLocked ? null : setIsPettyCashExpenseOpen(true))}
              disabled={!session || isCashOperationsLocked}
              title={isCashOperationsLocked ? cashLockMessage : 'Registrar gasto de caja chica'}
              data-testid="register-petty-cash-action"
            >
              <HandCoins size={18} /> Caja chica
            </button>
          )}

          <button
            type="button"
            className="btn btn-outline flex-align-center justify-content-center gap-2 register-action-btn"
            onClick={navigateToDailyClosure}
            disabled={!session}
            title="Cerrar turno / Cerrar ventas — Ir a Cierre ciego de caja"
            data-testid="register-close-shift-action"
          >
            <Lock size={18} /> Ir a Cierre
          </button>
        </div>
      </div>

      <ShiftLockBanners locks={operationalLocks} testIdPrefix="register" />

      {/* ── Requisito 2: Aviso de Acceso Limitado (Alineado al Inicio Superior con la Primera Línea del Texto) ── */}
      {!isAdmin && (
        <div 
          className="alert alert-warning mb-4 text-sm p-3 border-warning bg-warning-light d-flex align-start reg-alert-gap"
        >
          <ShieldAlert size={18} className="color-warning flex-shrink-0 reg-alert-icon" />
          <span>Acceso limitado: Los botones <strong>Ingreso de caja</strong> y <strong>Retiro de caja</strong> están restringidos a usuarios con rol <strong>Administrador</strong>.</span>
        </div>
      )}

      {loadError && (
        <div className="alert alert-danger mb-4 flex-align-center gap-2" role="alert">
          <AlertCircle size={18} className="flex-shrink-0" />
          <span>{loadError}</span>
        </div>
      )}

      {loading && !session ? (
        <div className="p-5 text-center text-muted card shadow-sm">
          <Loader2 className="animate-spin mb-2 inline-block" size={32} />
          <div>Cargando datos de caja registradora...</div>
        </div>
      ) : (
        <>
          {/* ── T5 (Paso 13 / 8.188): panel de caja chica del turno (paridad WPF) ── */}
          {canViewTheoreticalBalance && isPettyCashPanelOpen && (
            <PettyCashPanel
              expenses={pettyCashExpenses}
              balances={pettyCashBalances}
              canViewBalances={canViewTheoreticalBalance}
              loading={pettyCashLoading}
              actionsDisabled={isCashOperationsLocked}
              disabledReason={cashLockMessage}
              onRegister={() => (isCashOperationsLocked ? null : setIsPettyCashExpenseOpen(true))}
              onCancelExpense={(expense) => (isCashOperationsLocked ? null : setCancelTargetExpense(expense))}
              dedicated
            />
          )}

          {canViewTheoreticalBalance && !isPettyCashPanelOpen && (
            <>
          {/* Resumen por moneda: una fila de 3 tarjetas por cada moneda activa. */}
          <div className="card shadow-sm p-4 bg-surface mb-4 reg-fullwidth">
            <div className="flex-between flex-align-center mb-3">
              <h3 className="card-title text-base font-bold flex-align-center gap-2 m-0">
                <Landmark size={20} className="color-primary" />
                RESUMEN POR MONEDA
              </h3>
              <span className="text-xs text-muted">Sesión actual</span>
            </div>

            <div className="reg-currency-summary-rows">
              {visibleCurrencySummary.map((currency) => {
                const formatAmount = currency.isLocal ? formatSecondary : formatPrimary;

                return (
                  <div key={currency.code} className="reg-currency-summary-row">
                    <div className="reg-currency-summary-row-header">
                      <span className="font-bold text-sm">{currency.label}</span>
                      {currency.isLocal && (
                        <span className="reg-currency-local-badge">MONEDA LOCAL</span>
                      )}
                    </div>

                    <div className="grid w-full gap-4 reg-currency-summary-cards">
                      <div className="reg-summary-card is-expected">
                        <div className="reg-summary-card-body">
                          <span className="reg-summary-card-label">
                            EFECTIVO ESPERADO EN CAJA ({currency.label})
                          </span>
                          <span className="reg-summary-card-value font-bold tabular-nums">
                            {formatAmount(currency.expected)}
                          </span>
                          <span className="reg-summary-card-hint">
                            Fondo inicial: {formatAmount(currency.opening)}
                          </span>
                        </div>
                        <Landmark size={22} className="reg-summary-card-icon" aria-hidden="true" />
                      </div>

                      <div className="reg-summary-card is-income">
                        <div className="reg-summary-card-body">
                          <span className="reg-summary-card-label">
                            <TrendingUp size={14} className="reg-summary-card-icon" aria-hidden="true" />
                            TOTAL INGRESOS ({currency.label})
                          </span>
                          <span className="reg-summary-card-value font-bold tabular-nums">
                            {formatAmount(currency.income)}
                          </span>
                          <span className="reg-summary-card-hint">Acumulado en sesión</span>
                        </div>
                      </div>

                      <div className="reg-summary-card is-expense">
                        <div className="reg-summary-card-body">
                          <span className="reg-summary-card-label">
                            <TrendingDown size={14} className="reg-summary-card-icon" aria-hidden="true" />
                            TOTAL EGRESOS ({currency.label})
                          </span>
                          <span className="reg-summary-card-value font-bold tabular-nums">
                            {formatAmount(currency.expense)}
                          </span>
                          <span className="reg-summary-card-hint">Retiros y salidas</span>
                        </div>
                      </div>
                    </div>
                  </div>
                );
              })}
            </div>
          </div>

          <div className="grid grid-1 gap-4">

            {/* CARRUSEL DE ÚLTIMOS INGRESOS */}
            <div className="card shadow-sm p-4 bg-surface mb-4 w-100 max-w-100 overflow-hidden reg-fullwidth">
              <div className="flex-between flex-align-center mb-4">
                <h3 className="card-title text-base font-bold flex-align-center gap-2 m-0 color-success">
                  <CheckCircle size={20} className="color-success" /> ÚLTIMOS INGRESOS RECIBIDOS
                </h3>
                <span className={`ent-pill${recentIncomes.length > 0 ? ' is-success' : ''}`}>
                  {recentIncomes.length} de máx. 7
                </span>
              </div>

              {recentIncomes.length === 0 ? (
                <div className="p-4 text-center text-muted border border-dashed rounded">
                  No hay ingresos registrados en esta sesión.
                </div>
              ) : (
                <div
                  className="recent-incomes-scroll-container flex gap-3.5 py-1 custom-scrollbar w-100 reg-income-scroll"
                >
                  {recentIncomes.map((tx, idx) => {
                    const invoiceTitle = tx.invoiceNumber
                      ? `Factura N° ${tx.invoiceNumber}`
                      : (tx.description || getSourceLabel(tx.source));

                    const amountUsd = tx.amountUsd ?? (tx.exchangeRate > 0 ? tx.amountLocal / tx.exchangeRate : 0);

                    return (
                      <div
                        key={tx.id || idx}
                        className="recent-income-card rounded-lg border flex flex-column justify-content-between shadow-xs flex-shrink-0 p-3 reg-income-card"
                      >
                        <div>
                          <div
                            className="font-bold text-sm text-truncate mb-1.5 text-left w-100"
                            title={invoiceTitle}
                          >
                            {invoiceTitle}
                          </div>

                          <div className="text-xs text-muted mb-3 flex-align-center gap-1.5 w-100 text-left">
                            <Clock size={13} className="flex-shrink-0 reg-clock-mr" />
                            <span>{formatTime(tx.transactionTimeLocal || tx.transactionTime)}</span>
                          </div>
                        </div>

                        <div className="flex-align-baseline gap-2 pt-2 border-top w-100 flex-wrap text-left">
                          <span className="font-extrabold text-sm color-success text-nowrap">
                            {formatSecondary(tx.amountLocal)}
                          </span>
                          {isDual && (
                            <span className="text-xs text-muted font-medium text-nowrap">
                              &nbsp;({formatPrimary(amountUsd)})
                            </span>
                          )}
                        </div>
                      </div>
                    );
                  })}
                </div>
              )}
            </div>

            {/* ── ÁREA 3: TABLA DE MOVIMIENTOS FÍSICOS ── */}
            <div className="card shadow-sm p-4 bg-surface overflow-hidden w-100 max-w-100 reg-fullwidth reg-movements-card">
              
              {/* ── Requisito 4: Cabecera en 2 Niveles para Móvil (Título arriba, Selectores 50% abajo) ── */}
              <div className="register-table-header-container mb-3">
                <div className="register-table-title-group">
                  <h3 className="register-table-title card-title text-base font-bold flex-align-center gap-2 m-0">
                    <Landmark size={20} className="color-primary flex-shrink-0" />
                    <span>Movimientos de Caja (Físicos)</span>
                  </h3>
                  <span className="ent-pill register-count-pill">
                    {filteredTransactions.length} de {orderedTransactions.length}
                  </span>
                </div>

                {/* Selectores desplegables al 50% cada uno en móvil */}
                <div className="register-table-filters-container">
                  <select
                    className="ent-select is-compact register-filter-select"
                    value={typeFilter}
                    onChange={(e) => setTypeFilter(e.target.value)}
                    title="Filtrar por tipo"
                  >
                    <option value="all">Todos los tipos</option>
                    <option value="income">Solo ingresos (+)</option>
                    <option value="expense">Solo egresos (-)</option>
                  </select>

                  <select
                    className="ent-select is-compact register-filter-select"
                    value={sourceFilter}
                    onChange={(e) => setSourceFilter(e.target.value)}
                    title="Filtrar por origen"
                  >
                    <option value="all">Todos los orígenes</option>
                    <option value="sale">Venta POS</option>
                    <option value="cashin">Ingreso de caja</option>
                    <option value="cashout">Retiro de caja</option>
                    <option value="advance">Adelanto de efectivo</option>
                    <option value="opening">Apertura</option>
                  </select>

                  {(typeFilter !== 'all' || sourceFilter !== 'all') && (
                    <button
                      type="button"
                      className="btn btn-outline btn-sm text-xs py-0 px-2"
                      onClick={() => {
                        setTypeFilter('all');
                        setSourceFilter('all');
                      }}
                      title="Restablecer filtros"
                    >
                      Limpiar
                    </button>
                  )}
                </div>
              </div>

              {/* ── Requisito 5: Rescate de Tabla de Movimientos (Scroll Horizontal + whitespace-nowrap) ── */}
              <div className="reg-movements-body">
                {filteredTransactions.length === 0 ? (
                  <div className="reg-movements-empty text-center text-muted border border-dashed rounded">
                    {orderedTransactions.length === 0
                      ? 'No se registran movimientos de caja.'
                      : 'No se encontraron movimientos con los filtros seleccionados.'}
                  </div>
                ) : (
                  <div className="w-100 overflow-x-auto custom-scrollbar border rounded history-table-wrapper reg-table-scroll">
                    <table className="table table-hover w-100 m-0 cart-table history-main-table reg-table-min">
                      <thead className="sticky-header">
                        <tr className="bg-light">
                          <th className="reg-th-date">FECHA / HORA</th>
                          <th className="reg-th-type">Tipo</th>
                          <th className="reg-th-origin">Origen</th>
                          <th className="reg-th-concept">Concepto / Detalle</th>
                          <th className="text-right reg-th-amount">
                            MONTO ({localCurrencyLabel.toUpperCase()})
                          </th>
                          {isDual && (
                            <th className="text-right reg-th-usd">
                              EQUIV. ({primaryCurrencyLabel})
                            </th>
                          )}
                        </tr>
                      </thead>
                      <tbody>
                        {paginatedTransactions.map((tx, idx) => {
                          const isIncome = tx.type === 0;
                          const amountUsd = tx.amountUsd ?? (tx.exchangeRate > 0 ? tx.amountLocal / tx.exchangeRate : 0);
                          const conceptStr = tx.description || getSourceLabel(tx.source);

                          return (
                            <tr key={tx.id || idx}>
                              {/* Fecha / Hora (Columna Apilada) */}
                              <td className="text-nowrap">
                                <div className="flex-col reg-cell-stack">
                                  <span className="font-semibold text-xs text-primary">
                                    {formatDate(tx.transactionTimeLocal || tx.transactionTime)}
                                  </span>
                                  <span className="text-muted font-mono text-xs">
                                    {formatTime(tx.transactionTimeLocal || tx.transactionTime)}
                                  </span>
                                </div>
                              </td>

                              {/* Tipo Badge */}
                              <td className="reg-td-type">
                                <span 
                                  className={`badge ${isIncome ? 'badge-success' : 'badge-danger'} text-xs font-bold d-inline-flex justify-center text-center reg-badge-type`}
                                >
                                  {isIncome ? 'INGRESO' : 'EGRESO'}
                                </span>
                              </td>

                              {/* Origen */}
                              <td className="text-nowrap">
                                <span className="badge badge-outline text-xs font-mono">
                                  {getSourceLabel(tx.source)}
                                </span>
                              </td>

                              {/* Concepto / Detalle (Truncado sin romper fila) */}
                              <td
                                className="text-sm font-medium text-truncate reg-concept-cell"
                                title={conceptStr}
                              >
                                {conceptStr}
                              </td>

                              {/* Monto local (Alineado a la derecha) */}
                              <td className={`text-right font-extrabold text-sm ${isIncome ? 'color-success' : 'color-danger'} reg-amount-cell`}>
                                {isIncome ? '+' : '-'}{formatSecondary(tx.amountLocal)}
                              </td>

                              {/* Equivalencia primaria (Alineado a la derecha) */}
                              {isDual && (
                                <td className="text-right text-xs text-muted font-medium reg-amount-cell">
                                  {formatPrimary(amountUsd)}
                                </td>
                              )}
                            </tr>
                          );
                        })}
                      </tbody>
                    </table>
                  </div>
                )}
              </div>

              {/* Pie estándar del sistema: visible también con 0 movimientos. */}
              <EnterprisePagination
                currentPage={currentPage}
                totalPages={totalPages}
                totalCount={filteredTransactions.length}
                pageSize={ITEMS_PER_PAGE}
                onPageChange={(page) => setCurrentPage(page)}
                loading={loading}
                itemLabel="movimientos"
                itemLabelSingular="movimiento"
              />
            </div>

          </div>
            </>
          )}
        </>
      )}

      {/* Modales de Operaciones */}
      <CashInModal
        isOpen={isCashInOpen && !isCashOperationsLocked}
        onClose={() => setIsCashInOpen(false)}
        sessionId={session?.id}
        exchangeRate={exchangeRate}
        user={user}
        onSuccess={refreshCashData}
      />

      <CashOutModal
        isOpen={isCashOutOpen && !isCashOperationsLocked}
        onClose={() => setIsCashOutOpen(false)}
        sessionId={session?.id}
        availableCashBsS={expectedCashBsS}
        exchangeRate={exchangeRate}
        user={user}
        onSuccess={refreshCashData}
      />

      <CashAdvanceModal
        isOpen={isCashAdvanceOpen && !isCashOperationsLocked}
        onClose={() => setIsCashAdvanceOpen(false)}
        sessionId={session?.id}
        availableCashBsS={expectedCashBsS}
        exchangeRate={exchangeRate}
        user={user}
        physicalMethodBalances={physicalMethodBalances}
        onSuccess={refreshCashData}
      />

      {/* T5 (Paso 13 / 8.188): registro/anulación de caja chica. El cierre de dinero se realiza
          únicamente desde la sección de Cierre (RegisterClosePage). */}
      {showPettyCash && (
        <PettyCashExpenseModal
          isOpen={isPettyCashExpenseOpen && !isCashOperationsLocked}
          onClose={() => setIsPettyCashExpenseOpen(false)}
          sessionId={session?.id}
          exchangeRate={exchangeRate}
          role={role}
          onSuccess={refreshCashData}
        />
      )}

      {showPettyCash && (
        <PettyCashCancelModal
          isOpen={Boolean(cancelTargetExpense) && !isCashOperationsLocked}
          onClose={() => setCancelTargetExpense(null)}
          expense={cancelTargetExpense}
          role={role}
          onSuccess={refreshCashData}
        />
      )}

      <CashDrawerOpenModal
        isOpen={isOpenCashDrawerOpen}
        onClose={() => setIsOpenCashDrawerOpen(false)}
        exchangeRate={exchangeRate}
        onSuccess={refreshCashData}
      />
    </div>
  );
}
