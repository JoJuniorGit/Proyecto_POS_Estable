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
import { getActivePaymentMethods } from '../../services/paymentApi';
import { createIdempotentAttemptHolder } from '../../utils/idempotency.js';
import { isUncertainRequestError } from '../../services/api';
import { formatNumberEs } from '../../utils/formatters';
import {
  normalizePaymentReference,
  sanitizePaymentReferenceInput,
  validatePaymentReference,
} from '../../utils/paymentReference';
import { roundBs, roundUsd4 } from '../../utils/money';
import { MONETARY_MODE_SINGLE } from '../../utils/monetaryProfile';
import {
  buildReturnLinePayloadParts,
  buildReturnRows,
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

const EMPTY_QTY_ENTRY = Object.freeze({ reingreso: '0', merma: '0', custody: '0' });
const BLOCKED_KEY_BASE = ['e', 'E', '-', '+'];
const BLOCKED_KEY_INTEGER = ['.', ',', ...BLOCKED_KEY_BASE];
const NEUTRAL_FOOTER_MESSAGE = 'Indique al menos 1 artículo para devolver.';
const MERMA_LOCKED_TITLE = 'No aplica merma a mercancía en custodia';

/**
 * Equivalente en moneda local del abono a CxC: la deuda se reduce en USD y se presenta a la
 * tasa congelada de la factura (nunca la tasa del día). Redondeo comercial a 2 decimales.
 */
export function computeCxcReducedBsS(cxcReducedUsd, rate) {
  const usd = Number(cxcReducedUsd) || 0;
  const appliedRate = Number(rate) || 0;
  if (usd <= 0 || appliedRate <= 0) return 0;
  return roundBs(usd * appliedRate);
}

/**
 * Tope reembolsable/acreditable en ventas históricas pagadas bajo el nominal: solo aplica
 * cuando el servidor informa una brecha real (`unpaidSettlementShortfallBsS > 0`). El
 * equivalente USD se calcula siempre con la tasa congelada de la factura.
 */
export function resolveRefundableCapSummary(preview, rate) {
  if (!preview) return null;
  const unpaidSettlementShortfallBsS = roundBs(Math.max(0, Number(preview.unpaidSettlementShortfallBsS) || 0));
  if (unpaidSettlementShortfallBsS <= 0) return null;
  const refundableCapBsS = roundBs(Math.max(0, Number(preview.refundableCapBsS) || 0));
  const appliedRate = Number(rate ?? preview.originalExchangeRate) || 0;
  const toHistoricalUsd = (bsS) => (appliedRate > 0 ? roundUsd4(bsS / appliedRate) : 0);
  return {
    refundableCapBsS,
    unpaidSettlementShortfallBsS,
    refundableCapUsd: toHistoricalUsd(refundableCapBsS),
    unpaidSettlementShortfallUsd: toHistoricalUsd(unpaidSettlementShortfallBsS),
  };
}

/**
 * Wave 2 Money Refund gate (S1/S8): "Devolución de dinero" is offered only for 100%-paid
 * sales. The server flag wins when present; a pending debt always hides it.
 */
export function canRefundMoneyForSale(sale) {
  if (!sale) return false;
  const openDebtUsd = Number(sale.openDebtUsd ?? 0) || 0;
  if (openDebtUsd > 0) return false;
  if (sale.canRefundMoney != null) return sale.canRefundMoney === true;
  return true;
}

export function showMoneyRefundDebtNote(sale) {
  return Boolean(sale) && (Number(sale.openDebtUsd ?? 0) || 0) > 0;
}

/**
 * Payout selector source (S5/S13/S17): strictly active methods that keep the existing
 * allowsRefundPayout guard AND are not disabled for refunds. A missing allowForRefund means
 * true (entity default); an explicit false always excludes. Cash operations locked drops
 * physical cash methods.
 */
export function filterRefundPayoutMethods(methods, { cashOperationsLocked = false } = {}) {
  if (!Array.isArray(methods)) return [];
  return methods.filter((method) => (
    method?.allowsRefundPayout === true
    && method.isActive !== false
    && method.allowForRefund !== false
    && (!cashOperationsLocked || method.isCash !== true)
  ));
}

/**
 * Client-side payout gate (S5/S7): a money refund needs a payout method, and the bank
 * reference is mandatory only when the selected method requires it.
 */
export function validateRefundPayout({ resolutionType, selectedMethod, referenceNumber } = {}) {
  if (Number(resolutionType) !== RETURN_RESOLUTION_TYPES.MoneyRefund) return null;
  if (!selectedMethod) return 'Seleccione un método de devolución de dinero.';
  return validatePaymentReference(selectedMethod, referenceNumber);
}

export function refundPayoutKind(method) {
  if (!method) return '';
  return method.isCash ? 'Efectivo' : 'Método electrónico';
}

export function refundPayoutStatus(method) {
  if (!method) return '';
  return method.isCash
    ? 'Egreso físico de caja'
    : 'Registro electrónico en turno · no afecta efectivo en caja';
}


function rowQuantity(entry, origin, allowsDecimals) {
  if (origin === 'custody') return parseQtyInput(entry.custody, allowsDecimals);
  return parseQtyInput(entry.reingreso, allowsDecimals) + parseQtyInput(entry.merma, allowsDecimals);
}

function maxQtyForField(item, field, entry = EMPTY_QTY_ENTRY) {
  const delivered = Number(item?.availableDeliveredQuantity ?? item?.deliveredAvailableQty) || 0;
  const custody = Number(item?.availableCustodyQuantity ?? item?.custodyAvailableQty) || 0;
  if (field === 'merma') {
    return Math.max(0, delivered - parseQtyInput(entry.reingreso, isQtyDecimalAllowed(item)));
  }
  if (field === 'custody') return custody;
  return Math.max(0, delivered - parseQtyInput(entry.merma, isQtyDecimalAllowed(item)));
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
  cashOperationsLocked = false,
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
  // Wave 2 Money Refund: payout methods strictly flagged allowsRefundPayout (S5) and allowForRefund (S13).
  const [refundPayoutMethods, setRefundPayoutMethods] = useState([]);
  const [refundPayoutMethodId, setRefundPayoutMethodId] = useState(null);
  const [refundReferenceNumber, setRefundReferenceNumber] = useState('');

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
    setRefundPayoutMethodId(null);
    setRefundReferenceNumber('');

    getReturnableSale(saleId)
      .then((data) => {
        if (cancelled) return;
        setSaleData(data);
        const init = {};
        for (const item of data?.items || []) {
          init[item.originalOrderItemId] = { reingreso: '0', merma: '0', custody: '0' };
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

  // Wave 2 Money Refund: active payout methods via the existing payment-methods service,
  // filtered strictly to allowsRefundPayout (S17) and allowForRefund (S13). A load failure
  // leaves the money-refund option without methods; validation then blocks only that resolution.
  useEffect(() => {
    if (!isOpen || !saleId) return;
    let cancelled = false;
    getActivePaymentMethods()
      .then((methods) => {
        if (cancelled) return;
        const payoutMethods = filterRefundPayoutMethods(methods, { cashOperationsLocked });
        setRefundPayoutMethods(payoutMethods);
        const preferred = payoutMethods.find((method) => method.isCash) || payoutMethods[0] || null;
        setRefundPayoutMethodId((prev) => {
          if (prev != null && payoutMethods.some((method) => method.id === prev)) return prev;
          return preferred?.id ?? null;
        });
      })
      .catch(() => {
        if (!cancelled) setRefundPayoutMethods([]);
      });
    return () => { cancelled = true; };
  }, [isOpen, saleId, cashOperationsLocked]);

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
    const line = buildReturnLinePayloadParts(item, entry);
    const deliveredAvail = Number(item.availableDeliveredQuantity ?? item.deliveredAvailableQty) || 0;
    const custodyAvail = Number(item.availableCustodyQuantity ?? item.custodyAvailableQty) || 0;
    return {
      ...item,
      allowsDecimals: isQtyDecimalAllowed(item),
      deliveredAvail,
      custodyAvail,
      totalAvail: deliveredAvail + custodyAvail,
      good: line.good,
      merma: line.merma,
      custody: line.custody,
      total: line.total,
      lineError: line.error,
      payload: line.payload,
      lineSubtotalBsS: roundBs(line.total * Number(item.originalUnitPriceBsS || 0)),
    };
  }), [editableItems, qtys]);

  const displayRows = useMemo(() => buildReturnRows(editableItems), [editableItems]);
  const parsedByItem = useMemo(
    () => new Map(parsedLines.map((line) => [line.originalOrderItemId, line])),
    [parsedLines]
  );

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
        ...(resolutionType === RETURN_RESOLUTION_TYPES.MoneyRefund
          ? {
              refundPayoutMethodId: refundPayoutMethodId ?? null,
              refundReferenceNumber: normalizePaymentReference(refundReferenceNumber) || null,
            }
          : {}),
      })
        .then((res) => setPreview(res))
        .catch(() => {});
    }, 150);
    return () => clearTimeout(timer);
  }, [isOpen, saleId, saleData, selectedItemsPayload, reassignedCustomer, resolutionType, refundPayoutMethodId, refundReferenceNumber]);

  const localSymbol = saleData?.localCurrencySymbol || 'Bs.S';
  const localTotalReturnedBsS = preview?.totalReturnedBsS
    ?? parsedLines.reduce((acc, l) => acc + l.lineSubtotalBsS, 0);
  const rate = Number(saleData?.originalExchangeRate || 1) || 1;
  const localTotalReturnedUsd = preview?.totalReturnedUsd ?? roundUsd4(localTotalReturnedBsS / rate);
  const cxcReducedUsd = preview?.cxcDebtReducedUsd
    ?? (saleData?.hasOpenReceivable ? Math.min(localTotalReturnedUsd, Number(saleData.openDebtUsd || 0)) : 0);
  const cxcReducedBsS = computeCxcReducedBsS(cxcReducedUsd, rate);
  // El KPI de CxC solo tiene sentido para ventas a crédito con deuda abierta (o con abono real).
  const showCxcKpi = Boolean(saleData?.hasOpenReceivable) || cxcReducedUsd > 0.005;
  const availableCreditBsS = preview?.availableCreditBsS
    ?? (saleData?.hasOpenReceivable
      ? Math.max(0, roundBs((localTotalReturnedUsd - Number(saleData.openDebtUsd || 0)) * rate))
      : localTotalReturnedBsS);

  const totalMerma = parsedLines.reduce((acc, l) => acc + l.merma, 0);
  const totalGood = parsedLines.reduce((acc, l) => acc + l.good, 0);
  const totalCustody = parsedLines.reduce((acc, l) => acc + l.custody, 0);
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
  // Wave 2 Money Refund (S1/S8): server flag with open-debt fallback, identical across
  // History, PendingPickups and CreditReceivables entry points (single modal).
  const canRefundMoney = canRefundMoneyForSale(saleData);
  const showDebtNote = showMoneyRefundDebtNote(saleData);
  const selectedRefundPayoutMethod = refundPayoutMethods.find(
    (method) => method.id === refundPayoutMethodId
  ) || null;
  const isMoneyRefund = resolutionType === RETURN_RESOLUTION_TYPES.MoneyRefund;
  const trimmedRefundReference = normalizePaymentReference(refundReferenceNumber);
  const refundPreviewBsS = preview?.refundedLocal ?? preview?.eligibleCashRefundBsS ?? null;
  const refundPreviewUsd = preview?.refundedUsd ?? preview?.eligibleCashRefundUsd ?? null;
  const refundableCapSummary = resolveRefundableCapSummary(preview, rate);

  const payoutValidationError = validateRefundPayout({
    resolutionType,
    selectedMethod: selectedRefundPayoutMethod,
    referenceNumber: refundReferenceNumber,
  });

  const validationError = useMemo(() => {
    if (!saleData) return null;
    if (!saleData.isEligible) return saleData.ineligibilityReason || 'Factura no elegible.';
    if (hasLineError) return parsedLines.find((l) => l.lineError)?.lineError;
    if (totalSelected <= 0) return NEUTRAL_FOOTER_MESSAGE;
    if (requiresNotes && !notes.trim()) return "La observación es obligatoria para merma o motivo 'Otro'.";
    if (needsRegisteredCustomer) return 'CLIENTE GENERAL no puede recibir Saldo a Favor. Cambie a Cambio por Mercancía o seleccione un cliente registrado.';
    if (payoutValidationError) return payoutValidationError;
    return null;
  }, [saleData, hasLineError, parsedLines, totalSelected, requiresNotes, notes, needsRegisteredCustomer, payoutValidationError]);

  const footerState = useMemo(() => {
    if (error) return { tone: 'error', message: error };
    if (validationError && validationError !== NEUTRAL_FOOTER_MESSAGE) {
      return { tone: 'error', message: validationError };
    }
    if (selectedCount > 0) {
      return {
        tone: 'ok',
        message: `Listo para confirmar: ${selectedCount} de ${editableItems.length} artículo(s) · ${localSymbol} ${formatNumberEs(localTotalReturnedBsS)}.`,
      };
    }
    return { tone: 'neutral', message: NEUTRAL_FOOTER_MESSAGE };
  }, [error, validationError, selectedCount, editableItems.length, localSymbol, localTotalReturnedBsS]);

  const impactSummary = useMemo(() => {
    const parts = [];
    if (totalGood > 0) parts.push(`Reingresa ${formatQtyDisplay(totalGood, true)} al stock`);
    if (totalCustody > 0) parts.push(`Libera ${formatQtyDisplay(totalCustody, true)} de custodia`);
    if (totalMerma > 0) parts.push(`Merma ${formatQtyDisplay(totalMerma, true)}`);
    return parts.join(' · ');
  }, [totalGood, totalCustody, totalMerma]);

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
      maxQtyForField(item, field, entry),
      allowsDecimals
    );
    setQtyField(item.originalOrderItemId, field, String(clamped));
  };

  const stepQty = (item, field, direction) => {
    const allowsDecimals = isQtyDecimalAllowed(item);
    const entry = qtys[item.originalOrderItemId] || EMPTY_QTY_ENTRY;
    const next = clampQty(
      parseQtyInput(entry[field], allowsDecimals) + direction * stepForQty(allowsDecimals),
      maxQtyForField(item, field, entry),
      allowsDecimals
    );
    setQtyField(item.originalOrderItemId, field, String(next));
  };

  const fillLineMax = (item) => {
    const allowsDecimals = isQtyDecimalAllowed(item);
    const delivered = Number(item.availableDeliveredQuantity ?? item.deliveredAvailableQty) || 0;
    const custody = Number(item.availableCustodyQuantity ?? item.custodyAvailableQty) || 0;
    setQtys((prev) => ({
      ...prev,
      [item.originalOrderItemId]: {
        reingreso: String(clampQty(delivered, delivered, allowsDecimals)),
        merma: '0',
        custody: String(clampQty(custody, custody, allowsDecimals)),
      },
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
      next[item.originalOrderItemId] = { reingreso: '0', merma: '0', custody: '0' };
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
          ...(effectiveRes === RETURN_RESOLUTION_TYPES.MoneyRefund
            ? {
                refundPayoutMethodId: refundPayoutMethodId ?? null,
                refundReferenceNumber: trimmedRefundReference || null,
              }
            : {}),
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
            // Money Refund (S5/S6): payout binding travels on execute; refundCurrencyCode
            // is not part of the execute DTO (server re-derives it for the 403 hash) but
            // is carried in the authorization context built from this payload.
            ...(effectiveRes === RETURN_RESOLUTION_TYPES.MoneyRefund
              ? {
                  refundPayoutMethodId: refundPayoutMethodId ?? null,
                  refundReferenceNumber: trimmedRefundReference || null,
                  refundCurrencyCode: selectedRefundPayoutMethod?.currency?.trim() || null,
                }
              : {}),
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
                <span className="rr-table-note">Precio</span>
              </div>
              <span className="rr-count-pill" aria-live="polite">
                {selectedCount} de {editableItems.length} seleccionados
              </span>
            </div>

            <div className="rr-table-scroll">
              <table className="rr-table">
                <thead>
                  <tr>
                    <th scope="col">PRODUCTO / PRECIO</th>
                    <th scope="col" className="rr-col-num">DISP.</th>
                    <th scope="col" className="rr-col-qty" title="El producto está en buen estado y apto para su venta. En una fila de custodia, libera la mercancía sin sumar stock.">EN BUEN EST.</th>
                    <th scope="col" className="rr-col-qty" title="El producto está dañado o no apto para su venta; no suma stock. No aplica a mercancía en custodia.">MAL ESTADO</th>
                  </tr>
                </thead>
                <tbody>
                  {loading ? (
                    <tr>
                      <td colSpan={4} className="rr-state-cell">
                        <div className="rr-loading">
                          <Loader2 size={16} className="animate-spin" aria-hidden="true" />
                          Cargando líneas retornables de la factura...
                        </div>
                      </td>
                    </tr>
                  ) : editableItems.length === 0 ? (
                    <tr>
                      <td colSpan={4} className="rr-state-cell">
                        <div className="rr-empty">No quedan artículos con disponibilidad para devolver.</div>
                      </td>
                    </tr>
                  ) : displayRows.map((row) => {
                      const { item, origin, availableQuantity, allowsDecimals } = row;
                      const isCustody = origin === 'custody';
                      const entry = qtys[item.originalOrderItemId] || EMPTY_QTY_ENTRY;
                      const parsed = parsedByItem.get(item.originalOrderItemId);
                      const mainField = isCustody ? 'custody' : 'reingreso';
                      const rowQty = rowQuantity(entry, origin, allowsDecimals);
                      const isActive = rowQty > 0;
                      const hasMixedAvailability = (Number(item.availableDeliveredQuantity) || 0) > 0
                        && (Number(item.availableCustodyQuantity) || 0) > 0;
                      const showOriginPill = isCustody || hasMixedAvailability;
                      const originLabel = isCustody ? 'En custodia · sin +stock' : 'Entregado';
                      const lineErrorId = `${fieldId}-line-error-${item.originalOrderItemId}-${origin}`;
                      const lineError = parsed?.lineError;
                      return (
                        <tr
                          key={row.key}
                          className={`rr-row${isActive ? ' rr-row--active' : ''}${isCustody ? ' rr-row--custody' : ''}`}
                          data-testid={`return-row-${row.key}`}
                        >
                          <td>
                            <div className="rr-product">
                              <span className="rr-product-heading">
                                <span className="rr-product-name" title={item.productName}>
                                  {item.productName}
                                </span>
                                {showOriginPill && (
                                  <span className={`rr-origin-pill${isCustody ? ' rr-origin-pill--custody' : ''}`}>
                                    {originLabel}
                                  </span>
                                )}
                              </span>
                              <span className="rr-product-meta">
                                <span className="rr-price">
                                  {localSymbol} {formatNumberEs(Number(item.originalUnitPriceBsS || 0))}
                                </span>
                                {allowsDecimals && <span className="rr-unit-pill">Peso / Fracción</span>}
                              </span>
                              {lineError && (
                                <span id={lineErrorId} className="rr-line-error">
                                  {lineError}
                                </span>
                              )}
                            </div>
                          </td>
                          <td className="rr-col-num">
                            <span className="rr-disp">{formatQtyDisplay(availableQuantity, allowsDecimals)}</span>
                          </td>
                          <td className="rr-col-qty">
                            <div className={`rr-qty-control${isCustody ? ' rr-qty-control--custody' : ''}`}>
                              <button
                                type="button"
                                className="rr-step-btn"
                                onClick={() => stepQty(item, mainField, -1)}
                                disabled={inputsDisabled}
                                aria-label={`Disminuir ${isCustody ? 'liberación de custodia' : 'reingreso'} de ${item.productName}`}
                              >
                                −
                              </button>
                              <input
                                id={`${fieldId}-${mainField}-${item.originalOrderItemId}`}
                                type="text"
                                inputMode={allowsDecimals ? 'decimal' : 'numeric'}
                                maxLength={allowsDecimals ? 12 : 9}
                                step={allowsDecimals ? 'any' : '1'}
                                className={`rr-qty-input${lineError ? ' is-invalid' : ''}`}
                                value={toQtyInputValue(entry[mainField], allowsDecimals)}
                                onChange={(e) => handleQtyInputChange(item, mainField, e.target.value)}
                                onKeyDown={(e) => handleQtyKeyDown(allowsDecimals, e)}
                                onPaste={(e) => handleQtyPaste(item, mainField, e)}
                                onBlur={() => handleQtyBlur(item, mainField)}
                                disabled={inputsDisabled}
                                autoComplete="off"
                                aria-label={`${isCustody ? 'Liberar custodia de' : 'Reingreso de'} ${item.productName}`}
                                aria-invalid={lineError ? 'true' : undefined}
                                aria-describedby={lineError ? lineErrorId : undefined}
                              />
                              <button
                                type="button"
                                className="rr-step-btn"
                                onClick={() => stepQty(item, mainField, 1)}
                                disabled={inputsDisabled}
                                aria-label={`Aumentar ${isCustody ? 'liberación de custodia' : 'reingreso'} de ${item.productName}`}
                              >
                                +
                              </button>
                            </div>
                          </td>
                          <td className="rr-col-qty">
                            {isCustody ? (
                              <span className="rr-merma-na" title={MERMA_LOCKED_TITLE}>—</span>
                            ) : (
                              <div className="rr-qty-control">
                                <button
                                  type="button"
                                  className="rr-step-btn"
                                  onClick={() => stepQty(item, 'merma', -1)}
                                  disabled={inputsDisabled}
                                  aria-label={`Disminuir merma de ${item.productName}`}
                                >
                                  −
                                </button>
                                <input
                                  id={`${fieldId}-merma-${item.originalOrderItemId}`}
                                  type="text"
                                  inputMode={allowsDecimals ? 'decimal' : 'numeric'}
                                  maxLength={allowsDecimals ? 12 : 9}
                                  step={allowsDecimals ? 'any' : '1'}
                                  className={`rr-qty-input${lineError ? ' is-invalid' : ''}`}
                                  value={toQtyInputValue(entry.merma, allowsDecimals)}
                                  onChange={(e) => handleQtyInputChange(item, 'merma', e.target.value)}
                                  onKeyDown={(e) => handleQtyKeyDown(allowsDecimals, e)}
                                  onPaste={(e) => handleQtyPaste(item, 'merma', e)}
                                  onBlur={() => handleQtyBlur(item, 'merma')}
                                  disabled={inputsDisabled}
                                  autoComplete="off"
                                  aria-label={`Merma de ${item.productName}`}
                                  aria-invalid={lineError ? 'true' : undefined}
                                  aria-describedby={lineError ? lineErrorId : undefined}
                                />
                                <button
                                  type="button"
                                  className="rr-step-btn"
                                  onClick={() => stepQty(item, 'merma', 1)}
                                  disabled={inputsDisabled}
                                  aria-label={`Aumentar merma de ${item.productName}`}
                                >
                                  +
                                </button>
                              </div>
                            )}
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

          <section className={`rr-kpis${showCxcKpi ? '' : ' rr-kpis--single'}`} aria-label="Resumen de la devolución">
            <div className="rr-kpi">
              <span className="rr-kpi-label">Total de la Devolución</span>
              <span className="rr-kpi-value">
                {localSymbol} {formatNumberEs(localTotalReturnedBsS)}
              </span>
            </div>
            {showCxcKpi && (
            <div className={`rr-kpi rr-kpi--cxc${cxcReducedUsd > 0 ? ' is-positive' : ''}`}>
              <span className="rr-kpi-label">ABONADO A DEUDA CxC</span>
              <span className="rr-kpi-values">
                <span className="rr-kpi-value">
                  {localSymbol} {formatNumberEs(cxcReducedBsS)}
                </span>
                <span className="rr-kpi-secondary">$ {formatNumberEs(cxcReducedUsd)}</span>
              </span>
            </div>
            )}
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
              {hasPositiveCredit || canRefundMoney ? (
                <>
                  <label className="rr-field-label" htmlFor={`${fieldId}-resolution`}>
                    {canRefundMoney ? 'Resolución' : 'Resolución (cero efectivo)'}
                  </label>
                  <select
                    id={`${fieldId}-resolution`}
                    className="rr-input"
                    value={resolutionType}
                    onChange={(e) => {
                      const nextResolution = Number(e.target.value);
                      setResolutionType(nextResolution);
                      if (nextResolution !== RETURN_RESOLUTION_TYPES.MoneyRefund) {
                        setRefundReferenceNumber('');
                      }
                      setError(null);
                    }}
                    disabled={submitting}
                    data-testid="return-resolution-select"
                  >
                    <option value={RETURN_RESOLUTION_TYPES.StoreCredit}>Acreditar a Saldo a Favor (Bs.S)</option>
                    <option value={RETURN_RESOLUTION_TYPES.MerchandiseExchange}>Cambio por Mercancía</option>
                    {canRefundMoney && (
                      <option value={RETURN_RESOLUTION_TYPES.MoneyRefund}>Devolución de dinero</option>
                    )}
                  </select>
                </>
              ) : isCxcOnly ? (
                <p className="rr-hint">Imputación íntegra contra la deuda CxC abierta (sin saldo excedente).</p>
              ) : null}
              {showDebtNote && (
                <p className="rr-hint" data-testid="money-refund-debt-note">
                  Las ventas a crédito con deuda pendiente solo reducen la deuda pendiente.
                </p>
              )}
              {isMoneyRefund && (
                <div className="rr-payout" data-testid="refund-payout-panel">
                  <label className="rr-field-label" htmlFor={`${fieldId}-refund-payout`}>
                    Método de devolución de dinero
                  </label>
                  <div className="rr-payout-row">
                    <select
                      id={`${fieldId}-refund-payout`}
                      className="rr-input"
                      value={refundPayoutMethodId ?? ''}
                      onChange={(e) => {
                        setRefundPayoutMethodId(e.target.value ? Number(e.target.value) : null);
                        setRefundReferenceNumber('');
                        setError(null);
                      }}
                      disabled={submitting || inputsDisabled}
                      data-testid="refund-payout-method-select"
                    >
                      {refundPayoutMethods.length === 0 && (
                        <option value="">Sin métodos disponibles</option>
                      )}
                      {refundPayoutMethods.map((method) => (
                        <option key={method.id} value={method.id}>{method.name}</option>
                      ))}
                    </select>
                    {!isSingleMode && selectedRefundPayoutMethod?.currency && (
                      <span className="rr-currency-badge" data-testid="refund-payout-currency">
                        {selectedRefundPayoutMethod.currency}
                      </span>
                    )}
                  </div>
                  {Boolean(selectedRefundPayoutMethod?.requiresReference) && (
                    <div className="rr-payout-field">
                      <label className="rr-field-label" htmlFor={`${fieldId}-refund-reference`}>
                        Número de referencia <span className="rr-required">*</span>
                      </label>
                      <input
                        id={`${fieldId}-refund-reference`}
                        type="text"
                        className="rr-input"
                        value={refundReferenceNumber}
                        onChange={(e) => setRefundReferenceNumber(sanitizePaymentReferenceInput(e.target.value))}
                        disabled={submitting || inputsDisabled}
                        maxLength={100}
                        autoComplete="off"
                        placeholder="Referencia bancaria"
                        aria-invalid={payoutValidationError ? 'true' : undefined}
                        data-testid="refund-reference-input"
                      />
                    </div>
                  )}
                  {selectedRefundPayoutMethod ? (
                    <p className="rr-hint" data-testid="refund-payout-status">
                      {refundPayoutKind(selectedRefundPayoutMethod)} · {refundPayoutStatus(selectedRefundPayoutMethod)}
                    </p>
                  ) : (
                    <p className="rr-hint">No hay métodos habilitados para devoluciones de dinero.</p>
                  )}
                  {(refundPreviewBsS != null || refundPreviewUsd != null) && (
                    <p className="rr-payout-preview" data-testid="refund-payout-preview" aria-live="polite">
                      Monto a devolver:{' '}
                      {refundPreviewBsS != null && <span>{localSymbol} {formatNumberEs(refundPreviewBsS)}</span>}
                      {refundPreviewBsS != null && refundPreviewUsd != null && ' · '}
                      {refundPreviewUsd != null && <span>$ {formatNumberEs(refundPreviewUsd)}</span>}
                    </p>
                  )}
                </div>
              )}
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
                maxLength={500}
                value={notes}
                onChange={(e) => setNotes(e.target.value)}
                disabled={submitting}
                placeholder={requiresNotes ? 'Detalle obligatorio por merma o motivo Otro...' : 'Detalle opcional de auditoría'}
              />
            </div>

            {refundableCapSummary && (
              <div className="rr-inline-alert" role="note" data-testid="return-refundable-cap-note">
                <span>
                  Esta factura presenta un faltante de cobro histórico de{' '}
                  <strong>{localSymbol} {formatNumberEs(refundableCapSummary.unpaidSettlementShortfallBsS)}</strong>
                  {!isSingleMode && ` ($ ${formatNumberEs(refundableCapSummary.unpaidSettlementShortfallUsd)})`}.
                  {' '}El tope máximo reembolsable o acreditable es{' '}
                  <strong>{localSymbol} {formatNumberEs(refundableCapSummary.refundableCapBsS)}</strong>
                  {!isSingleMode && ` ($ ${formatNumberEs(refundableCapSummary.refundableCapUsd)})`}.
                </span>
              </div>
            )}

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
            {impactSummary && (
              <p className="rr-impact-summary" data-testid="return-impact-summary">
                {impactSummary}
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
