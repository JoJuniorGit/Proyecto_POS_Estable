import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import { getCreditReceivables, registerCreditPayment } from '../../services/creditApi';
import { getCustomerBalances } from '../../services/customerCreditApi';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { isClaimConflictError } from '../../utils/resourceLock';
import { createIdempotentAttemptHolder, makeUid } from '../../utils/idempotency.js';
import {
  normalizePaymentReference,
  sanitizePaymentReferenceInput,
  validatePaymentReference,
} from '../../utils/paymentReference';
import {
  creditPaymentAmountFromUsd,
  creditPaymentAmountToUsd,
  creditPaymentOriginTotals,
  creditPaymentRemaining,
  formatDateVe,
  isReceivableOpen,
  parseCreditAmount,
  receivableBsSProyeccion,
  resolveCreditPaymentInputCurrency,
  resolveCreditPocketProfile,
  validateCreditPaymentInput,
} from './creditLogic';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode, normalizeCurrencyCode } from '../../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import { formatNumberEs } from '../../utils/formatters';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import { roundBs, roundUsd, roundUsd4 } from '../../utils/money';
import { AlertCircle, Banknote, CheckCircle2, Eye, Info, Loader2, Plus, Trash2, Wallet, X } from 'lucide-react';
import './credit-advances.css';

/**
 * 14B/S1: ruta de captura del monto del abono (texto -> USD del contrato). Comparte el parser
 * único `parseCreditAmount` para que "1.500" y "12.345,67" se interpreten como miles.
 * @param {string} amountText
 * @param {string} inputCurrencyCode
 * @param {number} todayRate
 * @param {number|null} dueUSD
 * @returns {number}
 */
export function resolveSinglePaymentUsd(amountText, inputCurrencyCode, todayRate, dueUSD = null) {
  return creditPaymentAmountToUsd(
    parseCreditAmount(amountText, inputCurrencyCode),
    inputCurrencyCode,
    todayRate,
    dueUSD
  );
}

/**
 * S7.5: equivalencia viva de `Datos del abono`. Se deriva exclusivamente del monto tecleado para
 * que el indicador no herede el total ya aplicado a pago mixto. Un input en cero devuelve `null`
 * y la UI oculta el indicador en vez de mostrar una equivalencia fantasma.
 * @param {string} amountText
 * @param {string} inputCurrencyCode
 * @param {number} todayRate
 * @returns {{ amountUSD: number, amountLocal: number } | null}
 */
export function resolveTypedPaymentEquivalent(amountText, inputCurrencyCode, todayRate) {
  const typed = parseCreditAmount(amountText, inputCurrencyCode);
  if (typed <= 0) return null;

  if (inputCurrencyCode === 'USD') {
    return { amountUSD: typed, amountLocal: receivableBsSProyeccion(typed, todayRate) };
  }

  return {
    amountUSD: creditPaymentAmountToUsd(typed, inputCurrencyCode, todayRate),
    amountLocal: typed,
  };
}

/**
 * 8.211-T4b2b2b (S9): etiquetas del perfil monetario activo para el abono CxC. La deuda se
 * denomina en la primaria; la proyección local sólo se muestra en `Dual`.
 * @param {{ mode?: string, primaryCurrencyCode?: string, secondaryCurrencyCode?: string }} profile
 */
export function resolveCreditPaymentCurrencyLabels(profile) {
  const local = resolveLocalCurrencyProfile(profile);
  return {
    isDual: local.isDual,
    primaryLabel: displayCurrencyCode(profile?.primaryCurrencyCode) || 'USD',
    localLabel: local.label || 'Bs.S',
    localCode: local.code || 'VES',
    localSymbol: local.symbol || local.label || 'Bs.S',
    primarySymbol: profile?.primaryCurrencySymbol || displayCurrencyCode(profile?.primaryCurrencyCode) || 'USD',
  };
}

/**
 * 8.187-T5 (S3/S6): modal de abono CxC del POS web con paridad 1:1 con WPF.
 * El operador captura el monto en la moneda primaria del perfil y, en `Dual`, ve la equivalencia
 * informativa en la moneda local a la tasa del día; el servidor congela la tasa del cobro y
 * calcula el FX realizado. La imputación es FIFO de cartera por defecto o explícita por factura.
 */
export default function CreditPaymentModal({
  isOpen,
  onClose,
  customerId,
  customerName,
  customerDocument = '',
  todayRate = 0,
  claimToken = null,
  onSuccess,
  onClaimConflict = null,
  onViewOrderDetail: _onViewOrderDetail,
}) {
  const uid = useId();
  const { profile: monetaryProfile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const { isDual, primaryLabel, localLabel, localSymbol, primarySymbol } = resolveCreditPaymentCurrencyLabels(monetaryProfile);
  const [invoices, setInvoices] = useState([]);
  const [methods, setMethods] = useState([]);
  const [isLoading, setIsLoading] = useState(false);
  const [loadError, setLoadError] = useState(null);
  const [amountText, setAmountText] = useState(() => formatNumberEs(0));
  const [methodId, setMethodId] = useState('');
  const [reference, setReference] = useState('');
  const [allocationMode, setAllocationMode] = useState('fifo');
  const [selectedIds, setSelectedIds] = useState([]);
  const [isProcessing, setIsProcessing] = useState(false);
  const [submitError, setSubmitError] = useState(null);
  const [customerBalances, setCustomerBalances] = useState(null);
  const [mixedLines, setMixedLines] = useState([]);
  const [creditUsdText, setCreditUsdText] = useState('');
  const [creditLocalText, setCreditLocalText] = useState('');
  const attemptHolderRef = useRef(null);
  const submitLockRef = useRef(false);
  if (!attemptHolderRef.current) {
    attemptHolderRef.current = createIdempotentAttemptHolder();
  }

  const loadData = useCallback(async (id) => {
    setIsLoading(true);
    setLoadError(null);
    try {
      const [book, activeMethods, balances] = await Promise.all([
        getCreditReceivables({ customerId: id }),
        getActivePaymentMethods(),
        getCustomerBalances(id).catch(() => null),
      ]);
      const openInvoices = (book?.items || []).filter((item) => isReceivableOpen(item));
      setInvoices(openInvoices);
      setMethods(activeMethods || []);
      setCustomerBalances(balances || null);
    } catch (err) {
      setInvoices([]);
      setMethods([]);
      setLoadError(err?.message || 'No se pudieron cargar las facturas del cliente.');
    } finally {
      setIsLoading(false);
    }
  }, []);

  useEffect(() => {
    if (!isOpen) {
      attemptHolderRef.current.reset();
      return;
    }
    setAmountText(formatNumberEs(0));
    setMethodId('');
    setReference('');
    setAllocationMode('fifo');
    setSelectedIds([]);
    setMixedLines([]);
    setCreditUsdText('');
    setCreditLocalText('');
    setSubmitError(null);
    setIsProcessing(false);
    if (customerId) loadData(customerId);
  }, [isOpen, customerId, loadData]);

  const selectedMethod = useMemo(
    () => methods.find((m) => String(m.id) === String(methodId)) || null,
    [methods, methodId]
  );

  const totalOpenUSD = useMemo(
    () => invoices.reduce((acc, item) => acc + Number(item.balanceUSD || 0), 0),
    [invoices]
  );
  const selectedTotalUSD = useMemo(
    () => invoices
      .filter((item) => selectedIds.includes(item.receivableId))
      .reduce((acc, item) => acc + Number(item.balanceUSD || 0), 0),
    [invoices, selectedIds]
  );

  const isExplicitAllocation = allocationMode === 'explicit';
  const dueUSD = isExplicitAllocation ? selectedTotalUSD : totalOpenUSD;
  const inputCurrencyCode = useMemo(
    () => resolveCreditPaymentInputCurrency({ method: selectedMethod, profile: monetaryProfile, todayRate }),
    [selectedMethod, monetaryProfile, todayRate]
  );
  const isUsdInput = inputCurrencyCode === 'USD';
  const singleAmountUSD = resolveSinglePaymentUsd(amountText, inputCurrencyCode, todayRate, dueUSD);
  const typedEquivalent = isDual
    ? resolveTypedPaymentEquivalent(amountText, inputCurrencyCode, todayRate)
    : null;
  const singleLocalAmount = isUsdInput ? 0 : parseCreditAmount(amountText, inputCurrencyCode);
  const singleTotals = creditPaymentOriginTotals(
    [{ amountUSD: singleAmountUSD, amountLocal: singleLocalAmount }],
    todayRate,
    totalOpenUSD
  );
  const hasMixedLines = mixedLines.length > 0;
  const mixedTotals = creditPaymentOriginTotals(mixedLines, todayRate, totalOpenUSD);
  const mixedTotalUSD = mixedTotals.totalUSD;
  const mixedRemainingDueUSD = Math.max(0, roundUsd4(dueUSD - mixedTotalUSD));
  const amountUSD = hasMixedLines ? mixedTotalUSD : singleTotals.totalUSD;
  const totalAbonoBsS = hasMixedLines ? mixedTotals.totalBsS : singleTotals.totalBsS;
  const remainingBsS = hasMixedLines ? mixedTotals.remainingBsS : singleTotals.remainingBsS;

  const creditPocket = resolveCreditPocketProfile(customerBalances, monetaryProfile);
  const localPocketCode = creditPocket.localCurrencyCode;
  const localPocketSymbol = creditPocket.localCurrencySymbol;
  const localPocketLabel = creditPocket.localCurrencyLabel;
  const primaryPocketCode = creditPocket.primaryCurrencyCode;
  const primaryPocketSymbol = creditPocket.primaryCurrencySymbol;
  const primaryPocketCodeNorm = normalizeCurrencyCode(primaryPocketCode);
  const localPocketCodeNorm = normalizeCurrencyCode(localPocketCode);
  const appliedPocketUsd = mixedLines
    .filter((l) => normalizeCurrencyCode(l.customerCreditCurrency) === 'USD')
    .reduce((acc, l) => acc + l.pocketDebit, 0);
  const appliedPocketLocal = mixedLines
    .filter((l) => normalizeCurrencyCode(l.customerCreditCurrency) === localPocketCode)
    .reduce((acc, l) => acc + l.pocketDebit, 0);
  const availablePocketUsd = Math.max(0, Number(customerBalances?.balanceUsd || 0) - appliedPocketUsd);
  const availablePocketLocal = Math.max(0, Number(customerBalances?.balanceLocal || 0) - appliedPocketLocal);
  const showCustomerCreditPanel = (
    (creditPocket.showsUsdPocket && Number(customerBalances?.balanceUsd || 0) > 0)
    || (creditPocket.showsLocalPocket && Number(customerBalances?.balanceLocal || 0) > 0)
    || hasMixedLines
  );

  // S7.1: la fila aplicada usa los mismos formateadores globales que KPIs y obligaciones.
  const formatMixedLegAmount = (line) => {
    const code = normalizeCurrencyCode(line.customerCreditCurrency);
    if (code && code === primaryPocketCodeNorm) {
      return formatPrimary(Number(line.amountLocal) > 0 ? line.amountLocal : line.amountUSD);
    }
    if (code && code === localPocketCodeNorm) return formatSecondary(line.amountLocal);
    return Number(line.amountLocal) > 0 ? formatSecondary(line.amountLocal) : formatPrimary(line.amountUSD);
  };

  const formatMixedLegEquivalent = (line) => {
    if (!creditPocket.isDual) return null;
    const code = normalizeCurrencyCode(line.customerCreditCurrency);
    if (!code) return null;
    const secondaryAmount = localPocketCodeNorm === 'USD'
      ? line.amountUSD
      : receivableBsSProyeccion(line.amountUSD, todayRate);
    if (code === primaryPocketCodeNorm) return formatSecondary(secondaryAmount);
    return formatPrimary(primaryPocketCodeNorm === 'USD' ? line.amountUSD : secondaryAmount);
  };

  const inputLabel = isUsdInput ? primaryLabel : localLabel;
  const inputSymbol = isUsdInput ? (primarySymbol || primaryLabel) : (localSymbol || localLabel);
  const referenceRequired = Boolean(selectedMethod?.requiresReference);
  const referenceValidationError = validatePaymentReference(selectedMethod, reference);
  const validationMessage = hasMixedLines
    ? (mixedTotalUSD <= 0
        ? 'Agregue al menos una línea de abono.'
        : (isExplicitAllocation && selectedIds.length === 0
            ? 'Seleccione al menos una factura para imputar.'
            : (mixedTotalUSD > dueUSD + 0.01 ? 'El total combinado excede la deuda pendiente.' : null)))
    : validateCreditPaymentInput({
        amountUSD,
        method: selectedMethod,
        reference,
        isExplicitAllocation,
        selectedIds,
        selectedTotalUSD,
        totalOpenUSD,
      });

  const remainingUSD = creditPaymentRemaining(totalOpenUSD, amountUSD);
  const exceedsBalance = amountUSD > dueUSD + 0.01 && dueUSD > 0;
  const isSettled = !exceedsBalance && totalOpenUSD > 0 && remainingUSD <= 0.005 && amountUSD > 0;

  const totalOpenLocal = receivableBsSProyeccion(totalOpenUSD, todayRate);
  const amountLocal = totalAbonoBsS;
  const remainingLocal = remainingBsS;

  const toggleInvoice = (receivableId) => {
    setSubmitError(null);
    setSelectedIds((prev) => (prev.includes(receivableId)
      ? prev.filter((id) => id !== receivableId)
      : [...prev, receivableId]));
  };

  const handleMethodChange = (event) => {
    const nextMethodId = event.target.value;
    const nextMethod = methods.find((m) => String(m.id) === String(nextMethodId)) || null;
    const nextCurrency = resolveCreditPaymentInputCurrency({
      method: nextMethod,
      profile: monetaryProfile,
      todayRate,
    });

    if (nextCurrency !== inputCurrencyCode) {
      const currentUsd = creditPaymentAmountToUsd(
        parseCreditAmount(amountText, inputCurrencyCode),
        inputCurrencyCode,
        todayRate
      );
      const nextAmount = creditPaymentAmountFromUsd(currentUsd, nextCurrency, todayRate);
      setAmountText(formatNumberEs(nextAmount > 0 ? nextAmount : 0));
    }

    setMethodId(nextMethodId);
    setReference('');
    setSubmitError(null);
  };

  const handleAddCreditMixLine = (currency) => {
    setSubmitError(null);
    if (currency === 'USD') {
      if (!creditPocket.showsUsdPocket || availablePocketUsd <= 0 || mixedRemainingDueUSD <= 0) return;
      const typed = parseCreditAmount(creditUsdText, 'USD');
      const debit = typed > 0 ? roundUsd(typed) : Math.min(availablePocketUsd, roundUsd(mixedRemainingDueUSD));
      if (debit <= 0 || debit > availablePocketUsd + 0.0001) return;
      const appliedUsd = Math.abs(debit - mixedRemainingDueUSD) <= 0.005 ? mixedRemainingDueUSD : debit;
      if (appliedUsd > mixedRemainingDueUSD + 0.005) {
        setSubmitError('El monto supera la deuda pendiente.');
        return;
      }
      setMixedLines((prev) => [...prev, {
        uid: makeUid('c-usd'),
        paymentMethodId: null,
        customerCreditCurrency: 'USD',
        methodName: `Saldo a Favor (${primaryPocketSymbol})`,
        pocketDebit: debit,
        amountUSD: appliedUsd,
        amountLocal: 0,
        referenceNumber: null,
      }]);
      setCreditUsdText('');
      return;
    }

    if (!creditPocket.showsLocalPocket || availablePocketLocal <= 0 || todayRate <= 0 || mixedRemainingDueUSD <= 0) return;
    const typed = parseCreditAmount(creditLocalText, localPocketCode);
    const remLocal = receivableBsSProyeccion(mixedRemainingDueUSD, todayRate);
    const debit = typed > 0 ? roundBs(typed) : Math.min(availablePocketLocal, remLocal);
    if (debit <= 0 || debit > availablePocketLocal + 0.01) return;
    const appliedUsd = Math.abs(debit - remLocal) <= 0.005
      ? mixedRemainingDueUSD
      : roundUsd4(debit / todayRate);
    if (appliedUsd > mixedRemainingDueUSD + 0.005) {
      setSubmitError('El monto supera la deuda pendiente.');
      return;
    }
    setMixedLines((prev) => [...prev, {
      uid: makeUid(`c-${localPocketCode.toLowerCase()}`),
      paymentMethodId: null,
      customerCreditCurrency: localPocketCode,
      methodName: `Saldo a Favor (${localPocketSymbol})`,
      pocketDebit: debit,
      amountUSD: appliedUsd,
      amountLocal: debit,
      referenceNumber: null,
    }]);
    setCreditLocalText('');
  };

  const handleAddMethodMixLine = () => {
    setSubmitError(null);
    if (!selectedMethod || singleAmountUSD <= 0) return;
    const normalizedReference = normalizePaymentReference(reference);
    const referenceError = validatePaymentReference(selectedMethod, normalizedReference);
    if (referenceError) {
      setSubmitError(referenceError);
      return;
    }
    const lineLocal = singleLocalAmount;
    if (singleAmountUSD > mixedRemainingDueUSD + 0.005) {
      setSubmitError('La línea agregada supera el saldo restante.');
      return;
    }
    setMixedLines((prev) => [...prev, {
      uid: makeUid('m'),
      paymentMethodId: selectedMethod.id,
      customerCreditCurrency: null,
      methodName: selectedMethod.name,
      pocketDebit: 0,
      amountUSD: Math.abs(singleAmountUSD - mixedRemainingDueUSD) <= 0.005 ? mixedRemainingDueUSD : singleAmountUSD,
      amountLocal: lineLocal,
      referenceNumber: normalizedReference || null,
    }]);
    setAmountText(formatNumberEs(0));
    setReference('');
  };

  const handleSubmit = async () => {
    if (submitLockRef.current) return;
    submitLockRef.current = true;

    try {
      if (isProcessing) return;

      if (validationMessage) {
        setSubmitError(validationMessage);
        return;
      }

      setIsProcessing(true);
      setSubmitError(null);
      try {
        const payload = hasMixedLines
          ? {
              customerId,
              amountUSD,
              paymentMethodId: 0,
              payments: mixedLines.map((l) => ({
                paymentMethodId: l.paymentMethodId,
                customerCreditCurrency: l.customerCreditCurrency,
                amountUSD: l.amountUSD,
                amountLocal: l.amountLocal,
                referenceNumber: l.referenceNumber,
              })),
              receivableIds: isExplicitAllocation ? selectedIds : [],
            }
          : {
              customerId,
              amountUSD,
              amountLocal: isUsdInput ? 0 : singleLocalAmount,
              paymentMethodId: selectedMethod.id,
              referenceNumber: normalizePaymentReference(reference) || null,
              receivableIds: isExplicitAllocation ? selectedIds : [],
            };
        const idempotencyKey = attemptHolderRef.current.getKey(JSON.stringify({
          kind: 'credit-payment',
          ...payload,
        }));
        const result = await registerCreditPayment(payload, idempotencyKey, { claimToken });
        attemptHolderRef.current.reset();
        onSuccess?.(result);
      } catch (err) {
        if (isClaimConflictError(err) && onClaimConflict) {
          onClaimConflict(err);
          return;
        }
        setSubmitError(err?.message || 'No se pudo registrar el abono.');
      } finally {
        setIsProcessing(false);
      }
    } finally {
      submitLockRef.current = false;
    }
  };

  let remainingToneClass = 'is-partial';
  if (exceedsBalance) remainingToneClass = 'is-excess';
  else if (isSettled) remainingToneClass = 'is-settled';

  const bannerMessage = submitError || validationMessage;

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      title="Registrar Abono CxC"
      ariaLabel="Registrar Abono CxC"
      maxWidth="660px"
      hideHeader
      className="cxc-pay-modal"
    >
      {/* BANDA 1: CABECERA */}
      <div className="cxc-pay-header">
        <div className="cxc-pay-header-top">
          <div className="cxc-pay-title-group">
            <span className="cxc-pay-badge" aria-hidden="true">
              <Banknote size={20} />
            </span>
            <h2 className="cxc-pay-title">Registrar Abono CxC</h2>
          </div>
          <button
            type="button"
            className="cxc-pay-close-btn"
            onClick={onClose}
            aria-label="Cerrar"
            title="Cerrar (Esc)"
          >
            <X size={18} aria-hidden="true" />
          </button>
        </div>

        <div className="cxc-pay-meta">
          <span className="cxc-pay-chip cxc-pay-chip--customer">
            <span>
              <strong>{customerName || 'Cliente'}</strong>
              {customerDocument ? ` · ${customerDocument}` : ''}
            </span>
          </span>
          {isDual && todayRate > 0 && (
            <span
              className="cxc-pay-chip cxc-pay-chip--rate"
              aria-label={`Tasa del día: 1 ${primaryLabel} = ${formatNumberEs(todayRate)} ${localLabel}`}
            >
              1 {primaryLabel} = {formatNumberEs(todayRate)} {localLabel}
            </span>
          )}
        </div>
      </div>

      {/* BANDA 2: CUERPO */}
      <div className="cxc-pay-body">
        {loadError && (
          <div className="cxc-pay-error-banner" role="alert">
            <AlertCircle size={16} aria-hidden="true" />
            <span>{loadError}</span>
            <button
              type="button"
              className="ent-btn ent-btn-secondary ent-btn-sm"
              onClick={() => customerId && loadData(customerId)}
            >
              Reintentar
            </button>
          </div>
        )}

        {isLoading ? (
          <p className="credit-state" role="status">
            <Loader2 size={18} className="animate-spin" aria-hidden="true" /> Cargando facturas del cliente...
          </p>
        ) : (
          <>
            {/* BANDA 2A: BARRA KPI 3 CELDAS */}
            <div className="cxc-pay-kpi-grid">
              <div className="cxc-pay-kpi-cell">
                <span className="cxc-pay-kpi-label">SALDO PENDIENTE</span>
                <span className="cxc-pay-kpi-primary">
                  {isDual ? formatSecondary(totalOpenLocal) : formatPrimary(totalOpenUSD)}
                </span>
                {isDual && (
                  <span className="cxc-pay-kpi-secondary">{formatPrimary(totalOpenUSD)}</span>
                )}
              </div>

              <div className="cxc-pay-kpi-cell">
                <span className="cxc-pay-kpi-label">ABONO A REGISTRAR</span>
                <span className={`cxc-pay-kpi-primary${amountUSD > 0 ? ' is-positive' : ' is-muted'}`}>
                  {isDual ? formatSecondary(amountLocal) : formatPrimary(amountUSD)}
                </span>
                {isDual && (
                  <span className="cxc-pay-kpi-secondary">{formatPrimary(amountUSD)}</span>
                )}
              </div>

              <div
                className={`cxc-pay-kpi-cell cxc-pay-kpi-remaining ${remainingToneClass}`}
                aria-label="Saldo resultante del cliente"
              >
                <span className="cxc-pay-kpi-label">SALDO RESTANTE</span>
                <div className="cxc-pay-kpi-rem-row">
                  <span className="cxc-pay-kpi-primary">
                    {isDual ? formatSecondary(remainingLocal) : formatPrimary(remainingUSD)}
                  </span>
                  {isSettled && (
                    <span className="cxc-pay-settled-tag">
                      <CheckCircle2 size={13} aria-hidden="true" /> Saldado
                    </span>
                  )}
                </div>
                {isDual && (
                  <span className="cxc-pay-kpi-secondary">{formatPrimary(remainingUSD)}</span>
                )}
              </div>
            </div>

            {/* BANDA 2B: IMPUTACIÓN DEL ABONO */}
            <div className="cxc-pay-allocation-row">
              <span className="cxc-pay-allocation-label">Imputación del abono</span>
              <div className="cxc-pay-segmented" role="group" aria-label="Modo de imputación">
                <button
                  type="button"
                  className={`cxc-pay-seg-btn${allocationMode === 'fifo' ? ' is-active' : ''}`}
                  onClick={() => setAllocationMode('fifo')}
                  aria-pressed={allocationMode === 'fifo'}
                  disabled={isProcessing}
                >
                  FIFO (más antigua primero)
                </button>
                <button
                  type="button"
                  className={`cxc-pay-seg-btn${allocationMode === 'explicit' ? ' is-active' : ''}`}
                  onClick={() => setAllocationMode('explicit')}
                  aria-pressed={allocationMode === 'explicit'}
                  disabled={isProcessing}
                >
                  Factura específica
                </button>
              </div>
            </div>

            {/* SALDO A FAVOR DEL CLIENTE Y PAGOS MIXTOS */}
            {showCustomerCreditPanel && (
              <div className="adv-banner adv-banner--credit">
                <div className="adv-banner-head">
                  <span className="adv-banner-title">
                    <Wallet size={15} aria-hidden="true" /> Saldo a Favor del Cliente (Bolsillos)
                  </span>
                </div>
                <div className="adv-pocket-grid">
                  {creditPocket.showsUsdPocket && (
                    <div className="adv-pocket-box">
                      <div className="adv-pocket-meta">
                        <span className="adv-pocket-label">Bolsillo {primaryPocketCode}</span>
                        <span className="adv-pocket-val">{formatPrimary(availablePocketUsd)}</span>
                      </div>
                      <div className="adv-pocket-actions">
                        <input
                          type="text"
                          inputMode="decimal"
                          maxLength={15}
                          className="adv-mini-input"
                          placeholder={availablePocketUsd > 0 ? 'Máx' : '0,00'}
                          aria-label={`Monto a aplicar del bolsillo ${primaryPocketCode}`}
                          value={creditUsdText}
                          onChange={(e) => setCreditUsdText(sanitizeDecimalInput(e.target.value))}
                          onPaste={(e) => {
                            e.preventDefault();
                            setCreditUsdText(sanitizeDecimalInput(e.clipboardData?.getData('text') ?? ''));
                          }}
                          disabled={isProcessing || availablePocketUsd <= 0}
                        />
                        <button
                          type="button"
                          className="cxc-pay-pocket-add"
                          disabled={isProcessing || availablePocketUsd <= 0 || mixedRemainingDueUSD <= 0}
                          onClick={() => handleAddCreditMixLine('USD')}
                        >
                          <Plus size={13} aria-hidden="true" /> Saldo {primaryPocketSymbol}
                        </button>
                      </div>
                    </div>
                  )}
                  {creditPocket.showsLocalPocket && (
                    <div className="adv-pocket-box">
                      <div className="adv-pocket-meta">
                        <span className="adv-pocket-label">Bolsillo {localPocketLabel}</span>
                        <span className="adv-pocket-val">{formatSecondary(availablePocketLocal)}</span>
                      </div>
                      <div className="adv-pocket-actions">
                        <input
                          type="text"
                          inputMode="decimal"
                          maxLength={18}
                          className="adv-mini-input"
                          placeholder={availablePocketLocal > 0 ? 'Máx' : '0,00'}
                          aria-label={`Monto a aplicar del bolsillo ${localPocketCode}`}
                          value={creditLocalText}
                          onChange={(e) => setCreditLocalText(sanitizeDecimalInput(e.target.value, { allowLocalThousands: true }))}
                          onPaste={(e) => {
                            e.preventDefault();
                            setCreditLocalText(sanitizeDecimalInput(e.clipboardData?.getData('text') ?? '', { allowLocalThousands: true }));
                          }}
                          disabled={isProcessing || availablePocketLocal <= 0}
                        />
                        <button
                          type="button"
                          className="cxc-pay-pocket-add"
                          disabled={isProcessing || availablePocketLocal <= 0 || mixedRemainingDueUSD <= 0}
                          onClick={() => handleAddCreditMixLine(localPocketCode)}
                        >
                          <Plus size={13} aria-hidden="true" /> Saldo {localPocketSymbol}
                        </button>
                      </div>
                    </div>
                  )}
                </div>

                {hasMixedLines && (
                  <div className="adv-mixed-list">
                    {mixedLines.map((line) => {
                      const equivalent = formatMixedLegEquivalent(line);
                      return (
                        <div key={line.uid} className="adv-mixed-row">
                          <span className="cxc-pay-mix-label">
                            <strong>{line.methodName}</strong>
                            {line.referenceNumber ? ` · ${line.referenceNumber}` : ''}
                          </span>
                          <span className="cxc-pay-mix-amounts">
                            <strong>{formatMixedLegAmount(line)}</strong>
                            {equivalent && <span className="cxc-pay-mix-equiv">≈ {equivalent}</span>}
                            <button
                              type="button"
                              className="cxc-pay-mix-remove"
                              onClick={() => setMixedLines((prev) => prev.filter((x) => x.uid !== line.uid))}
                              aria-label={`Quitar ${line.methodName}`}
                              title="Quitar"
                              disabled={isProcessing}
                            >
                              <Trash2 size={13} aria-hidden="true" />
                            </button>
                          </span>
                        </div>
                      );
                    })}
                  </div>
                )}
              </div>
            )}

            {/* BANDA 2C: TARJETA DATOS DEL ABONO */}
            <section className="cxc-pay-card">
              <div className="cxc-pay-card-head">
                <h3 className="cxc-pay-card-title">Datos del abono</h3>
                {(() => {
                  const targets = allocationMode === 'explicit'
                    ? invoices.filter((inv) => selectedIds.includes(inv.receivableId))
                    : invoices;
                  if (!targets.length) return null;
                  const critical = [...targets].sort(
                    (a, b) => (Number(a?.remainingPaymentSlots ?? 20)) - (Number(b?.remainingPaymentSlots ?? 20))
                  )[0];
                  const maxSlots = Number(critical?.maxPaymentsPerOrder) > 0 ? Number(critical.maxPaymentsPerOrder) : 20;
                  const usedSlots = Number.isFinite(Number(critical?.currentPaymentCount)) ? Number(critical.currentPaymentCount) : 0;
                  const remainingSlots = Number.isFinite(Number(critical?.remainingPaymentSlots))
                    ? Number(critical.remainingPaymentSlots)
                    : Math.max(0, maxSlots - usedSlots);
                  const suffix = remainingSlots <= 0
                    ? ' — límite máximo alcanzado.'
                    : (remainingSlots === 1 ? ' — el último cupo debe liquidar el saldo.' : '');
                  return (
                    <span
                      className="text-xs text-muted"
                      role={remainingSlots <= 1 ? 'status' : undefined}
                      data-testid="cxc-payment-limit-badge"
                    >
                      Pagos: {usedSlots} / {maxSlots}{suffix}
                    </span>
                  );
                })()}
                {isDual && (
                  <span className="cxc-pay-live-conv">
                    Equivalente {isUsdInput ? localLabel : primaryLabel}:{' '}
                    <strong>
                      ≈ {isUsdInput
                        ? formatSecondary(typedEquivalent ? typedEquivalent.amountLocal : 0)
                        : formatPrimary(typedEquivalent ? typedEquivalent.amountUSD : 0)}
                    </strong>
                  </span>
                )}
              </div>

              <div className="cxc-pay-form-grid">
                <div className="cxc-pay-field">
                  <label className="cxc-pay-field-label" htmlFor={`${uid}-method`}>
                    Método de pago
                  </label>
                  <select
                    id={`${uid}-method`}
                    className="cxc-pay-select"
                    value={methodId}
                    onChange={handleMethodChange}
                    disabled={isProcessing || methods.length === 0}
                  >
                    <option value="">Seleccione método de pago</option>
                    {methods.map((method) => (
                      <option key={method.id} value={method.id}>
                        {method.name}{method.isCash ? ' (Efectivo)' : ''}
                      </option>
                    ))}
                  </select>
                </div>

                <div className="cxc-pay-field">
                  <label className="cxc-pay-field-label" htmlFor={`${uid}-amount`}>
                    Monto del abono ({inputLabel})
                  </label>
                  <div className="cxc-pay-amount-wrap">
                    <span className="cxc-pay-amount-prefix" aria-hidden="true">
                      {inputSymbol || inputLabel}
                    </span>
                    <input
                      id={`${uid}-amount`}
                      type="text"
                      inputMode="decimal"
                      maxLength={isUsdInput ? 15 : 18}
                      className="cxc-pay-amount-input"
                      placeholder="0,00"
                      value={amountText}
                      onChange={(e) => {
                        setAmountText(isUsdInput
                          ? sanitizeDecimalInput(e.target.value)
                          : sanitizeDecimalInput(e.target.value, { allowLocalThousands: true }));
                        setSubmitError(null);
                      }}
                      onPaste={(e) => {
                        e.preventDefault();
                        const pasted = e.clipboardData?.getData('text') ?? '';
                        setAmountText(isUsdInput
                          ? sanitizeDecimalInput(pasted)
                          : sanitizeDecimalInput(pasted, { allowLocalThousands: true }));
                        setSubmitError(null);
                      }}
                      onFocus={(e) => e.target.select()}
                      disabled={isProcessing}
                      data-autofocus=""
                    />
                  </div>
                </div>
              </div>

              <div className="cxc-pay-field cxc-pay-ref-field">
                <label className="cxc-pay-field-label" htmlFor={`${uid}-reference`}>
                  Referencia / comprobante {referenceRequired ? '*' : '(opcional)'}
                </label>
                <input
                  id={`${uid}-reference`}
                  type="text"
                  maxLength={100}
                  className={`cxc-pay-input${referenceRequired && referenceValidationError ? ' is-invalid' : ''}`}
                  placeholder={referenceRequired ? 'Ingrese el N° de referencia requerido (mín. 5)' : 'Ej: transferencia, recibo o nota'}
                  value={reference}
                  onChange={(e) => {
                    setReference(sanitizePaymentReferenceInput(e.target.value));
                    setSubmitError(null);
                  }}
                  disabled={isProcessing}
                  aria-required={referenceRequired ? 'true' : undefined}
                />
                {referenceRequired && referenceValidationError && (
                  <small className="cxc-pay-field-hint" role="alert">
                    {referenceValidationError}
                  </small>
                )}
              </div>

              <div className="cxc-pay-mix-add-row">
                <button
                  type="button"
                  className="ent-btn ent-btn-secondary ent-btn-sm cxc-pay-add-method"
                  disabled={isProcessing || !selectedMethod || singleAmountUSD <= 0 || Boolean(referenceValidationError)}
                  onClick={handleAddMethodMixLine}
                >
                  <Plus size={14} aria-hidden="true" /> Agregar método a pago mixto
                </button>
              </div>
            </section>

            {/* BANDA 2D: TARJETA OBLIGACIONES A IMPUTAR */}
            <section className="cxc-pay-card">
              <div className="cxc-pay-card-head">
                <h3 className="cxc-pay-card-title">Obligaciones a imputar</h3>
                <span className="cxc-pay-card-hint">
                  {isExplicitAllocation
                    ? 'Selecciona las facturas a las que deseas imputar el abono.'
                    : 'Se aplicará de la factura más antigua a la más reciente.'}
                </span>
              </div>

              {invoices.length === 0 ? (
                <p className="cxc-pay-empty-invoices">El cliente no tiene facturas abiertas para imputar.</p>
              ) : (
                <div className="cxc-pay-invoice-list" role="group" aria-label="Facturas abiertas del cliente">
                  {invoices.map((invoice) => {
                    const isChecked = isExplicitAllocation
                      ? selectedIds.includes(invoice.receivableId)
                      : true;
                    const invoiceNum = invoice.invoiceNumber
                      ? `F${String(invoice.invoiceNumber).padStart(5, '0')}`
                      : `V${invoice.saleId}`;
                    const invoiceLocal = receivableBsSProyeccion(invoice.balanceUSD, todayRate);
                    return (
                      <div
                        key={invoice.receivableId}
                        className={`cxc-pay-invoice-item${isExplicitAllocation && isChecked ? ' is-selected' : ''}${!isExplicitAllocation ? ' is-fifo' : ''}`}
                      >
                        <div className="cxc-pay-invoice-row">
                          <label className="cxc-pay-invoice-main">
                            <div className="cxc-pay-invoice-left">
                              <input
                                type="checkbox"
                                className="cxc-pay-checkbox"
                                checked={isChecked}
                                onChange={() => toggleInvoice(invoice.receivableId)}
                                disabled={!isExplicitAllocation || isProcessing}
                              />
                              <strong className="cxc-pay-invoice-num">{invoiceNum}</strong>
                              <span className={`cxc-pay-status-pill${invoice.isOverdue ? ' is-overdue' : ' is-vigente'}`}>
                                {invoice.isOverdue ? 'Vencida' : 'Vigente'}
                              </span>
                              <span className="cxc-pay-invoice-due">
                                Vence: {formatDateVe(invoice.dueDateUtc)}
                              </span>
                            </div>
                            <div className="cxc-pay-invoice-right">
                              <strong className="cxc-pay-invoice-local">
                                {isDual ? formatSecondary(invoiceLocal) : formatPrimary(invoice.balanceUSD)}
                              </strong>
                              {isDual && (
                                <span className="cxc-pay-invoice-usd">{formatPrimary(invoice.balanceUSD)}</span>
                              )}
                            </div>
                          </label>
                          {_onViewOrderDetail && (
                            <button
                              type="button"
                              className="cxc-pay-detail-toggle"
                              onClick={() => _onViewOrderDetail(invoice)}
                              disabled={isProcessing}
                            >
                              <Eye size={13} aria-hidden="true" />
                              Ver detalle
                            </button>
                          )}
                        </div>
                      </div>
                    );
                  })}
                </div>
              )}

              {isExplicitAllocation && invoices.length > 0 && (
                <div className="cxc-pay-selected-summary">
                  Seleccionadas: <strong>{formatPrimary(selectedTotalUSD)}</strong>
                  {isDual && (
                    <span> ({formatSecondary(receivableBsSProyeccion(selectedTotalUSD, todayRate))})</span>
                  )}
                </div>
              )}
            </section>

            {/* BANNER DE VALIDACIÓN INLINE */}
            {bannerMessage && (
              <div className="cxc-pay-validation-banner" role="alert">
                <Info size={16} aria-hidden="true" />
                <span>{bannerMessage}</span>
              </div>
            )}
          </>
        )}
      </div>

      {/* BANDA 3: PIE FIJO */}
      <div className="cxc-pay-footer">
        <span className="cxc-pay-footer-total">
          Total a aplicar:{' '}
          <strong>{isDual ? formatSecondary(totalAbonoBsS) : formatPrimary(amountUSD)}</strong>
        </span>
        <div className="cxc-pay-footer-actions">
          <button
            type="button"
            className="cxc-pay-btn-cancel"
            onClick={onClose}
            disabled={isProcessing}
          >
            Cancelar
          </button>
          <button
            type="button"
            className="cxc-pay-btn-submit"
            onClick={handleSubmit}
            disabled={isProcessing || isLoading || Boolean(validationMessage)}
          >
            {isProcessing ? (
              <><Loader2 size={16} className="animate-spin" aria-hidden="true" /> Registrando...</>
            ) : (
              <><CheckCircle2 size={16} aria-hidden="true" /> Registrar Abono</>
            )}
          </button>
        </div>
      </div>
    </Modal>
  );
}
