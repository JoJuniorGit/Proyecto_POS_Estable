import { useEffect, useMemo, useRef, useState } from 'react';
import { KeyRound, Loader2, RotateCcw, UserPlus } from 'lucide-react';
import Modal from '../ui/Modal';
import CustomerModal from '../pos/CustomerModal';
import { useAuth } from '../../context/AuthContext';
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
import './salesReturns.css';

function parseQty(raw, allowFraction) {
  const normalized = String(raw ?? '').trim().replace(',', '.');
  if (!normalized) return 0;
  const n = Number(normalized);
  if (!Number.isFinite(n) || n < 0) return 0;
  return allowFraction ? Math.round(n * 1000) / 1000 : Math.trunc(n);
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
  const authCtx = useOptionalAuthorization();
  const role = normalizeRole(user?.role);
  const isCashier = role === 'Cashier';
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

  const [preview, setPreview] = useState(null);
  const [loading, setLoading] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState(null);

  useEffect(() => {
    if (!isOpen || !saleId) return;
    let cancelled = false;
    setLoading(true);
    setError(null);
    setPreview(null);
    setReassignedCustomer(null);
    setNotes('');
    setReasonCategory(0);
    setResolutionType(RETURN_RESOLUTION_TYPES.StoreCredit);

    getReturnableSale(saleId)
      .then((data) => {
        if (cancelled) return;
        setSaleData(data);
        const init = {};
        for (const item of data?.items || []) {
          init[item.originalOrderItemId] = { good: '0', damaged: '0', custody: '0' };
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

  const parsedLines = useMemo(() => {
    if (!saleData?.items) return [];
    return saleData.items
      .filter((item) => !item.isCashAdvance)
      .map((item) => {
        const entry = qtys[item.originalOrderItemId] || { good: '0', damaged: '0', custody: '0' };
        const good = parseQty(entry.good, item.isFractional);
        const damaged = parseQty(entry.damaged, item.isFractional);
        const custody = parseQty(entry.custody, item.isFractional);
        const total = good + damaged + custody;
        let lineError = null;
        if (custody > Number(item.availableCustodyQuantity || 0) + 0.0005) {
          lineError = `Custodia supera lo pendiente (${item.availableCustodyQuantity}).`;
        } else if (good + damaged > Number(item.availableDeliveredQuantity || 0) + 0.0005) {
          lineError = `Entregado + merma supera lo disponible (${item.availableDeliveredQuantity}).`;
        }
        return {
          ...item,
          good,
          damaged,
          custody,
          total,
          lineError,
          lineSubtotalBsS: Math.round(total * Number(item.originalUnitPriceBsS || 0) * 100) / 100,
        };
      });
  }, [saleData, qtys]);

  const selectedItemsPayload = useMemo(() => parsedLines
    .filter((l) => l.total > 0 && !l.lineError)
    .map((l) => ({
      originalOrderItemId: l.originalOrderItemId,
      goodConditionQty: l.good,
      damagedMermaQty: l.damaged,
      custodyReleasedQty: l.custody,
    })), [parsedLines]);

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

  const totalMerma = parsedLines.reduce((acc, l) => acc + l.damaged, 0);
  const totalSelected = parsedLines.reduce((acc, l) => acc + l.total, 0);
  const hasPositiveCredit = availableCreditBsS > 0.01;
  const isCxcOnly = totalSelected > 0 && !hasPositiveCredit && Boolean(saleData?.hasOpenReceivable);
  const requiresNotes = Number(reasonCategory) === 5 || totalMerma > 0;
  const isEffectiveGeneral = !reassignedCustomer && Boolean(saleData?.isGeneralCustomer);
  const needsRegisteredCustomer = hasPositiveCredit
    && resolutionType === RETURN_RESOLUTION_TYPES.StoreCredit
    && isEffectiveGeneral;
  const hasLineError = parsedLines.some((l) => Boolean(l.lineError));

  const validationError = useMemo(() => {
    if (!saleData) return null;
    if (!saleData.isEligible) return saleData.ineligibilityReason || 'Factura no elegible.';
    if (hasLineError) return parsedLines.find((l) => l.lineError)?.lineError;
    if (totalSelected <= 0) return 'Indique al menos 1 artículo para devolver.';
    if (requiresNotes && !notes.trim()) return "La observación es obligatoria para merma o motivo 'Otro'.";
    if (needsRegisteredCustomer) return 'CLIENTE GENERAL no puede recibir Saldo a Favor. Cambie a Cambio por Mercancía o seleccione un cliente registrado.';
    return null;
  }, [saleData, hasLineError, parsedLines, totalSelected, requiresNotes, notes, needsRegisteredCustomer]);

  const handleQtyChange = (itemId, field, value) => {
    setQtys((prev) => ({
      ...prev,
      [itemId]: { ...(prev[itemId] || { good: '0', damaged: '0', custody: '0' }), [field]: value },
    }));
  };

  const fillLineMax = (item) => {
    handleQtyChange(item.originalOrderItemId, 'good', String(item.availableDeliveredQuantity || 0));
    handleQtyChange(item.originalOrderItemId, 'damaged', '0');
    handleQtyChange(item.originalOrderItemId, 'custody', String(item.availableCustodyQuantity || 0));
  };

  const fillAllMax = () => {
    for (const item of parsedLines) {
      if (item.totalAvailableToReturnQuantity > 0) fillLineMax(item);
    }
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

  return (
    <>
      <Modal
        isOpen={isOpen}
        onClose={handleClose}
        hideHeader
        maxWidth="880px"
      >
        <div className="sr-modal-shell">
          <div className="sr-header">
            <div className="sr-header-meta">
              <h2 className="sr-title">
                <RotateCcw size={18} />
                {saleData?.invoiceNumber
                  ? `Registrar Devolución · Factura N° ${String(saleData.invoiceNumber).padStart(6, '0')}`
                  : `Registrar Devolución · Venta #${saleId}`}
              </h2>
              <p className="sr-subtitle">
                {reassignedCustomer
                  ? `Reasignado: ${reassignedCustomer.name} (${reassignedCustomer.cedulaOrRif})`
                  : `${saleData?.customerName || 'Cargando...'} · Tasa factura: 1 $ = ${rate.toFixed(2)} Bs.S`}
              </p>
            </div>
            <button type="button" className="btn btn-outline btn-sm" onClick={fillAllMax} disabled={loading || !saleData?.isEligible}>
              Devolver Todo (Máx)
            </button>
          </div>

          <div className="sr-body">
            {loading && (
              <div className="sr-banner sr-banner--info">
                <span><Loader2 size={15} className="animate-spin inline" /> Cargando líneas retornables de la factura...</span>
              </div>
            )}

            {parsedLines.some((l) => Number(l.availableCustodyQuantity) > 0) && (
              <div className="sr-banner sr-banner--info">
                <span>Esta factura tiene mercancía en Custodia (Retiros Pendientes). Puede liberarla en la columna Custodia (sin merma).</span>
              </div>
            )}

            <div className="sr-card">
              <p className="sr-card-label">Artículos elegibles (valor histórico inmutable)</p>
              {parsedLines.map((item) => (
                <div className="sr-line-card" key={item.originalOrderItemId}>
                  <div className="sr-line-info">
                    <span className="sr-line-name">{item.productName}</span>
                    <span className="sr-line-meta">
                      Bs.S {Number(item.originalUnitPriceBsS || 0).toFixed(2)} · Disp. entregada: {item.availableDeliveredQuantity}
                      {Number(item.availableCustodyQuantity) > 0 ? ` · Custodia: ${item.availableCustodyQuantity}` : ''}
                    </span>
                    {item.lineError && <span className="text-danger text-xs font-bold">{item.lineError}</span>}
                  </div>

                  <div className="sr-qty-field">
                    <label>Reingreso (+)</label>
                    <input
                      type="number"
                      min="0"
                      step={item.isFractional ? '0.01' : '1'}
                      disabled={Number(item.availableDeliveredQuantity) <= 0}
                      className="sr-qty-input"
                      value={qtys[item.originalOrderItemId]?.good ?? '0'}
                      onChange={(e) => handleQtyChange(item.originalOrderItemId, 'good', e.target.value)}
                    />
                  </div>

                  <div className="sr-qty-field is-merma">
                    <label>Merma (0)</label>
                    <input
                      type="number"
                      min="0"
                      step={item.isFractional ? '0.01' : '1'}
                      disabled={Number(item.availableDeliveredQuantity) <= 0}
                      className="sr-qty-input"
                      value={qtys[item.originalOrderItemId]?.damaged ?? '0'}
                      onChange={(e) => handleQtyChange(item.originalOrderItemId, 'damaged', e.target.value)}
                    />
                  </div>

                  <div className="sr-qty-field is-custody">
                    <label>Custodia (-)</label>
                    <input
                      type="number"
                      min="0"
                      step={item.isFractional ? '0.01' : '1'}
                      disabled={Number(item.availableCustodyQuantity) <= 0}
                      className="sr-qty-input"
                      value={qtys[item.originalOrderItemId]?.custody ?? '0'}
                      onChange={(e) => handleQtyChange(item.originalOrderItemId, 'custody', e.target.value)}
                    />
                  </div>

                  <div className="text-right font-bold" style={{ fontSize: '13.5px' }}>
                    Bs.S {item.lineSubtotalBsS.toFixed(2)}
                  </div>

                  <button
                    type="button"
                    className="btn btn-outline btn-sm"
                    disabled={item.totalAvailableToReturnQuantity <= 0}
                    onClick={() => fillLineMax(item)}
                  >
                    Máx
                  </button>
                </div>
              ))}
            </div>

            <div className="sr-kpi-strip">
              <div className="sr-kpi-box">
                <div className="sr-kpi-label">Total devuelto histórico</div>
                <div className="sr-kpi-value">Bs.S {Number(localTotalReturnedBsS).toFixed(2)}</div>
              </div>
              <div className="sr-kpi-box is-cxc">
                <div className="sr-kpi-label">Abonado a deuda CxC</div>
                <div className="sr-kpi-value">$ {Number(cxcReducedUsd).toFixed(2)}</div>
              </div>
              <div className="sr-kpi-box is-credit">
                <div className="sr-kpi-label">Crédito neto (solo Bs.S)</div>
                <div className="sr-kpi-value">Bs.S {Number(availableCreditBsS).toFixed(2)}</div>
              </div>
            </div>

            <div className="sr-card">
              <div className="form-grid" style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(220px, 1fr))', gap: '12px' }}>
                <div className="form-group" style={{ marginBottom: 0 }}>
                  <label className="form-label">Motivo de devolución</label>
                  <select className="form-input" value={reasonCategory} onChange={(e) => setReasonCategory(Number(e.target.value))}>
                    {RETURN_REASON_OPTIONS.map((opt) => (
                      <option key={opt.value} value={opt.value}>{opt.label}</option>
                    ))}
                  </select>
                </div>

                {hasPositiveCredit ? (
                  <div className="form-group" style={{ marginBottom: 0 }}>
                    <label className="form-label">Resolución (Cero efectivo)</label>
                    <select className="form-input" value={resolutionType} onChange={(e) => setResolutionType(Number(e.target.value))}>
                      <option value={RETURN_RESOLUTION_TYPES.StoreCredit}>Acreditar a Saldo a Favor (Bs.S)</option>
                      <option value={RETURN_RESOLUTION_TYPES.MerchandiseExchange}>Cambio por Mercancía</option>
                    </select>
                  </div>
                ) : isCxcOnly ? (
                  <div className="sr-banner sr-banner--info">
                    <span>Imputación íntegra contra la deuda CxC abierta (sin saldo excedente).</span>
                  </div>
                ) : null}
              </div>

              <div className="form-group mt-3" style={{ marginBottom: 0 }}>
                <label className="form-label">
                  Observaciones {requiresNotes ? '(obligatoria)' : '(opcional)'}
                </label>
                <textarea
                  className="form-input"
                  rows={2}
                  value={notes}
                  onChange={(e) => setNotes(e.target.value)}
                  placeholder={requiresNotes ? 'Detalle obligatorio por merma o motivo Otro...' : 'Detalle opcional de auditoría'}
                />
              </div>
            </div>

            {needsRegisteredCustomer && (
              <div className="sr-banner sr-banner--warn">
                <span>
                  <strong>CLIENTE GENERAL</strong> no puede acumular Saldo a Favor. Cambie a Cambio por Mercancía o asigne un cliente registrado.
                </span>
                <button type="button" className="btn btn-primary btn-sm" onClick={() => setIsCustomerPickerOpen(true)}>
                  <UserPlus size={14} /> Seleccionar / Crear Cliente
                </button>
              </div>
            )}

            {reassignedCustomer && (
              <div className="sr-banner sr-banner--info">
                <span>Beneficiario de Nota de Crédito: <strong>{reassignedCustomer.name}</strong> ({reassignedCustomer.cedulaOrRif})</span>
                <button type="button" className="btn btn-outline btn-sm" onClick={() => setReassignedCustomer(null)}>Quitar</button>
              </div>
            )}

            {isCashier && (
              <div className="sr-banner sr-banner--auth">
                <span><KeyRound size={14} className="inline" /> Como Cajero, al confirmar se solicitará autorización en tiempo real de un Supervisor o Administrador.</span>
              </div>
            )}

            {(error || validationError) && (
              <div className="alert alert-danger" style={{ marginBottom: 0 }}>{error || validationError}</div>
            )}
          </div>

          <div className="sr-footer">
            <div className="sr-footer-actions">
              <button type="button" className="btn btn-outline" onClick={handleClose} disabled={submitting}>Cancelar</button>
              <button
                type="button"
                className="btn btn-primary"
                disabled={Boolean(validationError) || loading || submitting}
                onClick={handleConfirm}
              >
                {submitting
                  ? <><Loader2 size={15} className="animate-spin" /> Procesando...</>
                  : (!isCxcOnly && resolutionType === RETURN_RESOLUTION_TYPES.MerchandiseExchange && hasPositiveCredit
                    ? 'Ir al POS para Cambio →'
                    : 'Confirmar Devolución')}
              </button>
            </div>
          </div>
        </div>
      </Modal>

      <CustomerModal
        isOpen={isCustomerPickerOpen}
        onClose={() => setIsCustomerPickerOpen(false)}
        onSelectCustomer={handleSelectCustomer}
      />
    </>
  );
}
