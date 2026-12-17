import { useState, useEffect, useCallback, useRef } from 'react';
import { getActivePaymentMethods } from '../services/paymentApi';
import { api } from '../services/api';
import {
  closeShift,
  getCurrentShiftPaymentMethods,
  getCurrentShiftReport,
  getDailyClosurePreview,
  validateActualClosingBalanceUsd,
} from '../services/shiftApi';
import { useAuth } from '../context/AuthContext';
import { useCurrencyFormat } from '../context/CurrencyFormatContext';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { displayCurrencyCode, normalizeCurrencyCode } from '../utils/monetaryProfile';
import {
  canCloseDailySales,
  profileIncludesCurrency,
  resolveLocalCurrencyProfile,
  validateNextOpeningFunds,
} from '../components/register/registerFormLogic';
import { amountToCents } from '../utils/formatters';
import { sanitizeDecimalInput } from '../utils/inputSanitizers';
import DailyClosureCashierBreakdown from '../components/register/DailyClosureCashierBreakdown';
import { shouldRecoverClosedShift, isRecoveredShiftReport } from '../utils/shiftRecovery';
import { createIdempotentAttemptHolder } from '../utils/idempotency.js';
import { normalizeRole } from '../navigation/roleViews';
import './RegisterClosePage.css';
import AtmAmountInput from '../components/ui/AtmAmountInput';
import Modal from '../components/ui/Modal';
import {
  Lock,
  User,
  Calendar,
  DollarSign,
  AlertTriangle,
  CheckCircle,
  Printer,
  LogOut,
  Loader2,
  ShieldAlert,
  FileText
} from 'lucide-react';
import RoleGuard from '../navigation/RoleGuard';
import DailyClosureRefundsSection from '../components/register/DailyClosureRefundsSection.jsx';

/**
 * Bloque 5 (S2): en `Single` solo existen métodos de la moneda del perfil; declarar un método USD
 * abriría una segunda gaveta inexistente. En `Dual` se conservan todos. La misma lista alimenta el
 * formulario, la tabla de pre-envío, el chequeo de ceros y el payload, para no declarar filas ocultas.
 */
export function resolveVisibleMethods(methods, profile) {
  const list = Array.isArray(methods) ? methods : [];
  const { isDual, code: localCode } = resolveLocalCurrencyProfile(profile);
  if (isDual) return list;
  return list.filter((method) => profileIncludesCurrency(
    profile,
    normalizeCurrencyCode(method?.currency) ?? localCode
  ));
}

function isNonZeroAmount(value) {
  const amount = Number(value);
  return Number.isFinite(amount) && amount !== 0;
}

/**
 * El Reporte Z web solo lista los métodos usados en el cierre actual. Los métodos activos sin
 * movimiento llegan desde el servidor con los tres montos en cero y se omiten de la vista.
 */
export function filterUsedClosureDetails(details) {
  const list = Array.isArray(details) ? details : [];
  return list.filter((detail) => isNonZeroAmount(detail?.declaredAmount)
    || isNonZeroAmount(detail?.systemAmount)
    || isNonZeroAmount(detail?.difference));
}

/**
 * Declared amounts are native, non-negative quantities. Keeps valid positive values (e.g. USD
 * 1.00 stays 1.00) and clamps negative/NaN inputs to 0 before they reach the close payload.
 */
export function normalizeDeclaredAmount(value) {
  const amount = Number(value);
  return Number.isFinite(amount) && amount > 0 ? amount : 0;
}

/**
 * Blind pre-close only consumes refund audit fields from the Daily Closure preview; expected
 * totals never enter the form state or the UI.
 */
export function resolvePreviewRefunds(preview) {
  if (!preview || typeof preview !== 'object') return null;
  return {
    refundsSummary: preview.refundsSummary ?? null,
    refundsByMethod: preview.refundsByMethod ?? null,
    refundItems: preview.refundItems ?? null,
    electronicRefunds: preview.electronicRefunds ?? null,
  };
}

export default function RegisterClosePage() {
  return (
    <RoleGuard view="closing">
      <RegisterClosePageContent />
    </RoleGuard>
  );
}

function RegisterClosePageContent() {
  const { user, logout } = useAuth();
  const { currencyFormat, formatAmount } = useCurrencyFormat();
  const {
    profile,
    primaryCurrencyCode,
    formatSecondary,
    symbolFor,
  } = useMonetaryProfile();
  const { isDual, code: localCurrencyCode } = resolveLocalCurrencyProfile(profile);
  const primaryCurrencyLabel = displayCurrencyCode(primaryCurrencyCode);
  const usdCurrencyLabel = displayCurrencyCode('USD');
  const showUsdCount = isDual && profileIncludesCurrency(profile, 'USD');
  const role = normalizeRole(user?.role);
  const canReadAnyShiftReport = role === 'Admin' || role === 'Manager';
  // Model A (S3): Admin always; Manager/Cashier only with canCloseDailySales.
  const canSubmitDailyClose = canCloseDailySales(user);

  const formatCurrencyAmount = (amount, code) => {
    const canonical = normalizeCurrencyCode(code) ?? localCurrencyCode;
    const symbol = symbolFor(canonical) || displayCurrencyCode(canonical);
    return `${symbol} ${formatAmount(amount, 2)}`;
  };

  const [methods, setMethods] = useState([]);
  const [exchangeRate, setExchangeRate] = useState(0);
  const [declaredAmounts, setDeclaredAmounts] = useState({});
  // Residual 8.187-8.188: conteo físico USD opcional (vacío = contrato previo sin arqueo USD).
  const [actualClosingBalanceUsd, setActualClosingBalanceUsd] = useState('');
  // Model A (S2): optional next-shift opening fund as raw text so blank stays null.
  const [nextOpeningFundLocalText, setNextOpeningFundLocalText] = useState('');
  const [nextOpeningFundUsdText, setNextOpeningFundUsdText] = useState('');
  const [loading, setLoading] = useState(true);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [error, setError] = useState(null);
  const [previewRefunds, setPreviewRefunds] = useState(null);
  const keyHolderRef = useRef(null);
  const submitLockRef = useRef(false);
  const baselineShiftIdRef = useRef(null);
  if (!keyHolderRef.current) {
    keyHolderRef.current = createIdempotentAttemptHolder();
  }

  // Modal states
  const [isZeroConfirmOpen, setIsZeroConfirmOpen] = useState(false);
  const [isPreSendModalOpen, setIsPreSendModalOpen] = useState(false);

  // Post-close Z Report state
  const [zReport, setZReport] = useState(null);
  const [recoveryNotice, setRecoveryNotice] = useState(null);

  // Utility to determine currency for a payment method
  const getMethodCurrency = useCallback((method) => {
    // 8.9-M16 + AD-2 / 8.211-T4b2b2a: the source of truth is the server-provided
    // method.currency. No name/substring heuristic; the profile's local currency is the
    // only fallback for legacy rows without a code.
    return normalizeCurrencyCode(method?.currency) ?? localCurrencyCode;
  }, [localCurrencyCode]);

  // 1. Initial Fetch (Parallel API calls)
  const loadInitialData = useCallback(async () => {
    setLoading(true);
    setError(null);
    try {
      const [methodsData, rateData, previewData] = await Promise.all([
        // Solo métodos con movimientos en el turno actual (criterio WPF). Si el endpoint
        // falla, se conserva el formulario completo con los métodos activos para no bloquear
        // el cierre; el servidor sigue exigiendo declarar los electrónicos con esperado.
        getCurrentShiftPaymentMethods().catch((err) => {
          console.warn('[RegisterClosePage] No se pudieron obtener los métodos usados del turno; usando los activos:', err);
          return getActivePaymentMethods();
        }),
        api.get('/api/exchange-rate/today').catch((err) => {
          console.warn('[RegisterClosePage] No se pudo obtener tasa del día, usando fallback 0:', err);
          return { Value: 0 };
        }),
        // Devoluciones del turno para la sección dedicada pre-cierre. Falla en silencio: el
        // cierre ciego nunca se bloquea ni muestra totales esperados del preview.
        getDailyClosurePreview(new Date().toISOString()).catch((err) => {
          console.warn('[RegisterClosePage] No se pudo obtener la previsualización de devoluciones; continuando sin devoluciones:', err);
          return null;
        }),
      ]);

      setMethods(methodsData || []);
      setExchangeRate(rateData?.Value || rateData?.value || 0);
      setPreviewRefunds(resolvePreviewRefunds(previewData));

      // Initialize declared amounts map
      const initialMap = {};
      (methodsData || []).forEach((m) => {
        initialMap[m.id] = 0;
      });
      setDeclaredAmounts(initialMap);

      // 13A.3 / S13: baseline del último cierre conocido para rechazar Z de turnos viejos.
      // GET /api/shifts/current/report solo devuelve cierres ajenos a Admin/Manager; un Cashier
      // recibe 403 si el último cierre no es suyo, así que su baseline queda vacío.
      if (canReadAnyShiftReport) {
        getCurrentShiftReport()
          .then((report) => {
            const shiftId = Number(report?.shiftId ?? report?.id);
            baselineShiftIdRef.current = Number.isInteger(shiftId) && shiftId > 0 ? shiftId : null;
          })
          .catch(() => {
            baselineShiftIdRef.current = null;
          });
      } else {
        baselineShiftIdRef.current = null;
      }
    } catch (err) {
      console.error('[RegisterClosePage] Error cargando datos iniciales:', err);
      setError('No se pudieron cargar los métodos de pago o la tasa del día.');
    } finally {
      setLoading(false);
    }
  }, [canReadAnyShiftReport]);

  useEffect(() => {
    loadInitialData();
  }, [loadInitialData]);

  // 2. Higiene de Estado: Cleanup function on unmount
  useEffect(() => {
    return () => {
      setDeclaredAmounts({});
      setError(null);
    };
  }, []);

  const handleAmountChange = (methodId, numericValue) => {
    keyHolderRef.current.reset();
    setDeclaredAmounts((prev) => ({
      ...prev,
      [methodId]: normalizeDeclaredAmount(numericValue),
    }));
  };

  const handleUsdAmountChange = (numericValue) => {
    keyHolderRef.current.reset();
    setActualClosingBalanceUsd(numericValue);
  };

  const handleNextOpeningFundLocalChange = (event) => {
    keyHolderRef.current.reset();
    setNextOpeningFundLocalText(
      sanitizeDecimalInput(event.target.value, { allowLocalThousands: true, maxLength: 18 })
    );
  };

  const handleNextOpeningFundUsdChange = (event) => {
    keyHolderRef.current.reset();
    setNextOpeningFundUsdText(
      sanitizeDecimalInput(event.target.value, { maxLength: 15 })
    );
  };

  const visibleMethods = resolveVisibleMethods(methods, profile);

  // Check if all declared amounts of the visible methods are zero
  const isAllZeroes = () => {
    return visibleMethods.every((method) => !declaredAmounts[method.id]);
  };

  const hasUsdCount = actualClosingBalanceUsd !== '' && actualClosingBalanceUsd !== null
    && actualClosingBalanceUsd !== undefined;

  // Step 1: Pre-submit trigger
  const handleProcessClick = (e) => {
    e.preventDefault();
    setError(null);

    if (!canSubmitDailyClose) {
      setError('No tienes permiso para realizar el cierre diario. Solicita autorización a un Administrador.');
      return;
    }

    const usdError = validateActualClosingBalanceUsd(actualClosingBalanceUsd);
    if (usdError) {
      setError(usdError);
      return;
    }

    const fundError = validateNextOpeningFunds({
      nextOpeningFundLocal: nextOpeningFundLocalText,
      nextOpeningFundUsd: nextOpeningFundUsdText,
      localCurrencyLabel: displayCurrencyCode(localCurrencyCode),
      usdCurrencyLabel,
    });
    if (fundError) {
      setError(fundError);
      return;
    }

    if (isAllZeroes()) {
      setIsZeroConfirmOpen(true);
    } else {
      setIsPreSendModalOpen(true);
    }
  };

  const handleConfirmZeroes = () => {
    setIsZeroConfirmOpen(false);
    setIsPreSendModalOpen(true);
  };

  // Step 2: Final Submit to Backend
  const handleFinalSubmit = async () => {
    if (!canSubmitDailyClose) {
      setIsPreSendModalOpen(false);
      setError('No tienes permiso para realizar el cierre diario. Solicita autorización a un Administrador.');
      return;
    }
    if (submitLockRef.current) return;
    submitLockRef.current = true;
    try {
      setIsPreSendModalOpen(false);
      setIsSubmitting(true);
      setError(null);

      // Build payload in native currency per method (no currency field — server classifies via resolver).
      // Hidden rows (e.g. USD in Single) never travel.
      const payloadAmounts = visibleMethods.map((m) => ({
        paymentMethodId: m.id,
        paymentMethodName: m.name,
        amount: normalizeDeclaredAmount(declaredAmounts[m.id]),
      }));
      const nextOpeningFunds = {
        nextOpeningFundLocal: nextOpeningFundLocalText.trim() === ''
          ? null
          : amountToCents(nextOpeningFundLocalText) / 100,
        nextOpeningFundUsd: nextOpeningFundUsdText.trim() === ''
          ? null
          : amountToCents(nextOpeningFundUsdText, { mode: 'decimal' }) / 100,
      };
      const attemptSignature = JSON.stringify({
        declaredAmounts: payloadAmounts,
        actualClosingBalanceUsd: actualClosingBalanceUsd === '' ? null : actualClosingBalanceUsd,
        nextOpeningFundLocal: nextOpeningFunds.nextOpeningFundLocal,
        nextOpeningFundUsd: nextOpeningFunds.nextOpeningFundUsd,
      });
      const idempotencyKey = keyHolderRef.current.getKey(attemptSignature);

      try {
        const report = await closeShift(payloadAmounts, actualClosingBalanceUsd, idempotencyKey, nextOpeningFunds);
        keyHolderRef.current.reset();
        setZReport(report);
      } catch (err) {
        console.error('[RegisterClosePage] Error enviando cierre:', err);
        const msg = err.message || '';

        // 13A.3 / S13: recuperar SOLO ante un cierre duplicado inequívoco y validando que el
        // reporte corresponda a hoy, al usuario en sesión y a un cierre posterior al baseline.
        if (shouldRecoverClosedShift(msg, err.status, err.code)) {
          try {
            const recovered = await getCurrentShiftReport();
            if (isRecoveredShiftReport(recovered, {
              user,
              now: new Date(),
              baselineShiftId: baselineShiftIdRef.current,
            })) {
              keyHolderRef.current.reset();
              setZReport(recovered);
              setRecoveryNotice('El turno actual ya había sido cerrado. Se ha recuperado el Reporte Z oficial.');
              return;
            }
          } catch (recErr) {
            console.error('[RegisterClosePage] Error recuperando reporte:', recErr);
          }
        }

        // Network / Timeout error: keep form intact for retry
        setError(msg || 'Ocurrió un error al enviar el cierre de caja. Los montos ingresados se mantienen para reintentar.');
      } finally {
        setIsSubmitting(false);
      }
    } finally {
      submitLockRef.current = false;
    }
  };

  // Final logout action
  const handleFinalLogout = () => {
    logout();
    window.location.hash = 'login';
  };

  // If Z Report is ready (Successful close or recovery), render Report Z View
  if (zReport) {
    const reportDetails = filterUsedClosureDetails(zReport.details);
    return (
      <div className="register-close-container printable-area rcl-zreport-container">
        {recoveryNotice && (
          <div className="alert alert-warning mb-4 flex-align-center gap-2 no-print">
            <ShieldAlert size={20} className="flex-shrink-0" />
            <span>{recoveryNotice}</span>
          </div>
        )}

        <div className="alert alert-info mb-4 flex-align-center gap-2 no-print rcl-info-banner">
          <CheckCircle size={18} className="flex-shrink-0 color-primary" />
          <span className="text-sm">
            Comprobantes guardados automáticamente en las carpetas <strong>Descargas</strong> y <strong>Documentos\Registro de cierres</strong> del servidor local.
          </span>
        </div>

        <div className="card print-clean-card mb-4 p-3 sm:p-4">
          
          {/* Encabezado del Reporte Z */}
          <div className="text-center border-bottom pb-3 mb-3 zreport-header-box">
            <div className="flex-center gap-2 mb-1 flex-wrap">
              <FileText size={26} className="color-primary flex-shrink-0" />
              <h2 className="font-bold text-lg sm:text-2xl zreport-title rcl-reset-margin">
                REPORTE Z — CIERRE DE CAJA
              </h2>
            </div>
            <p className="text-muted text-xs sm:text-sm rcl-reset-margin">Comprobante Oficial de Arqueo y Descuadre de Caja</p>
          </div>

          {/* Bloque de Datos del Cajero y Turno */}
          <div className="grid grid-1 sm:grid-2 gap-2 mb-4 p-2.5 sm:p-3 rounded zreport-meta-box rcl-meta-box">
            <div className="zreport-meta-group">
              <div><strong>N° de Turno:</strong> #{zReport.shiftId || 'Z-001'}</div>
              <div><strong>Cajero:</strong> {zReport.cashierName || user?.name || 'Cajero'}</div>
              <div><strong>Cédula:</strong> {zReport.cashierCedula || user?.cedula || 'V-00000000'}</div>
            </div>
            <div className="zreport-meta-group sm:text-right">
              <div><strong>Fecha:</strong> {zReport.closedAt ? new Date(zReport.closedAt).toLocaleString('es-VE') : new Date().toLocaleString('es-VE')}</div>
              {isDual && (
                <div>
                  <strong>Tasa del Día:</strong>{' '}
                  <span className="font-bold rcl-tnum">
                    {`${formatSecondary(zReport.exchangeRate || exchangeRate)} / ${primaryCurrencyLabel}`}
                  </span>
                </div>
              )}
            </div>
          </div>

          {/* Residual 8.187-8.188: arqueo físico USD del cierre. Tras registrar el cierre el
              esperado y la diferencia se muestran a cualquier rol; el cierre ciego aplica solo
              al formulario previo. Efectivo USD contado (opcional): la etiqueta real usa el
              rótulo del perfil. */}
          {showUsdCount && (zReport.actualClosingBalanceUsd !== null && zReport.actualClosingBalanceUsd !== undefined) && (
            <div className="border rounded p-3 mb-4">
              <div className="font-bold text-sm mb-2">Arqueo físico {usdCurrencyLabel}</div>
              <div className="flex-between flex-align-center text-sm mb-1">
                <span className="text-muted">Efectivo {usdCurrencyLabel} contado:</span>
                <span className="font-mono font-bold">{formatCurrencyAmount(zReport.actualClosingBalanceUsd, 'USD')}</span>
              </div>
              {zReport.expectedClosingBalanceUsd !== null
                && zReport.expectedClosingBalanceUsd !== undefined && (
                <div className="flex-between flex-align-center text-sm mb-1">
                  <span className="text-muted">Efectivo {usdCurrencyLabel} esperado:</span>
                  <span className="font-mono">{formatCurrencyAmount(zReport.expectedClosingBalanceUsd, 'USD')}</span>
                </div>
              )}
              {zReport.differenceUsd !== null && zReport.differenceUsd !== undefined && (
                <div className="flex-between flex-align-center text-sm">
                  <span className="text-muted">Diferencia {usdCurrencyLabel}:</span>
                  <span
                    className="font-mono font-bold"
                    style={{ color: zReport.differenceUsd < 0 ? 'var(--danger)' : 'var(--success)' }}
                  >
                    {zReport.differenceUsd > 0 ? '+' : ''}{formatCurrencyAmount(zReport.differenceUsd, 'USD')}
                  </span>
                </div>
              )}
            </div>
          )}

          {/* Vista de Tarjetas Responsivas para Móvil (Reporte Z) */}
          <div className="zreport-mobile-cards-view mb-4">
            {(reportDetails).map((d, idx) => {
              const isSurplus = d.difference > 0.05;
              const isShortage = d.difference < -0.05;
              const statusText = isSurplus ? 'Sobrante' : isShortage ? 'Faltante' : 'Cuadrado';
              const statusBadgeClass = isSurplus ? 'badge-success' : isShortage ? 'badge-danger' : 'badge-outline';
              const diffColor = isSurplus ? 'var(--success)' : isShortage ? 'var(--danger)' : 'var(--success)';
              const currency = normalizeCurrencyCode(d.currency) ?? localCurrencyCode;
              const formatVal = (val) => formatCurrencyAmount(val, currency);

              return (
                <div key={idx} className="zreport-mobile-card p-3.5 mb-3 border rounded-lg bg-surface rcl-zmobile-card">
                  
                  {/* Encabezado de la tarjeta: Nombre a la izquierda, Badge de moneda a su lado */}
                  <div className="flex-between flex-align-center mb-3 pb-2 border-bottom">
                    <div className="flex-align-center gap-2">
                      <span className="font-bold text-base color-primary">{d.paymentMethodName}</span>
                      <span className={`register-currency-badge ${currency === 'USD' ? 'currency-badge-usd' : 'currency-badge-bss'}`}>
                        {displayCurrencyCode(currency)}
                      </span>
                    </div>
                    <span className={`badge ${statusBadgeClass} text-xs font-bold px-2.5 py-1`}>
                      {statusText}
                    </span>
                  </div>

                  {/* Cuerpo de la tarjeta: Los 3 montos apilados en lista con etiquetas contextuales */}
                  <div className="zreport-mobile-card-amounts flex flex-column gap-2 text-xs">
                    <div className="flex-between flex-align-center">
                      <span className="text-muted text-xs">Declarado:</span>
                      <span className="font-mono font-bold text-sm">{formatVal(d.declaredAmount)}</span>
                    </div>

                    <div className="flex-between flex-align-center">
                      <span className="text-muted text-xs">Sistema:</span>
                      <span className="font-mono text-muted text-sm">{formatVal(d.systemAmount)}</span>
                    </div>

                    <div className="flex-between flex-align-center pt-2 border-top mt-1">
                      <span className="text-muted font-medium text-xs">Diferencia:</span>
                      <span className="font-mono font-bold text-sm" style={{ color: diffColor }}>
                        {formatVal(d.difference)}
                      </span>
                    </div>
                  </div>

                </div>
              );
            })}
          </div>

          {/* Tabla para Vista Escritorio */}
          <div className="overflow-x-auto border rounded mb-4 custom-scrollbar zreport-desktop-table-view">
            <table className="cart-table rcl-z-table">
              <thead>
                <tr>
                  <th className="text-nowrap">Método de Pago</th>
                  <th className="text-center text-nowrap">Moneda</th>
                  <th className="text-right text-nowrap rcl-th-pad-right">Monto Declarado</th>
                  <th className="text-right text-nowrap rcl-th-pad-right">Monto Sistema</th>
                  <th className="text-right text-nowrap rcl-th-pad-right">Diferencia</th>
                </tr>
              </thead>
              <tbody>
                {(reportDetails).map((d, idx) => {
                  const isSurplus = d.difference > 0.05;
                  const isShortage = d.difference < -0.05;

                  const diffColor = isSurplus
                    ? 'var(--success)'
                    : isShortage
                    ? 'var(--danger)'
                    : 'var(--success)';

                  const currency = normalizeCurrencyCode(d.currency) ?? localCurrencyCode;
                  const formatVal = (val) => formatCurrencyAmount(val, currency);

                  return (
                    <tr key={idx}>
                      <td className="font-bold text-nowrap">{d.paymentMethodName}</td>
                      <td className="text-center text-nowrap">
                        <span className={`register-currency-badge ${currency === 'USD' ? 'currency-badge-usd' : 'currency-badge-bss'}`}>
                          {displayCurrencyCode(currency)}
                        </span>
                      </td>
                      <td className="text-right font-mono text-nowrap rcl-th-pad-right">{formatVal(d.declaredAmount)}</td>
                      <td className="text-right font-mono text-muted text-nowrap rcl-th-pad-right">{formatVal(d.systemAmount)}</td>
                      <td className="text-right font-mono font-bold text-nowrap rcl-th-pad-right" style={{ color: diffColor }}>
                        {formatVal(d.difference)}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>

          {/* Dedicated Devoluciones / Reembolsos audit section (physical + electronic),
              fed by the ShiftReportDto refunds fields with legacy electronicRefunds fallback.
              It never feeds the incoming-payment/drawer rows above. */}
          <DailyClosureRefundsSection
            refundsSummary={zReport.refundsSummary}
            refundsByMethod={zReport.refundsByMethod}
            refundItems={zReport.refundItems}
            electronicRefunds={zReport.electronicRefunds}
          />

          {/* Model A (S4): Admin-only per-user breakdown of this closure. */}
          {role === 'Admin' && (
            <DailyClosureCashierBreakdown
              closureId={zReport.shiftId ?? zReport.closureId ?? zReport.id ?? null}
              date={zReport.closedAt ? String(zReport.closedAt).slice(0, 10) : null}
            />
          )}

          {/* Botones de Acción (Full Width en Móvil con Margen Generoso) */}
          <div className="no-print zreport-actions-container pt-4 mt-4 border-top flex flex-column gap-3">
            <button
              type="button"
              className="btn btn-primary btn-lg w-full flex-center gap-2 zreport-btn-logout text-base font-bold rcl-btn-lg"
              onClick={handleFinalLogout}
            >
              <LogOut size={20} /> Finalizar y Cerrar Sesión
            </button>

            <button
              type="button"
              className="btn btn-outline w-full flex-center gap-2 zreport-btn-print rcl-btn-print"
              onClick={() => window.print()}
            >
              <Printer size={18} /> Imprimir Reporte Z (Papel / PDF)
            </button>
          </div>

        </div>
      </div>
    );
  }

  // Active blind-close form view
  return (
    <div className="register-close-container rcl-container">
      <div className="page-header flex-between mb-4">
        <h2 className="page-title font-bold text-xl sm:text-2xl flex-align-center gap-2">
          <Lock size={24} className="color-primary flex-shrink-0" /> <span>Cierre ciego de caja</span>
        </h2>
      </div>

      {error && (
        <div className="alert alert-danger mb-4 flex-align-center gap-2 text-sm p-3" role="alert">
          <AlertTriangle size={20} className="flex-shrink-0" />
          <span>{error}</span>
        </div>
      )}

      {!canSubmitDailyClose && (
        <div className="alert alert-warning mb-4 flex-align-center gap-2 text-sm p-3" role="alert">
          <ShieldAlert size={20} className="flex-shrink-0" />
          <span>No tienes permiso para realizar el cierre diario. Solicita autorización a un Administrador.</span>
        </div>
      )}

      {/* ── Requisito 5: Bloque de Información Superior con Alineación Vertical y Holgura ── */}
      <div className="card mb-4 p-3.5 sm:p-4 register-close-top-info bg-surface border rcl-top-info">
        <div className="register-close-info-container">
          
          <div className="flex flex-column gap-2.5">
            <div className="flex-align-center gap-2">
              <User size={18} className="color-primary flex-shrink-0" />
              <span className="text-sm">
                <strong>Cajero:</strong> {user?.name || 'Cajero Activo'} <span className="text-muted text-xs rcl-tnum">({user?.cedula || 'V-00000000'})</span>
              </span>
            </div>

            {isDual && (
              <div className="flex-align-center gap-2">
                <DollarSign size={18} className="color-primary flex-shrink-0" />
                <span className="text-sm">
                  <strong>Tasa del Día (Informativa):</strong>{' '}
                  <span className="font-bold color-primary rcl-tnum">{formatSecondary(exchangeRate)}</span>{' '}
                  / {primaryCurrencyLabel}
                </span>
              </div>
            )}
          </div>

          <div className="flex-align-center gap-2 justify-content-start sm:justify-content-end">
            <Calendar size={18} className="text-muted flex-shrink-0" />
            <span className="text-sm text-nowrap">
              <strong>Fecha/Hora:</strong> {new Date().toLocaleString('es-VE')}
            </span>
          </div>

        </div>
      </div>

      {/* ── Requisito 1, 2, 3 & 4: Formulario de Declaración con Islas Independientes y Foco Resaltado ── */}
      <div className="card mb-4 p-3.5 sm:p-4">
        <h3 className="card-title mb-2 text-base font-bold flex-align-center gap-2">
          Declaración de Dinero Físico por Método de Pago
        </h3>
        <p className="text-muted text-xs sm:text-sm mb-4">
          Ingrese el dinero físico o montos acumulados por cada método de pago según la moneda nativa correspondiente.
        </p>

        {loading ? (
          <div className="p-5 text-center text-muted">
            <Loader2 className="animate-spin mb-2 inline-block" size={24} />
            <div>Cargando métodos de pago del turno...</div>
          </div>
        ) : (
          <form onSubmit={handleProcessClick}>
            
            {/* Requisito 1: Islas independientes con separación de 12px entre métodos */}
            <div className="mb-4 flex-col gap-3">
              {visibleMethods.length === 0 && (
                <div className="p-4 text-center text-muted border border-dashed rounded">
                  No hay métodos de pago con movimientos en el turno actual.
                </div>
              )}
              {visibleMethods.map((method) => {
                const currency = getMethodCurrency(method);
                const currencyLabel = displayCurrencyCode(currency);
                const currencyPrefix = symbolFor(currency) || currencyLabel;

                return (
                  <div key={method.id} className="register-close-method-card">
                    
                    {/* Requisito 2 & 3: Título limpio sin subtítulo redundante + badge del perfil */}
                    <div className="register-close-method-info">
                      <div className="font-bold flex-align-center gap-2 text-sm sm:text-base">
                        <span>{method.name}</span>
                        <span className={`register-currency-badge ${currency === 'USD' ? 'currency-badge-usd' : 'currency-badge-bss'}`}>
                          {currencyLabel}
                        </span>
                      </div>
                    </div>

                    {/* Requisito 4: Campo de entrada numérico con resalto en estado Focus */}
                    <div className="register-close-method-input-wrapper">
                      <div className="rcl-amount-input w-full max-w-[220px] min-w-0 overflow-hidden rounded-lg border">
                        <span className="rcl-amount-prefix" aria-hidden="true">{currencyPrefix}</span>
                        <AtmAmountInput
                          className="input-field rcl-amount-field"
                          value={declaredAmounts[method.id] !== undefined ? declaredAmounts[method.id] : ''}
                          onChange={(numericVal) => handleAmountChange(method.id, numericVal)}
                          currency={currency}
                          placeholder={currencyFormat === 'Venezuelan' ? '0,00' : '0.00'}
                          aria-label={`Monto declarado en ${currencyLabel}`}
                        />
                      </div>
                    </div>

                  </div>
                );
              })}
            </div>

            {/* Residual 8.187-8.188: arqueo físico USD opcional e independiente del desglose por método.
                El backend exige ambos conceptos: payloadAmounts alimenta el rollover de gaveta y
                actualClosingBalanceUsd el arqueo físico vs. esperado. En Single no hay segunda gaveta. */}
            {showUsdCount && (
              <div className="register-close-method-card mb-4">
                <div className="register-close-method-info">
                  <div className="font-bold flex-align-center gap-2 text-sm sm:text-base">
                    <span>Arqueo físico {usdCurrencyLabel} (conteo independiente)</span>
                    <span className="register-currency-badge currency-badge-usd">{usdCurrencyLabel}</span>
                  </div>
                  <p className="text-muted text-xs mt-1 mb-0">
                    Conteo físico independiente del monto declarado en los métodos de pago.
                  </p>
                  <p className="text-muted text-xs mt-1 mb-0">
                    Opcional: si se deja vacío se conserva el cierre sin arqueo USD.
                  </p>
                </div>
                <div className="register-close-method-input-wrapper">
                  <div className="rcl-amount-input w-full max-w-[220px] min-w-0 overflow-hidden rounded-lg border">
                    <span className="rcl-amount-prefix" aria-hidden="true">{symbolFor('USD') || usdCurrencyLabel}</span>
                    <AtmAmountInput
                      className="input-field rcl-amount-field"
                      value={actualClosingBalanceUsd}
                      onChange={(numericVal) => handleUsdAmountChange(numericVal)}
                      currency="USD"
                      placeholder={currencyFormat === 'Venezuelan' ? '0,00' : '0.00'}
                      aria-label={`Arqueo físico en ${usdCurrencyLabel}`}
                    />
                  </div>
                </div>
              </div>
            )}

            {/* Model A (S2): optional opening fund for the next shift. Blank keeps
                the previous behavior (null); an explicit 0 opens the next shift
                with zero funds. USD only in Dual with a USD drawer. */}
            <div className="register-close-method-card mb-4">
              <div className="register-close-method-info">
                <div className="font-bold flex-align-center gap-2 text-sm sm:text-base">
                  <span>Fondo inicial siguiente turno ({displayCurrencyCode(localCurrencyCode)})</span>
                </div>
                <p className="text-muted text-xs mt-1 mb-0">
                  Opcional: déjelo vacío para conservar el comportamiento anterior; 0 deja el siguiente turno sin fondo inicial.
                </p>
              </div>
              <div className="register-close-method-input-wrapper">
                <div className="rcl-amount-input w-full max-w-[220px] min-w-0 overflow-hidden rounded-lg border">
                  <span className="rcl-amount-prefix" aria-hidden="true">
                    {symbolFor(localCurrencyCode) || displayCurrencyCode(localCurrencyCode)}
                  </span>
                  <input
                    id="next-opening-fund-local"
                    className="input-field rcl-amount-field"
                    type="text"
                    inputMode="decimal"
                    maxLength={18}
                    value={nextOpeningFundLocalText}
                    onChange={handleNextOpeningFundLocalChange}
                    placeholder={currencyFormat === 'Venezuelan' ? '0,00' : '0.00'}
                    aria-label={`Fondo inicial siguiente turno en ${displayCurrencyCode(localCurrencyCode)}`}
                    disabled={!canSubmitDailyClose}
                  />
                </div>
              </div>
            </div>

            {showUsdCount && (
              <div className="register-close-method-card mb-4">
                <div className="register-close-method-info">
                  <div className="font-bold flex-align-center gap-2 text-sm sm:text-base">
                    <span>Fondo inicial siguiente turno ({usdCurrencyLabel})</span>
                    <span className="register-currency-badge currency-badge-usd">{usdCurrencyLabel}</span>
                  </div>
                  <p className="text-muted text-xs mt-1 mb-0">
                    Opcional: déjelo vacío para conservar el comportamiento anterior; 0 deja el siguiente turno sin fondo inicial.
                  </p>
                </div>
                <div className="register-close-method-input-wrapper">
                  <div className="rcl-amount-input w-full max-w-[220px] min-w-0 overflow-hidden rounded-lg border">
                    <span className="rcl-amount-prefix" aria-hidden="true">{symbolFor('USD') || usdCurrencyLabel}</span>
                    <input
                      id="next-opening-fund-usd"
                      className="input-field rcl-amount-field"
                      type="text"
                      inputMode="decimal"
                      maxLength={15}
                      value={nextOpeningFundUsdText}
                      onChange={handleNextOpeningFundUsdChange}
                      placeholder={currencyFormat === 'Venezuelan' ? '0,00' : '0.00'}
                      aria-label={`Fondo inicial siguiente turno en ${usdCurrencyLabel}`}
                      disabled={!canSubmitDailyClose}
                    />
                  </div>
                </div>
              </div>
            )}

            <button
              type="submit"
              className="btn btn-primary btn-lg btn-block flex-center gap-2 text-base font-semibold rcl-btn-lg rcl-submit-btn"
              disabled={isSubmitting || loading || !canSubmitDailyClose}
            >
              {isSubmitting ? (
                <>
                  <Loader2 className="animate-spin" size={20} /> Procesando cierre...
                </>
              ) : (
                <>
                  <Lock size={20} /> Procesar cierre
                </>
              )}
            </button>
          </form>
        )}
      </div>

      {/* Dedicated Devoluciones / Reembolsos audit section from the preview. Blind close never
          shows expected totals/system amounts; only the refund audit fields are rendered. */}
      {previewRefunds && (
        <DailyClosureRefundsSection
          refundsSummary={previewRefunds.refundsSummary}
          refundsByMethod={previewRefunds.refundsByMethod}
          refundItems={previewRefunds.refundItems}
          electronicRefunds={previewRefunds.electronicRefunds}
        />
      )}

      {/* Modal Secundario: Alerta de Todo en Cero */}
      <Modal
        isOpen={isZeroConfirmOpen}
        onClose={() => setIsZeroConfirmOpen(false)}
        title="⚠️ Advertencia de Declaración en Cero"
        maxWidth="480px"
      >
        <div className="p-3 text-center">
          <AlertTriangle size={48} className="color-warning mb-3 mx-auto" />
          <h4 className="font-bold mb-2 text-base sm:text-lg">¿Está seguro de que no hay dinero físico para ningún método de pago?</h4>
          <p className="text-muted text-xs sm:text-sm mb-4">
            Ha dejado todos los campos de métodos de pago en 0,00. Si confirma, se registrará la declaración en cero para este cierre de turno.
          </p>
          <div className="flex-center gap-2 flex-wrap">
            <button type="button" className="btn btn-outline" onClick={() => setIsZeroConfirmOpen(false)}>
              Revisar Montos
            </button>
            <button type="button" className="btn btn-primary" onClick={handleConfirmZeroes}>
              Sí, Continuar
            </button>
          </div>
        </div>
      </Modal>

      {/* Modal Intermedio: Pre-Envío de Cierre Ciego */}
      <Modal
        isOpen={isPreSendModalOpen}
        onClose={() => setIsPreSendModalOpen(false)}
        title="Confirmar declaración de cierre ciego"
        maxWidth="540px"
      >
        <div className="p-2">
          <p className="text-muted text-xs sm:text-sm mb-3">
            Verifique la lista de montos contados físicamente antes de enviar. El sistema procesará el arqueo de forma segura.
          </p>

          <div className="overflow-x-auto border rounded mb-4 custom-scrollbar">
            <table className="cart-table rcl-pre-table">
              <thead>
                <tr>
                  <th className="text-nowrap">Método de Pago</th>
                  <th className="text-center text-nowrap">Moneda</th>
                  <th className="text-right text-nowrap rcl-th-pad-right">Monto Declarado</th>
                </tr>
              </thead>
              <tbody>
                {visibleMethods.map((m) => {
                  const curr = getMethodCurrency(m);
                  const amt = declaredAmounts[m.id] || 0;
                  return (
                    <tr key={m.id}>
                      <td className="font-bold text-nowrap">{m.name}</td>
                      <td className="text-center text-nowrap">
                        <span className={`register-currency-badge ${curr === 'USD' ? 'currency-badge-usd' : 'currency-badge-bss'}`}>
                          {displayCurrencyCode(curr)}
                        </span>
                      </td>
                      <td className="text-right font-mono font-bold text-nowrap rcl-th-pad-right">
                        {formatCurrencyAmount(amt, curr)}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>

          {showUsdCount && hasUsdCount && (
            <div className="flex-between flex-align-center text-sm mb-3 p-2 rounded border">
              <span className="text-muted">Arqueo físico {usdCurrencyLabel} (conteo independiente):</span>
              <span className="font-mono font-bold">{formatCurrencyAmount(Number(actualClosingBalanceUsd) || 0, 'USD')}</span>
            </div>
          )}

          {(nextOpeningFundLocalText.trim() !== '' || nextOpeningFundUsdText.trim() !== '') && (
            <div className="flex-between flex-align-center text-sm mb-3 p-2 rounded border">
              <span className="text-muted">Fondo inicial siguiente turno:</span>
              <span className="font-mono font-bold">
                {nextOpeningFundLocalText.trim() !== ''
                  ? formatCurrencyAmount(amountToCents(nextOpeningFundLocalText) / 100, localCurrencyCode)
                  : formatCurrencyAmount(0, localCurrencyCode)}
                {showUsdCount && nextOpeningFundUsdText.trim() !== '' && (
                  <> · {formatCurrencyAmount(amountToCents(nextOpeningFundUsdText, { mode: 'decimal' }) / 100, 'USD')}</>
                )}
              </span>
            </div>
          )}

          <div className="flex-center gap-2 flex-wrap pt-2 border-top">
            <button type="button" className="btn btn-outline" onClick={() => setIsPreSendModalOpen(false)} disabled={isSubmitting}>
              Cancelar
            </button>
            <button
              type="button"
              className="btn btn-primary flex-align-center gap-2"
              onClick={handleFinalSubmit}
              disabled={isSubmitting || !canSubmitDailyClose}
            >
              {isSubmitting ? (
                <>
                  <Loader2 className="animate-spin" size={16} /> Procesando...
                </>
              ) : (
                <>
                  <CheckCircle size={16} /> Confirmar y Cerrar Caja
                </>
              )}
            </button>
          </div>
        </div>
      </Modal>
    </div>
  );
}
