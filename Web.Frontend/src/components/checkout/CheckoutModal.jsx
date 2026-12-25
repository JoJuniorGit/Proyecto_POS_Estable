import { useRef, useState, useEffect, useCallback, useMemo, useImperativeHandle, forwardRef } from 'react';

import { bsToUsd } from '../../utils/money.js';
import { createCheckoutKeyHolder } from '../../utils/idempotency.js';
import Modal from '../ui/Modal';
import ConfirmModal from '../ui/ConfirmModal';
import PaymentForm from './PaymentForm';
import PaymentList from './PaymentList';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { completeSale, updateSaleCustomer, getCheckoutPreview } from '../../services/salesApi';
import { useCart } from '../../context/CartContext';
import { useExchangeRate } from '../../context/ExchangeRateContext';
import { useAuth } from '../../context/AuthContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';

import { MONETARY_MODE_DUAL } from '../../utils/monetaryProfile';
import CustomerSelectorCard from './CustomerSelectorCard';
import { Check, Loader2, PackageCheck } from 'lucide-react';
import './CheckoutModal.css';

export function buildCheckoutPreviewRequest({ saleId, exchangeRate, payments, overrideSale }) {
  const previousPayments = overrideSale
    ? (overrideSale.payments || []).map((p) => ({
        paymentMethodId: p.paymentMethodId,
        amount: p.amount || 0,
        amountBsS: p.amountBsS || 0,
      }))
    : [];

  const currentPayments = (payments || []).map((p) => ({
    paymentMethodId: p.methodId,
    amount: p.amountUsd,
    amountBsS: p.amountBsS,
    amountLocal: p.amountBsS,
    referenceNumber: p.reference,
  }));

  return {
    saleId,
    exchangeRate,
    payments: [...previousPayments, ...currentPayments],
  };
}

export function computeCheckoutGate({
  preview,
  previewSignature,
  currentSignature,
  previewFailed,
  hasValidPayments,
  isOverrideSale,
  isDefaultCust,
  isPendingPickup,
  hasReceivableCollectionLine = false,
}) {
  const isPreviewFresh = preview != null && !previewFailed && previewSignature != null && previewSignature === currentSignature;
  const isFullLiquidation = isPreviewFresh && preview.isFullyPaid === true;
  const isCustodyAllowed = isFullLiquidation && !isDefaultCust && !hasReceivableCollectionLine;
  const canFinalize = hasValidPayments
    && isPreviewFresh
    && (isOverrideSale ? true : isFullLiquidation)
    && (!isPendingPickup || isCustodyAllowed);
  const roundingAdjustment = isPreviewFresh ? preview.roundingAdjustment : null;

  return { isPreviewFresh, isFullLiquidation, isCustodyAllowed, canFinalize, roundingAdjustment };
}

/**
 * 8.186-T4 (S2/S3): USD EFECTIVO del TOTAL exhibido ("Ref: $") — server-first y sin matemática
 * de política en JS. Prioridad: 1) `effectiveTotalUSD` del preview fresco (misma firma que la
 * petición vigente; T3 garantiza la identidad con el TotalBsS devuelto); 2) `effectiveTotalUSD`
 * del SaleDto del carrito (venta normal, snapshot TotalBsS+AppliedRate); 3) inversa local de
 * display Bs.S/tasa (fallback documentado, solo si el servidor no envía el campo).
 * En cuentas abiertas (overrideSale) lo exhibido es un SALDO PENDIENTE: el USD efectivo del
 * preview/SaleDto corresponde a la venta completa, no al saldo, así que se conserva la inversa
 * local del Bs.S mostrado para no romper la identidad de display.
 * @returns {number} USD efectivo (el render lo fija a 2dp)
 */
export function resolveTotalEffectiveUsd({
  preview,
  isPreviewFresh,
  cartEffectiveTotalUSD,
  overrideSale,
  targetTotalBsS,
  targetTotalUSD,
  rateToUse,
}) {
  if (!overrideSale) {
    const previewEffective = Number(preview?.effectiveTotalUSD);
    if (isPreviewFresh && Number.isFinite(previewEffective) && previewEffective > 0) {
      return previewEffective;
    }

    const cartEffective = Number(cartEffectiveTotalUSD);
    if (Number.isFinite(cartEffective) && cartEffective > 0) {
      return cartEffective;
    }
  }

  return rateToUse > 0 ? bsToUsd(targetTotalBsS, rateToUse) : targetTotalUSD;
}

const CheckoutModal = forwardRef(function CheckoutModal({ isOpen, onClose, onSuccess, overrideSale = null, onCompleteSale = null }, ref) {
  const { currentSale, totalBsS: cartTotalBsS, totalUSD: cartTotalUSD, effectiveTotalUSD: cartEffectiveTotalUSD, resetCart, updateCustomer } = useCart();
  const { exchangeRate } = useExchangeRate();
  const { user } = useAuth();
  // 8.211-T4b2b1 (S9): los totales grandes usan la moneda local del perfil; la referencia
  // primaria (USD en Dual) solo se muestra cuando el régimen es bimonetario.
  const { mode, primaryCurrencyCode, formatPrimary, formatSecondary } = useMonetaryProfile();
  const isDual = mode === MONETARY_MODE_DUAL;

  const [methods, setMethods] = useState([]);
  const [payments, setPayments] = useState([]);
  const [isPendingPickup, setIsPendingPickup] = useState(false);
  const [isProcessing, setIsProcessing] = useState(false);
  const [error, setError] = useState(null);
  const [selectedSaleCustomer, setSelectedSaleCustomer] = useState(null);
  const [showDiscardConfirm, setShowDiscardConfirm] = useState(false);
  const [preview, setPreview] = useState(null);
  const [previewSignature, setPreviewSignature] = useState(null);
  const [previewFailed, setPreviewFailed] = useState(false);
  const checkoutKeyHolderRef = useRef(null);
  const customerSelectorRef = useRef(null);
  if (!checkoutKeyHolderRef.current) {
    checkoutKeyHolderRef.current = createCheckoutKeyHolder();
  }

  const handleRequestClose = useCallback(() => {
    if (payments.length > 0) {
      setShowDiscardConfirm(true);
      return false;
    }
    checkoutKeyHolderRef.current.reset();
    onClose?.();
    return true;
  }, [onClose, payments.length]);

  useImperativeHandle(ref, () => ({
    requestClose: handleRequestClose,
    hasPayments: payments.length > 0,
  }), [handleRequestClose, payments.length]);

  // Determinar la venta a procesar (priorizando actualización local en la sesión de cobro)
  const activeSale = selectedSaleCustomer || overrideSale || currentSale;
  
  // Saldo base a cobrar (en USD)
  const targetTotalUSD = overrideSale 
    ? (overrideSale.remainingBalanceUSD !== undefined ? overrideSale.remainingBalanceUSD : Math.max(0, (overrideSale.totalUSD || 0) - (overrideSale.totalPaidUSD || 0)))
    : cartTotalUSD;

  // Saldo base en Bs.S usando la tasa vigente del contexto y el total real de la venta
  const rateToUse = exchangeRate > 0 ? exchangeRate : (activeSale?.appliedRate || 1);
  const paidPreviousBsS = overrideSale 
    ? (overrideSale.payments || []).reduce((acc, p) => acc + (p.amountBsS > 0 ? p.amountBsS : (p.amount || 0) * (p.exchangeRate || rateToUse)), 0) 
    : 0;
  const targetTotalBsS = overrideSale 
    ? Math.max(0, (overrideSale.totalBsS !== undefined && overrideSale.totalBsS > 0 ? overrideSale.totalBsS : targetTotalUSD * rateToUse) - paidPreviousBsS)
    : cartTotalBsS;

  // Cargar métodos de pago activos
  useEffect(() => {
    if (!isOpen) return;
    let cancelled = false;
    setPayments([]);
    setIsPendingPickup(false);
    setError(null);
    setSelectedSaleCustomer(null);

    // 8.5-WEB3: reintento único ante fallo transitorio de payment-methods; error visible si persiste.
    const loadMethods = (attempt) => {
      getActivePaymentMethods()
        .then((res) => {
          if (cancelled) return;
          setMethods(res || []);
        })
        .catch((err) => {
          console.error('[CheckoutModal] Error al cargar métodos:', err);
          if (cancelled) return;
          if (attempt < 1) {
            setTimeout(() => loadMethods(attempt + 1), 800);
          } else {
            setError('No se pudieron cargar los métodos de pago. Verifique la conexión e intente nuevamente.');
          }
        });
    };
    loadMethods(0);

    return () => { cancelled = true; };
  }, [isOpen]);

  const paidBsS = payments.reduce((acc, p) => acc + p.amountBsS, 0);
  const paidUsd = payments.reduce((acc, p) => acc + p.amountUsd, 0);

  // Previsualización canónica del backend: redondeo fiscal, saldo, vuelto y estado de pago total
  const previewRequest = useMemo(
    () => buildCheckoutPreviewRequest({ saleId: activeSale?.id, exchangeRate: rateToUse, payments, overrideSale }),
    [activeSale?.id, rateToUse, payments, overrideSale]
  );
  const previewRequestSignature = useMemo(() => JSON.stringify(previewRequest), [previewRequest]);

  // 8.168 (CLEAN-05-RES): priorizar saldos restantes canónicos de checkout-preview cuando está sincronizado.
  const hasFreshPreview = preview != null && !previewFailed && previewSignature === previewRequestSignature;
  const remainingBsS = hasFreshPreview && typeof preview.remainingBalanceBsS === 'number'
    ? Math.max(0, preview.remainingBalanceBsS)
    : Math.max(0, targetTotalBsS - paidBsS);
  const remainingUsd = hasFreshPreview && typeof preview.remainingBalanceUSD === 'number'
    ? Math.max(0, preview.remainingBalanceUSD)
    : Math.max(0, targetTotalUSD - paidUsd);

  // Sincronización USD efectivo (ANEXO XII / 8.186-T4): el $ de referencia del TOTAL es el
  // inverso del Bs.S EFECTIVO que se cobra (no la suma canónica de precios base), tomado del
  // servidor (preview fresco → SaleDto del carrito) con inversa local solo como fallback de
  // display. Gates y saldos canónicos intactos.
  const effectiveTotalUsd = resolveTotalEffectiveUsd({
    preview,
    isPreviewFresh: hasFreshPreview,
    cartEffectiveTotalUSD,
    overrideSale,
    targetTotalBsS,
    targetTotalUSD,
    rateToUse,
  });
  const effectiveRemainingUsd = rateToUse > 0 ? bsToUsd(remainingBsS, rateToUse) : remainingUsd;

  useEffect(() => {
    if (!isOpen || !previewRequest.saleId) {
      setPreview(null);
      setPreviewSignature(null);
      return;
    }

    let cancelled = false;
    setPreviewFailed(false);
    getCheckoutPreview(previewRequest.saleId, previewRequest.exchangeRate, previewRequest.payments)
      .then((res) => {
        if (!cancelled) {
          if (!res) {
            setPreviewFailed(true);
            setPreview(null);
            setPreviewSignature(null);
          } else {
            setPreviewFailed(false);
            setPreview(res);
            setPreviewSignature(previewRequestSignature);
          }
        }
      })
      .catch((err) => {
        console.error('[CheckoutModal] Error al obtener previsualización de cobro:', err);
        if (!cancelled) {
          setPreviewFailed(true);
          setPreview(null);
          setPreviewSignature(null);
        }
      });

    return () => { cancelled = true; };
  }, [isOpen, previewRequest, previewRequestSignature]);

  const hasValidPayments = payments.length > 0 && payments.every((p) => (p.amountBsS > 0 || p.amountUsd > 0));

  const custName = (activeSale?.customerName || '').toLowerCase();
  const isDefaultCust = !activeSale?.customerId || activeSale?.customer?.isDefault || custName.includes('consumidor final') || custName.includes('general');
  const hasReceivableCollectionLine = (activeSale?.items || []).some((item) => item.lineKind === 'ReceivableCollection');

  // 8.5-WEB1: Zero-trust en el redondeo fiscal. El ajuste canónico proviene EXCLUSIVAMENTE del
  // preview del backend; sin fallback local aproximado que pueda cerrar con vuelto distinto.
  // Venta normal POS: requiere al menos 1 pago y saldo cubierto. Cuentas Abiertas (overrideSale): permite abonos parciales con al menos 1 pago.
  const {
    isFullLiquidation,
    isCustodyAllowed,
    canFinalize,
    roundingAdjustment,
  } = computeCheckoutGate({
    preview,
    previewSignature,
    currentSignature: previewRequestSignature,
    previewFailed,
    hasValidPayments,
    isOverrideSale: !!overrideSale,
    isDefaultCust,
    isPendingPickup,
    hasReceivableCollectionLine,
  });

  const effectiveIsPendingPickup = isPendingPickup && isCustodyAllowed;

  const handleSelectCustomer = async (cust) => {
    if (!cust?.id) return;
    if (overrideSale) {
      const updated = await updateSaleCustomer(overrideSale.id, cust.id);
      setSelectedSaleCustomer(updated);
    } else {
      await updateCustomer(cust.id);
    }
  };

  const pendingPickupError = (isPendingPickup && isDefaultCust)
    ? 'Para registrar un apartado pagado (Mercancía en Custodia), se requiere seleccionar o crear un cliente real (Nombre, Cédula y Teléfono). Use el selector de la parte superior.'
    : null;

  const noPaymentsNotice = !hasValidPayments
    ? 'Agregue al menos un método de pago presionando "+ Agregar Pago" para procesar el cobro.'
    : (previewFailed
      ? 'No se pudo validar el cobro con el servidor. Verifique la conexión e intente nuevamente (la transacción no puede cerrarse sin la validación canónica).'
      : (!overrideSale && !isFullLiquidation ? 'El monto acumulado aún no cubre el 100% del total de la venta.' : null));

  const displayError = error || pendingPickupError;

  const handleAddPayment = (newPayment) => {
    setPayments((prev) => [...prev, newPayment]);
  };

  const handleRemovePayment = (targetPayment) => {
    // 8.5-WEB5: remover por uid estable (la key del PaymentList ya no es el índice).
    setPayments((prev) =>
      targetPayment?.uid
        ? prev.filter((p) => p.uid !== targetPayment.uid)
        : prev.filter((p) => p !== targetPayment)
    );
  };

  const buildRawPayments = () => payments.map((p) => ({
    paymentMethodId: p.methodId,
    amount: p.amountUsd,
    amountBsS: p.amountBsS,
    amountLocal: p.amountBsS,
    referenceNumber: p.reference,
  }));

  const handleFinalizeSale = async () => {
    if (!activeSale?.id || !canFinalize || !hasValidPayments) {
      setError('Debe agregar al menos un método de pago con monto válido antes de continuar.');
      return;
    }

    // Validación de Cliente para Mercancía en Custodia (Pendiente por Retirar)
    if (isPendingPickup && isDefaultCust) {
      setError('Para registrar un apartado pagado (Mercancía en Custodia), se requiere seleccionar o crear un cliente real (Nombre, Cédula y Teléfono). Asigne un cliente a la venta antes de continuar.');
      return;
    }

    setIsProcessing(true);
    setError(null);

    try {
      const rawPayments = buildRawPayments();

      if (onCompleteSale) {
        await onCompleteSale(rawPayments, roundingAdjustment, effectiveIsPendingPickup, checkoutKeyHolderRef.current.getOrCreateKey(), isFullLiquidation);
        checkoutKeyHolderRef.current.reset();
      } else {
        const invoiceNumber = await completeSale(
          activeSale.id,
          rateToUse,
          rawPayments,
          roundingAdjustment,
          user?.id,
          effectiveIsPendingPickup,
          checkoutKeyHolderRef.current.getOrCreateKey()
        );

        checkoutKeyHolderRef.current.reset();

        // Limpiar carrito e iniciar nueva venta (solo en venta normal del POS)
        let cartResetOk = true;
        if (!overrideSale) {
          // 8.5-WEB5: se honra el booleano de resetCart(); si la nueva venta no pudo iniciarse,
          // se notifica al caller para que no anuncie éxito con un currentSale obsoleto.
          cartResetOk = await resetCart();
          if (!cartResetOk) {
            console.warn('[CheckoutModal] Venta liquidada, pero el carrito no pudo iniciar una nueva venta.');
          }
        }

        if (onSuccess) {
          onSuccess(invoiceNumber, cartResetOk);
        }
      }
    } catch (err) {
      console.error('[CheckoutModal] Error al completar venta:', err);
      setError(err.message || 'Ocurrió un error al procesar la transacción.');
    } finally {
      setIsProcessing(false);
    }
  };

  const finalizeDisabled = isProcessing || !canFinalize || (isPendingPickup && (isDefaultCust || hasReceivableCollectionLine));

  return (
    <>
      <Modal 
        isOpen={isOpen} 
        onClose={handleRequestClose} 
        title={overrideSale ? (isFullLiquidation ? "Liquidar Pedido Completo" : "Liquidar / Registrar Abono al Pedido") : "Cobranza"} 
        maxWidth="560px"
      >
      <CustomerSelectorCard
        ref={customerSelectorRef}
        currentCustomer={activeSale?.customer || (activeSale?.customerName ? { id: activeSale.customerId, name: activeSale.customerName, cedulaOrRif: activeSale.customerCedula } : null)}
        isPendingPickup={effectiveIsPendingPickup}
        onSelectCustomer={handleSelectCustomer}
        disabled={isProcessing}
        readOnly={!!overrideSale}
      />

      <div className="checkout-summary-box">
        <div className="checkout-summary-row">
          <span>{overrideSale ? "Saldo Pendiente:" : "Total Venta:"}</span>
          <div className="text-right">
            <div className="font-bold color-primary chk-font-total">{formatSecondary(targetTotalBsS || 0)}</div>
            {isDual && (
              <div className="text-xs text-muted font-medium">Ref: {formatPrimary(effectiveTotalUsd)} {primaryCurrencyCode}</div>
            )}
          </div>
        </div>

        <div className="checkout-summary-row text-success">
          <span>Total Pagado Ahora:</span>
          <div className="text-right">
            <div className="font-bold chk-font-paid">{formatSecondary(paidBsS)}</div>
            {isDual && (
              <div className="text-xs text-muted font-medium">Ref: {formatPrimary(paidUsd)} {primaryCurrencyCode}</div>
            )}
          </div>
        </div>

        <div className="checkout-summary-row text-danger highlight">
          <span>Restante Tras Cobro:</span>
          <div className="text-right">
            <div className="font-bold chk-font-remaining">{formatSecondary(remainingBsS)}</div>
            {isDual && (
              <div className="text-xs text-muted font-medium">Ref: {formatPrimary(effectiveRemainingUsd)} {primaryCurrencyCode}</div>
            )}
          </div>
        </div>
      </div>

      <div className="checkout-section">
        <PaymentForm
          methods={methods}
          remainingBsS={remainingBsS}
          exchangeRate={rateToUse}
          onAddPayment={handleAddPayment}
        />
      </div>

      <div className="checkout-section">
        <PaymentList payments={payments} onRemovePayment={handleRemovePayment} />
      </div>

      <div className="checkout-section mt-3">
        <div className={`chk-pickup-box${isPendingPickup ? ' chk-pickup-box--pending' : ''}${(!isFullLiquidation || isDefaultCust || hasReceivableCollectionLine) ? ' chk-pickup-box--disabled' : ''}`}
        >
          <label className={`flex-align-center gap-2 cursor-pointer font-bold chk-pickup-label${isPendingPickup ? ' chk-pickup-label--pending' : ''}`}>
            <input
              type="checkbox"
              checked={isPendingPickup}
              disabled={!isFullLiquidation || isDefaultCust || hasReceivableCollectionLine}
              onChange={(e) => setIsPendingPickup(e.target.checked)}
              className={`chk-pickup-checkbox${(!isFullLiquidation || isDefaultCust || hasReceivableCollectionLine) ? ' chk-pickup-checkbox--disabled' : ''}`}
            />
            <span>📦 Mercancía en Custodia (Pendiente por Retirar)</span>
          </label>

          {!isFullLiquidation ? (
            <div className="text-xs text-warning mt-2 pl-6 chk-warning-note">
              ⚠️ Requiere pagar el 100% de la venta para poder enviar a Retiros Pendientes.
            </div>
          ) : isDefaultCust ? (
            <div className="text-xs text-warning mt-2 pl-6 chk-warning-note">
              ⚠️ Requiere seleccionar un cliente real (Nombre, Cédula y Teléfono) para activar la entrega posterior.
            </div>
          ) : hasReceivableCollectionLine ? (
            <div className="text-xs text-muted mt-2 pl-6 chk-info-note">
              La mercancía en custodia no está disponible en ventas que cobran deudas.
            </div>
          ) : isPendingPickup && (
            <div className="text-xs text-muted mt-2 pl-6 chk-info-note">
              El cliente cancela la factura al 100% en caja y deja los productos resguardados en el local para su retiro posterior. El inventario se descuenta inmediatamente.
            </div>
          )}
        </div>
      </div>

      <div className="checkout-footer">
        {displayError ? (
          <div className="alert alert-danger mb-3 chk-alert-note">
            {displayError}
          </div>
        ) : (noPaymentsNotice && (
          <div className="alert alert-warning mb-3 chk-alert-note">
            {noPaymentsNotice}
          </div>
        ))}

        <button
          type="button"
          className="btn btn-primary btn-lg btn-block"
          disabled={finalizeDisabled}
          onClick={handleFinalizeSale}
        >
          {isProcessing ? (
            <>
              <Loader2 className="animate-spin" size={20} /> Procesando...
            </>
          ) : effectiveIsPendingPickup ? (
            <>
              <PackageCheck size={20} /> Cobrar y Enviar a Retiros Pendientes
            </>
          ) : overrideSale ? (
                isFullLiquidation ? (
                  <>
                    <Check size={20} /> Liquidar Pedido
                  </>
                ) : (
                  <>
                    <Check size={20} /> Registrar Abono
                  </>
                )
              ) : (
                <>
                  <Check size={20} /> Cobrar y Finalizar
                </>
              )}
        </button>
      </div>
    </Modal>

    {/* Confirmación personalizada si intenta salir con al menos 1 pago registrado */}
    <ConfirmModal
      isOpen={showDiscardConfirm}
      onClose={() => setShowDiscardConfirm(false)}
      onConfirm={() => {
        setShowDiscardConfirm(false);
        setPayments([]);
        checkoutKeyHolderRef.current.reset();
        onClose?.();
      }}
      title="¿Cancelar cobro en curso?"
      message={isDual
        ? `Tiene ${payments.length} pago(s) registrado(s) por un monto de ${formatPrimary(paidUsd)} ${primaryCurrencyCode} (${formatSecondary(paidBsS)}). Si sale ahora, se descartarán los pagos ingresados.`
        : `Tiene ${payments.length} pago(s) registrado(s) por un monto de ${formatSecondary(paidBsS)}. Si sale ahora, se descartarán los pagos ingresados.`}
      cancelText="Continuar Cobro"
      confirmText="Descartar y Salir"
      variant="danger"
    />
  </>
  );
});

export default CheckoutModal;

