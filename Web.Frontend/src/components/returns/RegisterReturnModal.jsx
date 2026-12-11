import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { KeyRound, Loader2, RotateCcw, UserPlus, X } from 'lucide-react';
import Modal from '../ui/Modal';
import CustomerModal from '../pos/CustomerModal';
import { useAuth } from '../../context/AuthContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { useOptionalAuthorization } from '../authorization/AuthorizationProvider';
import { normalizeRole } from '../../navigation/roleViews';
import {
  findReturnConfirmedAfterAttempt,
  getReturnableSale,
  getReturnsForSale,
  previewSalesReturn,
  RETURN_REASON_OPTIONS,
  RETURN_RESOLUTION_TYPES,
} from '../../services/salesReturnApi';
import { executeSalesReturnWithAuthorization } from '../../services/salesReturnAuthorization';
import { createIdempotentAttemptHolder } from '../../utils/idempotency.js';
import { isUncertainRequestError } from '../../services/api';
import { formatNumberEs } from '../../utils/formatters';
import { MONETARY_MODE_SINGLE } from '../../utils/monetaryProfile';
import {
  buildReturnLinePayload,
  clampQty,
  formatQtyDisplay,
  isQtyDecimalAllowed,
  parseQtyInput,
  partitionReturnableItems,
  sanitizeQtyInput,
  shouldExpandExhaustedByDefault,
  stepForQty,
} from './returnQtyRules';
import './RegisterReturnModal.css';

const EMPTY_QTY_ENTRY = Object.freeze({ reingreso: '0', merma: '0' });
const BLOCKED_KEY_BASE = ['e', 'E', '-', '+'];
const BLOCKED_KEY_INTEGER = ['.', ',', ...BLOCKED_KEY_BASE];
const NEUTRAL_FOOTER_MESSAGE = 'Indique al menos 1 artículo para devolver.';
const MERMA_LOCKED_TITLE = 'Unidades aún en tienda: solo aplica reingreso';

function maxQtyForField(item, field) {
  const delivered = Number(item?.availableDeliveredQuantity) || 0;
  if (field === 'merma') return delivered;
  return delivered + (Number(item?.availableCustodyQuantity) || 0);
}

function toQtyInputValue(rawValue, allowsDecimals) {
  if (!allowsDecimals) return String(rawValue ?? '');
  return String(rawValue ?? '').replace('.', ',');
}

export default function RegisterReturnModal({
  isOpen,
  onClose,
  saleId,
  claimContext = null,
  onCompleted,
  onStartExchange,
}) {
  const { user } = useAuth();
  const { mode: monetaryMode } = useMonetaryProfile();
  const authCtx = useOptionalAuthorization();
  const role = normalizeRole(user?.role);
  const isCashier = role === 'Cashier';
  const fieldId = useId();
  const attemptHolderRef = useRef(null);
  const submitLockRef = useRef(false);
  if (!attemptHolderRef.current) {
    attemptHolderRef.current = createIdempotentAttemptHolder();
  }
  const startWait = authCtx?.startWait;

  const [saleData, setSaleData] = useState(null);
  const [qtys, setQtys] = useState({});
  const [reasonCategory, setReasonCategory] = useState(0);
  const [resolutionType, setResolutionType] = useState(RETURN_RESOLUTION_TYPES.StoreCredit);
  const [notes, setNotes] = useState('');
  const [reassignedCustomer, setReassignedCustomer] = useState(null);
  const [isCustomerPickerOpen, setIsCustomerPickerOpen] = useState(false);
  const [isExhaustedOpen, setIsExhaustedOpen] = useState(false);

  const [preview, setPreview] = useState(null);
  const [loading, setLoading] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState(null);

  useEffect(() => {
    if (!isOpen || !saleId) return;
    let cancelled = false;
    setLoading(true);
    setError(null);
    setSaleData(null);
    setPreview(null);
    setReassignedCustomer(null);
    setNotes('');
    setReasonCategory(0);
    setResolutionType(RETURN_RESOLUTION_TYPES.StoreCredit);
    setIsExhaustedOpen(false);

    getReturnableSale(saleId)
      .then((data) => {
        if (cancelled) return;
        setSaleData(data);
        const init = {};
        for (const item of data?.items || []) {
          init[item.originalOrderItemId] = { reingreso: '0', merma: '0' };
        }
        setQtys(init);
        if (data && !data.isEligible && data.ineligibilityReason) {
          setError(data.ineligibilityReason);
        }
      })
      .catch((err) => {
        if (!cancelled) setError(err?.message || 'No se pudo cargar la factura para devolución.');
      })
      .finally(() => {
        if (!cancelled) setLoading(false);
      });

    return () => { cancelled = true; };
  }, [isOpen, saleId]);

  // S12: la clave se limpia solo al cerrar/descartar el modal o tras un 2xx confirmado.
  useEffect(() => {
    if (!isOpen) {
      attemptHolderRef.current.reset();
    }
  }, [isOpen]);

  const handleClose = () => {
    attemptHolderRef.current.reset();
    onClose?.();
  };

  const returnableItems = useMemo(
    () => (saleData?.items || []).filter((item) => !item.isCashAdvance),
    [saleData]
  );

  const { editable: editableItems, exhausted: exhaustedItems } = useMemo(
    () => partitionReturnableItems(returnableItems),
    [returnableItems]
  );

  // S7: con la factura cargada, el acordeón de agotados inicia expandido solo si no queda
  // nada elegible. Las listas dependen únicamente de `saleData`, así que un toggle manual
  // posterior no se revierte.
  useEffect(() => {
    if (!saleData) return;
    setIsExhaustedOpen(shouldExpandExhaustedByDefault(editableItems, exhaustedItems));
  }, [saleData, editableItems, exhaustedItems]);

  const parsedLines = useMemo(() => editableItems.map((item) => {
    const entry = qtys[item.originalOrderItemId] || EMPTY_QTY_ENTRY;
    const line = buildReturnLinePayload(item, entry.reingreso, entry.merma);
    const deliveredAvail = Number(item.availableDeliveredQuantity) || 0;
    const custodyAvail = Number(item.availableCustodyQuantity) || 0;
    return {
      ...item,
      allowsDecimals: isQtyDecimalAllowed(item),
      deliveredAvail,
      custodyAvail,
      totalAvail: deliveredAvail + custodyAvail,
      reingreso: line.reingreso,
      merma: line.merma,
      custodyReleased: line.custodyReleased,
      good: line.good,
      total: line.total,
      lineError: line.error,
      payload: line.payload,
      lineSubtotalBsS: Math.round(line.total * Number(item.originalUnitPriceBsS || 0) * 100) / 100,
    };
  }), [editableItems, qtys]);

  const selectedLines = useMemo(
    () => parsedLines.filter((line) => line.total > 0 && !line.lineError && line.payload),
    [parsedLines]
  );

  const selectedItemsPayload = useMemo(
    () => selectedLines.map((line) => line.payload),
    [selectedLines]
  );

  useEffect(() => {
    if (!isOpen || !saleData?.isEligible || selectedItemsPayload.length === 0) {
      setPreview(null);
      return;
    }
    const timer = setTimeout(() => {
      previewSalesReturn(saleId, {
        reassignCustomerId: reassignedCustomer?.id ?? null,
        resolutionType,
        items: selectedItemsPayload,
      })
        .then((res) => setPreview(res))
        .catch(() => {});
    }, 150);
    return () => clearTimeout(timer);
  }, [isOpen, saleId, saleData, selectedItemsPayload, reassignedCustomer, resolutionType]);

  const localSymbol = saleData?.localCurrencySymbol || 'Bs.S';
  const localTotalReturnedBsS = preview?.totalReturnedBsS
    ?? parsedLines.reduce((acc, l) => acc + l.lineSubtotalBsS, 0);
  const rate = Number(saleData?.originalExchangeRate || 1) || 1;
  const localTotalReturnedUsd = preview?.totalReturnedUsd ?? (Math.round((localTotalReturnedBsS / rate) * 10000) / 10000);
  const cxcReducedUsd = preview?.cxcDebtReducedUsd
    ?? (saleData?.hasOpenReceivable ? Math.min(localTotalReturnedUsd, Number(saleData.openDebtUsd || 0)) : 0);
  const availableCreditBsS = preview?.availableCreditBsS
    ?? (saleData?.hasOpenReceivable
      ? Math.max(0, Math.round((localTotalReturnedUsd - Number(saleData.openDebtUsd || 0)) * rate * 100) / 100)
      : localTotalReturnedBsS);

  const totalMerma = parsedLines.reduce((acc, l) => acc + l.merma, 0);
  const totalSelected = parsedLines.reduce((acc, l) => acc + l.total, 0);
  const selectedCount = selectedLines.length;
  const hasPositiveCredit = availableCreditBsS > 0.01;
  const isCxcOnly = totalSelected > 0 && !hasPositiveCredit && Boolean(saleData?.hasOpenReceivable);
  const requiresNotes = Number(reasonCategory) === 5 || totalMerma > 0;
  const isEffectiveGeneral = !reassignedCustomer && Boolean(saleData?.isGeneralCustomer);
  const needsRegisteredCustomer = hasPositiveCredit
    && resolutionType === RETURN_RESOLUTION_TYPES.StoreCredit
    && isEffectiveGeneral;
  const hasLineError = parsedLines.some((l) => Boolean(l.lineError));
  const isSingleMode = monetaryMode === MONETARY_MODE_SINGLE;
  const inputsDisabled = submitting || loading || !saleData?.isEligible;

  const validationError = useMemo(() => {
    if (!saleData) return null;
    if (!saleData.isEligible) return saleData.ineligibilityReason || 'Factura no elegible.';
    if (hasLineError) return parsedLines.find((l) => l.lineError)?.lineError;
    if (totalSelected <= 0) return NEUTRAL_FOOTER_MESSAGE;
    if (requiresNotes && !notes.trim()) return "La observación es obligatoria para merma o motivo 'Otro'.";
    if (needsRegisteredCustomer) return 'CLIENTE GENERAL no puede recibir Saldo a Favor. Cambie a Cambio por Mercancía o seleccione un cliente registrado.';
    return null;
  }, [saleData, hasLineError, parsedLines, totalSelected, requiresNotes, notes, needsRegisteredCustomer]);

  const footerState = useMemo(() => {
    if (error) return { tone: 'error', message: error };
    if (validationError && validationError !== NEUTRAL_FOOTER_MESSAGE) {
      return { tone: 'error', message: validationError };
    }
    if (selectedCount > 0) {
      return {
        tone: 'ok',
        message: `Listo para confirmar: ${selectedCount} de ${editableItems.length} artículo(s) · ${localSymbol} ${formatNumberEs(localTotalReturnedBsS)} históricos.`,
      };
    }
    return { tone: 'neutral', message: NEUTRAL_FOOTER_MESSAGE };
  }, [error, validationError, selectedCount, editableItems.length, localSymbol, localTotalReturnedBsS]);

  const setQtyField = (itemId, field, value) => {
    setQtys((prev) => ({
      ...prev,
      [itemId]: { ...(prev[itemId] || EMPTY_QTY_ENTRY), [field]: value },
    }));
  };

  const handleQtyInputChange = (item, field, rawValue) => {
    const allowsDecimals = isQtyDecimalAllowed(item);
    setQtyField(item.originalOrderItemId, field, sanitizeQtyInput(rawValue, allowsDecimals));
  };

  const handleQtyKeyDown = (allowsDecimals, event) => {
    const blocked = allowsDecimals ? BLOCKED_KEY_BASE : BLOCKED_KEY_INTEGER;
    if (blocked.includes(event.key)) event.preventDefault();
  };

  const handleQtyPaste = (item, field, event) => {
    event.preventDefault();
    const allowsDecimals = isQtyDecimalAllowed(item);
    const pasted = event.clipboardData?.getData('text') ?? '';
    setQtyField(item.originalOrderItemId, field, sanitizeQtyInput(pasted, allowsDecimals));
  };

  const handleQtyBlur = (item, field) => {
    const allowsDecimals = isQtyDecimalAllowed(item);
    const entry = qtys[item.originalOrderItemId] || EMPTY_QTY_ENTRY;
    const clamped = clampQty(
      parseQtyInput(entry[field], allowsDecimals),
      maxQtyForField(item, field),
      allowsDecimals
    );
    setQtyField(item.originalOrderItemId, field, String(clamped));
  };

  const stepQty = (item, field, direction) => {
    const allowsDecimals = isQtyDecimalAllowed(item);
    const entry = qtys[item.originalOrderItemId] || EMPTY_QTY_ENTRY;
    const next = clampQty(
      parseQtyInput(entry[field], allowsDecimals) + direction * stepForQty(allowsDecimals),
      maxQtyForField(item, field),
      allowsDecimals
    );
    setQtyField(item.originalOrderItemId, field, String(next));
  };

  const fillLineMax = (item) => {
    const allowsDecimals = isQtyDecimalAllowed(item);
    const totalAvail = maxQtyForField(item, 'reingreso');
    const max = clampQty(totalAvail, totalAvail, allowsDecimals);
    setQtys((prev) => ({
      ...prev,
      [item.originalOrderItemId]: { reingreso: String(max), merma: '0' },
    }));
  };

  const fillAllMax = () => {
    for (const item of editableItems) {
      if (Number(item.totalAvailableToReturnQuantity) > 0) fillLineMax(item);
    }
  };

  const clearAll = () => {
    const next = {};
    for (const item of saleData?.items || []) {
      next[item.originalOrderItemId] = { reingreso: '0', merma: '0' };
    }
    setQtys(next);
  };

  const handleSelectCustomer = (cust) => {
    setIsCustomerPickerOpen(false);
    if (!cust) return;
    if (cust.isDefault || cust.cedulaOrRif === 'V-00000000') {
      setError('Debe seleccionar o registrar un cliente distinto de CLIENTE GENERAL.');
      return;
    }
    setError(null);
    setReassignedCustomer(cust);
  };

  const handleConfirm = async () => {
    if (submitLockRef.current) return;
    submitLockRef.current = true;
    try {
      if (validationError || submitting || !saleData) return;
      const effectiveRes = isCxcOnly ? RETURN_RESOLUTION_TYPES.CxCDebtReductionOnly : resolutionType;

      if (effectiveRes === RETURN_RESOLUTION_TYPES.MerchandiseExchange && hasPositiveCredit) {
        onStartExchange?.({
          originalSaleId: saleData.saleId,
          originalInvoiceNumber: saleData.invoiceNumber,
          customerId: reassignedCustomer?.id ?? saleData.customerId ?? null,
          customerName: reassignedCustomer?.name ?? saleData.customerName ?? 'CLIENTE GENERAL',
          customerCedula: reassignedCustomer?.cedulaOrRif ?? saleData.customerCedula ?? 'V-00000000',
          isGeneralCustomer: isEffectiveGeneral,
          reassignCustomerId: reassignedCustomer?.id ?? null,
          reasonCategory: Number(reasonCategory),
          notes: notes.trim() || null,
          returnItems: selectedItemsPayload,
          availableCreditBsS,
          originalExchangeRate: rate,
          totalReturnedBsS: localTotalReturnedBsS,
          cxcDebtReducedUsd: cxcReducedUsd,
          claimContext,
        });
        handleClose();
        return;
      }

      setSubmitting(true);
      setError(null);
      try {
        // S12: la clave se congela ANTES del primer intento y el reintento autorizado
        // (incluido AuthorizationWaitModal.retryExecution) reutiliza exactamente la misma.
        const attemptSignature = JSON.stringify({
          kind: 'sales-return',
          saleId: saleData.saleId,
          resolutionType: effectiveRes,
          reasonCategory: Number(reasonCategory),
          notes: notes.trim() || null,
          reassignCustomerId: reassignedCustomer?.id ?? null,
          items: selectedItemsPayload,
        });
        const idempotencyKey = attemptHolderRef.current.getKey(attemptSignature);
        const attemptStartedAt = Date.now();

        const outcome = await executeSalesReturnWithAuthorization({
          saleId: saleData.saleId,
          payload: {
            resolutionType: effectiveRes,
            reasonCategory: Number(reasonCategory),
            notes: notes.trim() || null,
            reassignCustomerId: reassignedCustomer?.id ?? null,
            items: selectedItemsPayload,
          },
          requestOptions: {
            idempotencyKey,
            claimToken: claimContext?.claimToken ?? null,
            claimSession: claimContext?.sessionId ?? null,
            requireActiveClaim: Boolean(claimContext?.requireActiveClaim),
          },
          customerName: reassignedCustomer?.name ?? saleData.customerName,
          fallbackTotalBsS: localTotalReturnedBsS,
          startWait,
        });

        if (!outcome.ok) {
          // 13A.5 / S15: timeout o 422 con resultado incierto -> reconciliar contra los
          // registros del servidor antes de mostrar un error que invite a duplicar.
          if (isUncertainRequestError(outcome.error)) {
            try {
              const returns = await getReturnsForSale(saleData.saleId);
              const confirmed = findReturnConfirmedAfterAttempt(returns, attemptStartedAt);
              if (confirmed) {
                attemptHolderRef.current.reset();
                onCompleted?.(confirmed);
                return;
              }
            } catch (reconcileErr) {
              console.warn('[RegisterReturnModal] No se pudo reconciliar la devolución:', reconcileErr);
            }
          }
          setError(outcome.message || 'No se pudo registrar la devolución.');
          return;
        }

        attemptHolderRef.current.reset();
        onCompleted?.(outcome.result);
      } finally {
        setSubmitting(false);
      }
    } finally {
      submitLockRef.current = false;
    }
  };

  const invoiceLabel = saleData?.invoiceNumber
    ? `Factura N° ${String(saleData.invoiceNumber).padStart(6, '0')}`
    : `Venta N° ${saleId ?? '—'}`;
  const customerLabel = reassignedCustomer
    ? `${reassignedCustomer.name} (${reassignedCustomer.cedulaOrRif})`
    : (saleData?.customerName || 'Cargando...');
  const isExchangeCta = !isCxcOnly
    && resolutionType === RETURN_RESOLUTION_TYPES.MerchandiseExchange
    && hasPositiveCredit;
  const confirmDisabled = !saleData || Boolean(validationError) || loading || submitting;

  return (
    <>
      <Modal
        isOpen={isOpen}
        onClose={handleClose}
        hideHeader
        ariaLabel="Registrar devolución"
        maxWidth="920px"
        className="rr-modal"
      >
        <header className="rr-header">
          <div className="rr-header-lead">
            <span className="rr-icon-badge" aria-hidden="true">
              <RotateCcw size={18} />
            </span>
            <div className="rr-header-text">
              <h2 className="rr-title">Registrar devolución</h2>
              <div className="rr-meta-chips">
                <span className="rr-chip rr-chip--invoice">{invoiceLabel}</span>
                <span className="rr-chip rr-chip--client" title={customerLabel}>
                  {customerLabel}
                  {reassignedCustomer && (
                    <button
                      type="button"
                      className="rr-chip-action"
                      onClick={() => setReassignedCustomer(null)}
                      aria-label="Quitar cliente reasignado"
                    >
                      <X size={11} aria-hidden="true" />
                    </button>
                  )}
                </span>
                {!isSingleMode && (
                  <span className="rr-chip">Tasa factura: 1 $ = {formatNumberEs(rate)} Bs.S</span>
                )}
              </div>
            </div>
          </div>
          <div className="rr-header-actions">
            <button
              type="button"
              className="rr-ghost-btn"
              onClick={fillAllMax}
              disabled={loading || !saleData?.isEligible || submitting || editableItems.length === 0}
            >
              Devolver todo
            </button>
            {totalSelected > 0 ? (
              <button type="button" className="rr-ghost-btn" onClick={clearAll} disabled={submitting}>
                Limpiar
              </button>
            ) : null}
            <button
              type="button"
              className="modal-close-btn rr-close"
              onClick={handleClose}
              aria-label="Cerrar"
            >
              <X size={18} aria-hidden="true" />
            </button>
          </div>
        </header>

        <div className="rr-main">
          <section className="rr-table-card" aria-label="Artículos elegibles para devolución">
            <div className="rr-table-topbar">
              <div className="rr-table-heading">
                <h3 className="rr-table-title">Artículos elegibles</h3>
                <span className="rr-table-note">Precio histórico inmutable</span>
              </div>
              <span className="rr-count-pill" aria-live="polite">
                {selectedCount} de {editableItems.length} seleccionados
              </span>
            </div>

            <div className="rr-table-scroll">
              <table className="rr-table">
                <thead>
                  <tr>
                    <th scope="col">PRODUCTO / PRECIO HIST.</th>
                    <th scope="col" className="rr-col-num">DISP.</th>
                    <th scope="col" className="rr-col-qty">REINGRESO</th>
                    <th scope="col" className="rr-col-qty">MERMA</th>
                    <th scope="col" className="rr-col-num">SUBTOTAL HIST.</th>
                    <th scope="col" className="rr-col-action">ACCIÓN</th>
                  </tr>
                </thead>
                <tbody>
                  {loading ? (
                    <tr>
                      <td colSpan={6} className="rr-state-cell">
                        <div className="rr-loading">
                          <Loader2 size={16} className="animate-spin" aria-hidden="true" />
                          Cargando líneas retornables de la factura...
                        </div>
                      </td>
                    </tr>
                  ) : editableItems.length === 0 ? (
                    <tr>
                      <td colSpan={6} className="rr-state-cell">
                        <div className="rr-empty">No quedan artículos con disponibilidad para devolver.</div>
                      </td>
                    </tr>
                  ) : parsedLines.map((item) => {
                      const entry = qtys[item.originalOrderItemId] || EMPTY_QTY_ENTRY;
                      const isActive = item.total > 0;
                      const mermaLocked = item.deliveredAvail <= 0;
                      const lineErrorId = `${fieldId}-line-error-${item.originalOrderItemId}`;
                      return (
                        <tr key={item.originalOrderItemId} className={`rr-row${isActive ? ' rr-row--active' : ''}`}>
                          <td>
                            <div className="rr-product">
                              <span className="rr-product-name" title={item.productName}>{item.productName}</span>
                              <span className="rr-product-meta">
                                <span className="rr-price">
                                  {localSymbol} {formatNumberEs(Number(item.originalUnitPriceBsS || 0))}
                                </span>
                                {item.allowsDecimals && <span className="rr-unit-pill">Peso / Fracción</span>}
                                {item.custodyAvail > 0 && (
                                  <span className="rr-instore-tag">
                                    En tienda: {formatQtyDisplay(item.custodyAvail, item.allowsDecimals)}
                                  </span>
                                )}
                              </span>
                              {item.lineError && (
                                <span id={lineErrorId} className="rr-line-error">
                                  {item.lineError}
                                </span>
                              )}
                            </div>
                          </td>
                          <td className="rr-col-num">
                            <span className="rr-disp">{formatQtyDisplay(item.totalAvail, item.allowsDecimals)}</span>
                          </td>
                          <td className="rr-col-qty">
                            <div className="rr-qty-control">
                              <button
                                type="button"
                                className="rr-step-btn"
                                onClick={() => stepQty(item, 'reingreso', -1)}
                                disabled={inputsDisabled}
                                aria-label={`Disminuir reingreso de ${item.productName}`}
                              >
                                −
                              </button>
                              <input
                                id={`${fieldId}-reingreso-${item.originalOrderItemId}`}
                                type="text"
                                inputMode={item.allowsDecimals ? 'decimal' : 'numeric'}
                                step={item.allowsDecimals ? 'any' : '1'}
                                className={`rr-qty-input${item.lineError ? ' is-invalid' : ''}`}
                                value={toQtyInputValue(entry.reingreso, item.allowsDecimals)}
                                onChange={(e) => handleQtyInputChange(item, 'reingreso', e.target.value)}
                                onKeyDown={(e) => handleQtyKeyDown(item.allowsDecimals, e)}
                                onPaste={(e) => handleQtyPaste(item, 'reingreso', e)}
                                onBlur={() => handleQtyBlur(item, 'reingreso')}
                                disabled={inputsDisabled}
                                autoComplete="off"
                                aria-label={`Reingreso de ${item.productName}`}
                                aria-invalid={item.lineError ? 'true' : undefined}
                                aria-describedby={item.lineError ? lineErrorId : undefined}
                              />
                              <button
                                type="button"
                                className="rr-step-btn"
                                onClick={() => stepQty(item, 'reingreso', 1)}
                                disabled={inputsDisabled}
                                aria-label={`Aumentar reingreso de ${item.productName}`}
                              >
                                +
                              </button>
                            </div>
                          </td>
                          <td className="rr-col-qty">
                            <div
                              className="rr-qty-control"
                              title={mermaLocked ? MERMA_LOCKED_TITLE : undefined}
                            >
                              <button
                                type="button"
                                className="rr-step-btn"
                                onClick={() => stepQty(item, 'merma', -1)}
                                disabled={inputsDisabled || mermaLocked}
                                title={mermaLocked ? MERMA_LOCKED_TITLE : undefined}
                                aria-label={`Disminuir merma de ${item.productName}`}
                              >
                                −
                              </button>
                              <input
                                id={`${fieldId}-merma-${item.originalOrderItemId}`}
                                type="text"
                                inputMode={item.allowsDecimals ? 'decimal' : 'numeric'}
                                step={item.allowsDecimals ? 'any' : '1'}
                                className={`rr-qty-input${item.lineError ? ' is-invalid' : ''}`}
                                value={toQtyInputValue(entry.merma, item.allowsDecimals)}
                                onChange={(e) => handleQtyInputChange(item, 'merma', e.target.value)}
                                onKeyDown={(e) => handleQtyKeyDown(item.allowsDecimals, e)}
                                onPaste={(e) => handleQtyPaste(item, 'merma', e)}
                                onBlur={() => handleQtyBlur(item, 'merma')}
                                disabled={inputsDisabled || mermaLocked}
                                title={mermaLocked ? MERMA_LOCKED_TITLE : undefined}
                                autoComplete="off"
                                aria-label={`Merma de ${item.productName}`}
                                aria-invalid={item.lineError ? 'true' : undefined}
                                aria-describedby={item.lineError ? lineErrorId : undefined}
                              />
                              <button
                                type="button"
                                className="rr-step-btn"
                                onClick={() => stepQty(item, 'merma', 1)}
                                disabled={inputsDisabled || mermaLocked}
                                title={mermaLocked ? MERMA_LOCKED_TITLE : undefined}
                                aria-label={`Aumentar merma de ${item.productName}`}
                              >
                                +
                              </button>
                            </div>
                          </td>
                          <td className="rr-col-num">
                            <span className="rr-subtotal">
                              {localSymbol} {formatNumberEs(item.lineSubtotalBsS)}
                            </span>
                          </td>
                          <td className="rr-col-action">
                            <button
                              type="button"
                              className="rr-max-btn"
                              onClick={() => fillLineMax(item)}
                              disabled={inputsDisabled}
                            >
                              Máx
                            </button>
                          </td>
                        </tr>
                      );
                    })}
                </tbody>
              </table>
            </div>

            {exhaustedItems.length > 0 && (
              <div className="rr-exhausted">
                <button
                  type="button"
                  className={`rr-exhausted-toggle${isExhaustedOpen ? ' is-open' : ''}`}
                  onClick={() => setIsExhaustedOpen((open) => !open)}
                  aria-expanded={isExhaustedOpen}
                >
                  <span>Ya devueltos / sin disponible ({exhaustedItems.length})</span>
                  <span className="rr-exhausted-chevron" aria-hidden="true">▾</span>
                </button>
                {isExhaustedOpen && (
                  <div className="rr-exhausted-body">
                    {exhaustedItems.map((item) => (
                      <div className="rr-exhausted-row" key={item.originalOrderItemId}>
                        <span className="rr-exhausted-name" title={item.productName}>{item.productName}</span>
                        <span className="rr-exhausted-meta">
                          {localSymbol} {formatNumberEs(Number(item.originalUnitPriceBsS || 0))}
                        </span>
                        <span className="rr-exhausted-meta">DISP. 0</span>
                        <span className="rr-exhausted-status">Ya devuelto</span>
                      </div>
                    ))}
                  </div>
                )}
              </div>
            )}
          </section>

          <section className="rr-kpis" aria-label="Resumen de la devolución">
            <div className="rr-kpi">
              <span className="rr-kpi-label">TOTAL DEVUELTO HISTÓRICO</span>
              <span className="rr-kpi-value">
                {localSymbol} {formatNumberEs(localTotalReturnedBsS)}
              </span>
            </div>
            <div className={`rr-kpi rr-kpi--cxc${cxcReducedUsd > 0 ? ' is-positive' : ''}`}>
              <span className="rr-kpi-label">ABONADO A DEUDA CxC</span>
              <span className="rr-kpi-value">$ {formatNumberEs(cxcReducedUsd)}</span>
            </div>
            <div className={`rr-kpi rr-kpi--credit${availableCreditBsS > 0 ? ' is-positive' : ''}`}>
              <span className="rr-kpi-label">CRÉDITO NETO DISPONIBLE</span>
              <span className="rr-kpi-value">
                {localSymbol} {formatNumberEs(availableCreditBsS)}
              </span>
            </div>
          </section>

          <section className="rr-reason-strip">
            <div className="rr-field">
              <label className="rr-field-label" htmlFor={`${fieldId}-reason`}>
                Motivo de devolución <span className="rr-required">*</span>
              </label>
              <select
                id={`${fieldId}-reason`}
                className="rr-input"
                value={reasonCategory}
                onChange={(e) => setReasonCategory(Number(e.target.value))}
                disabled={submitting}
              >
                {RETURN_REASON_OPTIONS.map((opt) => (
                  <option key={opt.value} value={opt.value}>{opt.label}</option>
                ))}
              </select>
              {hasPositiveCredit ? (
                <>
                  <label className="rr-field-label" htmlFor={`${fieldId}-resolution`}>
                    Resolución (cero efectivo)
                  </label>
                  <select
                    id={`${fieldId}-resolution`}
                    className="rr-input"
                    value={resolutionType}
                    onChange={(e) => setResolutionType(Number(e.target.value))}
                    disabled={submitting}
                  >
                    <option value={RETURN_RESOLUTION_TYPES.StoreCredit}>Acreditar a Saldo a Favor (Bs.S)</option>
                    <option value={RETURN_RESOLUTION_TYPES.MerchandiseExchange}>Cambio por Mercancía</option>
                  </select>
                </>
              ) : isCxcOnly ? (
                <p className="rr-hint">Imputación íntegra contra la deuda CxC abierta (sin saldo excedente).</p>
              ) : null}
            </div>

            <div className="rr-field">
              <div className="rr-field-head">
                <label className="rr-field-label" htmlFor={`${fieldId}-notes`}>
                  Observaciones
                </label>
                <span className="rr-optional-pill">{requiresNotes ? 'Obligatoria' : 'Opcional'}</span>
              </div>
              <textarea
                id={`${fieldId}-notes`}
                className="rr-input rr-textarea"
                rows={2}
                value={notes}
                onChange={(e) => setNotes(e.target.value)}
                disabled={submitting}
                placeholder={requiresNotes ? 'Detalle obligatorio por merma o motivo Otro...' : 'Detalle opcional de auditoría'}
              />
            </div>

            {needsRegisteredCustomer && (
              <div className="rr-inline-alert">
                <span>
                  <strong>CLIENTE GENERAL</strong> no puede acumular Saldo a Favor. Cambie a Cambio por Mercancía o asigne un cliente registrado.
                </span>
                <button
                  type="button"
                  className="rr-inline-btn"
                  onClick={() => setIsCustomerPickerOpen(true)}
                >
                  <UserPlus size={13} aria-hidden="true" /> Seleccionar / Crear Cliente
                </button>
              </div>
            )}
          </section>
        </div>

        <footer className="rr-footer">
          <div className="rr-footer-state">
            <p
              className={`rr-status rr-status--${footerState.tone}`}
              role={footerState.tone === 'error' ? 'alert' : 'status'}
              title={footerState.message}
            >
              <span className="rr-status-dot" aria-hidden="true" />
              <span className="rr-status-text">{footerState.message}</span>
            </p>
            {isCashier && (
              <p className="rr-auth-note">
                <KeyRound size={11} aria-hidden="true" /> Como Cajero, al confirmar se solicitará autorización en tiempo real de un Supervisor o Administrador.
              </p>
            )}
          </div>
          <div className="rr-footer-actions">
            <button
              type="button"
              className="rr-btn rr-btn--cancel"
              onClick={handleClose}
              disabled={submitting}
            >
              Cancelar
            </button>
            <button
              type="button"
              className="rr-btn rr-btn--primary"
              disabled={confirmDisabled}
              onClick={handleConfirm}
              title={confirmDisabled && validationError ? validationError : undefined}
            >
              {submitting ? (
                <>
                  <Loader2 size={15} className="animate-spin" aria-hidden="true" /> Procesando...
                </>
              ) : (
                isExchangeCta ? 'Ir al POS para Cambio →' : 'Confirmar devolución'
              )}
            </button>
          </div>
        </footer>
      </Modal>

      <CustomerModal
        isOpen={isCustomerPickerOpen}
        onClose={() => setIsCustomerPickerOpen(false)}
        onSelectCustomer={handleSelectCustomer}
      />
    </>
  );
}
