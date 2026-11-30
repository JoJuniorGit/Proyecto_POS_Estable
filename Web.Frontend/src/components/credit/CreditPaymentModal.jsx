import { useCallback, useEffect, useId, useMemo, useState } from 'react';
import Modal from '../ui/Modal';
import { getCreditReceivables, registerCreditPayment } from '../../services/creditApi';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { isClaimConflictError } from '../../utils/resourceLock';
import {
  creditPaymentAmountFromUsd,
  creditPaymentAmountToUsd,
  creditPaymentRemaining,
  formatDateVe,
  isReceivableOpen,
  parseCreditAmount,
  receivableBsSProyeccion,
  requiresCreditPaymentReference,
  resolveCreditPaymentInputCurrency,
  validateCreditPaymentInput,
} from './creditLogic';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import { formatNumberEs } from '../../utils/formatters';
import { AlertCircle, Banknote, CheckCircle2, Eye, Info, Loader2, X } from 'lucide-react';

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

  const loadData = useCallback(async (id) => {
    setIsLoading(true);
    setLoadError(null);
    try {
      const [book, activeMethods] = await Promise.all([
        getCreditReceivables({ customerId: id }),
        getActivePaymentMethods(),
      ]);
      const openInvoices = (book?.items || []).filter((item) => isReceivableOpen(item));
      setInvoices(openInvoices);
      setMethods(activeMethods || []);
    } catch (err) {
      setInvoices([]);
      setMethods([]);
      setLoadError(err?.message || 'No se pudieron cargar las facturas del cliente.');
    } finally {
      setIsLoading(false);
    }
  }, []);

  useEffect(() => {
    if (!isOpen) return;
    setAmountText(formatNumberEs(0));
    setMethodId('');
    setReference('');
    setAllocationMode('fifo');
    setSelectedIds([]);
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
  const amountUSD = creditPaymentAmountToUsd(
    parseCreditAmount(amountText),
    inputCurrencyCode,
    todayRate,
    dueUSD
  );
  const inputLabel = isUsdInput ? primaryLabel : localLabel;
  const inputSymbol = isUsdInput ? (primarySymbol || primaryLabel) : (localSymbol || localLabel);
  const referenceRequired = requiresCreditPaymentReference(selectedMethod);
  const validationMessage = validateCreditPaymentInput({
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
  const amountLocal = receivableBsSProyeccion(amountUSD, todayRate);
  const remainingLocal = receivableBsSProyeccion(remainingUSD, todayRate);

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
        parseCreditAmount(amountText),
        inputCurrencyCode,
        todayRate
      );
      const nextAmount = creditPaymentAmountFromUsd(currentUsd, nextCurrency, todayRate);
      setAmountText(formatNumberEs(nextAmount > 0 ? nextAmount : 0));
    }

    setMethodId(nextMethodId);
    setSubmitError(null);
  };

  const handleSubmit = async () => {
    if (isProcessing) return;

    if (validationMessage) {
      setSubmitError(validationMessage);
      return;
    }

    setIsProcessing(true);
    setSubmitError(null);
    try {
      const result = await registerCreditPayment({
        customerId,
        amountUSD,
        paymentMethodId: selectedMethod.id,
        referenceNumber: reference.trim() || null,
        receivableIds: isExplicitAllocation ? selectedIds : [],
      }, null, { claimToken });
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
            <X size={18} />
          </button>
        </div>

        <p className="cxc-pay-subtitle">
          <strong>{customerName || 'Cliente'}</strong>
          {customerDocument ? ` · ${customerDocument}` : ''}
          {isDual && todayRate > 0 && (
            <>
              <span className="cxc-pay-sub-sep" aria-hidden="true">|</span>
              <span>
                Tasa del día: 1 {primaryLabel} = {formatNumberEs(todayRate)} {localLabel}
              </span>
            </>
          )}
        </p>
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
            <Loader2 size={18} className="animate-spin" /> Cargando facturas del cliente...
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
              <div className="cxc-pay-segmented" role="radiogroup" aria-label="Modo de imputación">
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

            {/* BANDA 2C: TARJETA DATOS DEL ABONO */}
            <section className="cxc-pay-card">
              <div className="cxc-pay-card-head">
                <h3 className="cxc-pay-card-title">Datos del abono</h3>
                {isDual && (
                  <span className="cxc-pay-live-conv">
                    Equivalente {isUsdInput ? localLabel : primaryLabel}:{' '}
                    <strong>≈ {isUsdInput ? formatSecondary(amountLocal) : formatPrimary(amountUSD)}</strong>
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
                      className="cxc-pay-amount-input"
                      placeholder="0.00"
                      value={amountText}
                      onChange={(e) => {
                        setAmountText(e.target.value);
                        setSubmitError(null);
                      }}
                      onFocus={(e) => e.target.select()}
                      disabled={isProcessing}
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
                  className="cxc-pay-input"
                  placeholder={referenceRequired ? 'Ingrese el N° de referencia requerido' : 'Ej: transferencia, recibo o nota'}
                  value={reference}
                  onChange={(e) => {
                    setReference(e.target.value);
                    setSubmitError(null);
                  }}
                  disabled={isProcessing}
                />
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
                          {onViewOrderDetail && (
                            <button
                              type="button"
                              className="cxc-pay-detail-toggle"
                              onClick={() => onViewOrderDetail(invoice)}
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
            <><Loader2 size={16} className="animate-spin" /> Registrando...</>
          ) : (
            <><CheckCircle2 size={16} /> Registrar Abono</>
          )}
        </button>
      </div>
    </Modal>
  );
}
