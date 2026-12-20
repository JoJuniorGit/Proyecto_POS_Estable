import { useRef, useState, useEffect, useCallback, useMemo, useImperativeHandle, forwardRef } from 'react';

import { bsToUsd, roundBs, roundUsd, roundUsd4 } from '../../utils/money.js';
import { formatNumberEs } from '../../utils/formatters';
import { sanitizeDecimalInput } from '../../utils/inputSanitizers';
import { createIdempotentAttemptHolder, makeUid } from '../../utils/idempotency.js';
import { normalizeOptionalPaymentReference } from '../../utils/paymentReference';
import { isUncertainRequestError } from '../../services/api';
import { resolveUserFacingError } from '../../utils/userFacingError';
import { isDefaultSaleCustomer } from '../../utils/customer';
import Modal from '../ui/Modal';
import ConfirmModal from '../ui/ConfirmModal';
import PaymentForm from './PaymentForm';
import PaymentList from './PaymentList';
import ChangeDistributionModal, {
  arePaymentsBsSOnly,
  shouldOpenChangeDistribution,
} from './ChangeDistributionModal';
import { getActivePaymentMethods } from '../../services/paymentApi';
import { completeSale, updateSaleCustomer, getCheckoutPreview, getSale } from '../../services/salesApi';
import {
  completeCreditSaleWithAuthorization,
  getCreditProfile,
  getCreditSaleReceipt,
} from '../../services/creditApi';
import { getCustomerBalances } from '../../services/customerCreditApi';
import {
  computeCreditCheckoutState,
  creditDueDate,
  creditOverLimitMessage,
  creditStatusLabel,
  formatDueDateDisplay,
  resolveCreditPocketProfile,
} from '../credit/creditLogic';
import { creditSaleReceiptFileName, saveReceiptBlob } from '../credit/receipts';
import { useCart } from '../../context/CartContext';
import { useExchangeRate } from '../../context/ExchangeRateContext';
import { useAuth } from '../../context/AuthContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { useExchangeReturn } from '../../context/ExchangeReturnContext';
import { useOptionalAuthorization } from '../authorization/AuthorizationProvider';
import {
  SHIFT_LOCK_MESSAGES,
  resolveShiftOperationalLockFlags,
  useShiftOperationalLocks,
} from '../../hooks/useShiftOperationalLocks';
import ShiftLockBanners from '../shared/ShiftLockBanners';
import { executeSalesReturnWithAuthorization } from '../../services/salesReturnAuthorization';
import {
  RETURN_RESOLUTION_TYPES,
  findReturnConfirmedAfterAttempt,
  getReturnsForSale,
} from '../../services/salesReturnApi';

import { MONETARY_MODE_DUAL, normalizeCurrencyCode } from '../../utils/monetaryProfile';
import CustomerSelectorCard from './CustomerSelectorCard';
import { AlertTriangle, ArrowLeftRight, Banknote, Check, Download, Loader2, Package, PackageCheck, Wallet, X } from 'lucide-react';
import './CheckoutModal.css';
import '../credit/credit.css';
import '../credit/credit-advances.css';
import '../returns/salesReturns.css';

export function buildCheckoutAttemptSignature({
  kind,
  saleId,
  payments,
  roundingAdjustment = 0,
  isPendingPickup = false,
  changeLegs = [],
}) {
  return JSON.stringify({
    kind,
    saleId: saleId ?? null,
    // La tasa viva queda fuera: un tick BCV no cambia la intención del cobro.
    roundingAdjustment: Number(roundingAdjustment) || 0,
    isPendingPickup: Boolean(isPendingPickup),
    payments: payments || [],
    changeLegs: changeLegs || [],
  });
}

export function isConfirmedCheckoutRejection(err) {
  const status = Number(err?.status);
  return Number.isFinite(status) && status >= 400 && status < 500;
}

/**
 * S4: la preferencia de vuelto automático viaja en el preview de checkout. Ausente o legacy
 * equivale a `true` para conservar el comportamiento previo.
 * @param {object | null | undefined} preview
 * @returns {boolean}
 */
export function resolveAutoBsSChangeEnabled(preview) {
  return preview?.autoBsSChangeEnabled !== false;
}

/**
 * S4/S7: el modal de distribución de vuelto se exige cuando hay vuelto y (la automatización está
 * apagada o los pagos tendidos incluyen USD/moneda no local). Con auto activo y pagos solo en
 * Bs.S el cierre sigue sin `changeLegs`.
 * @param {{ preview?: object | null, hasChangeDue?: boolean, payments?: Array, methods?: Array, localCurrencyCode?: string }} [options]
 * @returns {boolean}
 */
export function shouldOpenCheckoutChangeDistribution({
  preview,
  hasChangeDue = false,
  payments = [],
  methods = [],
  localCurrencyCode = 'VES',
} = {}) {
  return shouldOpenChangeDistribution({
    hasChangeDue,
    autoEnabled: resolveAutoBsSChangeEnabled(preview),
    paymentsAreBsSOnly: arePaymentsBsSOnly(payments, localCurrencyCode, methods),
  });
}

/**
 * #3: congela el intento de cobro (clave + snapshot con la tasa original) para que un reintento
 * tras timeout/5xx reenvíe exactamente el mismo payload aunque la tasa BCV haya cambiado.
 * La edición explícita de pagos/redondeo/custodia/vuelto cambia la firma y rota clave + snapshot.
 */
export function resolveCheckoutAttempt(attempt, {
  signature,
  idempotencyKey,
  exchangeRate,
  payments,
  roundingAdjustment = 0,
  isPendingPickup = false,
  changeLegs = [],
}) {
  if (
    attempt
    && attempt.signature === signature
    && attempt.idempotencyKey === idempotencyKey
    && attempt.payloadSnapshot
  ) {
    return attempt;
  }

  return {
    signature,
    idempotencyKey,
    payloadSnapshot: {
      exchangeRate: Number(exchangeRate) || 0,
      payments: (payments || []).map((payment) => ({ ...payment })),
      roundingAdjustment: Number(roundingAdjustment) || 0,
      isPendingPickup: Boolean(isPendingPickup),
      changeLegs: (changeLegs || []).map((leg) => ({ ...leg })),
    },
  };
}

/**
 * Identifies whether a checkout payment entry represents a USD-denominated payment
 * (e.g. Zelle, Efectivo USD, or USD Customer Credit pocket).
 * @param {object | null | undefined} payment
 * @returns {boolean}
 */
export function isUsdCheckoutPayment(payment) {
  if (!payment || typeof payment !== 'object') return false;
  const explicitCurrency = normalizeCurrencyCode(
    payment.customerCreditCurrency ?? payment.currency ?? payment.methodCurrency
  );
  if (explicitCurrency) {
    return explicitCurrency === 'USD';
  }
  return !(Number(payment.amountBsS) > 0) && Number(payment.amountUsd) > 0;
}

/**
 * Maps a UI payment item to the backend wire contract sending ONLY the native leg
 * entered by the cashier so rate changes never cause cross-leg inconsistency rejections.
 * @param {object} payment
 */
export function mapCheckoutPaymentToPayload(payment) {
  const isUsd = isUsdCheckoutPayment(payment);
  const nativeAmountUsd = isUsd ? (Number(payment?.amountUsd) || 0) : 0;
  const nativeAmountBsS = isUsd ? 0 : (Number(payment?.amountBsS) || 0);

  return {
    paymentMethodId: payment?.isCustomerCredit ? 0 : payment?.methodId,
    ...(payment?.customerCreditCurrency ? { customerCreditCurrency: payment.customerCreditCurrency } : {}),
    amount: nativeAmountUsd,
    amountBsS: nativeAmountBsS,
    amountLocal: nativeAmountBsS,
    referenceNumber: normalizeOptionalPaymentReference(payment?.reference),
  };
}

function extractBodyValidationMessage(body) {
  if (!body) return '';
  if (typeof body === 'string') return body.trim();
  if (typeof body !== 'object') return '';

  const direct = body.message || body.Message || body.detail || body.Detail;
  if (typeof direct === 'string' && direct.trim()) return direct.trim();

  if (Array.isArray(body.errors) && body.errors.length > 0) {
    return body.errors.join('; ').trim();
  }
  if (body.errors && typeof body.errors === 'object') {
    const joined = Object.values(body.errors).flat().filter(Boolean).join('; ').trim();
    if (joined) return joined;
  }

  const title = body.title || body.Title;
  return typeof title === 'string' && title.trim() ? title.trim() : '';
}

/**
 * Classifies checkout-preview failures so HTTP 400/422 business validation errors surface
 * the real server message instead of a misleading "Verifique la conexión" notice.
 * @param {any} err
 * @returns {{ isBusinessError: boolean, message: string | null }}
 */
/**
 * Surfaces the exact backend ProblemDetails detail/message for locked (423) and conflict
 * (409) responses even when the transport wrapped them in a generic HTTP error string.
 */
export function resolveCheckoutServerError(err, fallback = 'Ocurrió un error al procesar la transacción.') {
  if (!err) return fallback;
  const status = Number(err.status);
  const body = err.body && typeof err.body === 'object' ? err.body : null;
  const bodyMessage = body
    ? (body.message || body.Message || body.detail || body.Detail)
    : '';
  const direct = typeof err.message === 'string' ? err.message.trim() : '';
  const genericHttp = /^Error\s+\d{3}\s*:/i.test(direct) || /^Conflict$/i.test(direct);
  if ((status === 423 || status === 409 || !direct || genericHttp)
      && typeof bodyMessage === 'string' && bodyMessage.trim()) {
    return bodyMessage.trim();
  }
  return direct || fallback;
}

export function resolvePreviewFailureError(err) {
  if (!err) return { isBusinessError: false, message: null };

  const status = Number(err.status);
  const isNetwork = err.isNetworkError === true
    || status === 0
    || err.name === 'TimeoutError'
    || err.name === 'AbortError'
    || err.name === 'NetworkError';
  if (isNetwork) {
    return { isBusinessError: false, message: null };
  }

  const rawMsg = typeof err.message === 'string' ? err.message.trim() : '';
  const bodyMsg = extractBodyValidationMessage(err.body);
  const effectiveMsg = (!rawMsg || /^Error \d{3}:/i.test(rawMsg)) && bodyMsg
    ? bodyMsg
    : (rawMsg || bodyMsg);

  const translated = effectiveMsg ? resolveUserFacingError(effectiveMsg, '') : '';
  if (translated && translated !== effectiveMsg) {
    return { isBusinessError: false, message: null };
  }

  if (status === 400 || status === 422) {
    return {
      isBusinessError: true,
      message: effectiveMsg || 'El servidor rechazó la validación del cobro. Revise los montos o la tasa aplicada.',
    };
  }

  if (effectiveMsg) {
    return { isBusinessError: true, message: effectiveMsg };
  }

  return { isBusinessError: false, message: null };
}

export function buildCheckoutPreviewRequest({ saleId, exchangeRate, payments, overrideSale }) {
  const previousPayments = overrideSale
    ? (overrideSale.payments || []).map((p) => ({
        paymentMethodId: p.paymentMethodId ?? 0,
        ...(p.customerCreditCurrency ? { customerCreditCurrency: p.customerCreditCurrency } : {}),
        amount: p.amount || 0,
        amountBsS: p.amountBsS || 0,
      }))
    : [];

  const currentPayments = (payments || []).map(mapCheckoutPaymentToPayload);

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
}) {
  const isPreviewFresh = preview != null && !previewFailed && previewSignature != null && previewSignature === currentSignature;
  const isFullLiquidation = isPreviewFresh && preview.isFullyPaid === true;
  const isCustodyAllowed = isFullLiquidation && !isDefaultCust;
  const canFinalize = hasValidPayments
    && isPreviewFresh
    && (isOverrideSale ? true : isFullLiquidation)
    && (!isPendingPickup || isCustodyAllowed);
  const roundingAdjustment = isPreviewFresh ? preview.roundingAdjustment : null;

  return { isPreviewFresh, isFullLiquidation, isCustodyAllowed, canFinalize, roundingAdjustment };
}

/**
 * Regla de negocio: si el pago ya cubre el 100% del pedido, la operación es Contado aunque el
 * operador haya seleccionado Crédito por error. El modo Crédito solo aplica cuando queda un
 * remanente por financiar.
 * @param {{ isCreditMode?: boolean, isFullLiquidation?: boolean }} input
 * @returns {boolean}
 */
export function shouldSwitchCreditToCash({ isCreditMode = false, isFullLiquidation = false } = {}) {
  return Boolean(isCreditMode) && Boolean(isFullLiquidation);
}

/**
 * Lock matrix for checkout: sales lock blocks every sale and payment method; cash-only lock
 * blocks physical cash tenders/change while electronic methods remain fully usable.
 */
export function resolveCheckoutLockConstraints(locks) {
  const flags = resolveShiftOperationalLockFlags(locks);
  return {
    isSalesLocked: flags.isSalesLocked,
    isCashOperationsLocked: flags.isCashOperationsLocked,
    blockSales: flags.isSalesLocked,
    blockCashPayments: flags.isCashOperationsLocked,
    blockCashChange: flags.isCashOperationsLocked,
    allowElectronicPayments: flags.canAcceptElectronicPayments,
    allowCashPayments: flags.canAcceptCashPayments,
  };
}

/**
 * Fase 2 (Cambio por Mercancía): calcula neto aplicado desde la devolución,
 * diferencia a cobrar al cliente o excedente a acreditar en Saldo a Favor Bs.S,
 * y compuerta estricta de CLIENTE GENERAL cuando hay excedente sin cliente real.
 */
export function computeCheckoutExchangeState({
  isExchangeMode = false,
  cartTotalBsS = 0,
  availableCreditBsS = 0,
  paidBsS = 0,
  isDefaultCust = true,
  isPendingPickup = false,
  hasValidPayments = false,
  itemCount = 0,
} = {}) {
  if (!isExchangeMode) {
    return {
      isExchangeMode: false,
      creditAvailableBsS: 0,
      appliedCreditBsS: 0,
      differenceBsS: 0,
      surplusBsS: 0,
      remainingBsS: 0,
      changeBsS: 0,
      needsPayment: false,
      surplusBlockedByGeneral: false,
      canFinalize: false,
    };
  }

  const total = Math.max(0, roundBs(Number(cartTotalBsS) || 0));
  const credit = Math.max(0, roundBs(Number(availableCreditBsS) || 0));
  const paid = Math.max(0, roundBs(Number(paidBsS) || 0));
  const appliedCreditBsS = Math.min(total, credit);
  const differenceBsS = Math.max(0, roundBs(total - appliedCreditBsS));
  const surplusBsS = Math.max(0, roundBs(credit - total));
  const remainingBsS = Math.max(0, roundBs(differenceBsS - paid));
  const changeBsS = Math.max(0, roundBs(paid - differenceBsS));
  const needsPayment = differenceBsS > 0.009;
  const surplusBlockedByGeneral = surplusBsS > 0.009 && Boolean(isDefaultCust);
  const isCovered = remainingBsS <= 0.009;
  const hasRequiredPayments = !needsPayment || hasValidPayments;
  const custodyValid = !isPendingPickup || !isDefaultCust;
  const canFinalize = itemCount > 0 && !surplusBlockedByGeneral && isCovered && hasRequiredPayments && custodyValid;

  return {
    isExchangeMode: true,
    creditAvailableBsS: credit,
    appliedCreditBsS,
    differenceBsS,
    surplusBsS,
    remainingBsS,
    changeBsS,
    needsPayment,
    surplusBlockedByGeneral,
    canFinalize,
  };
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

  // El inverso local es sólo display: se fija a 2dp aunque bsToUsd conserve 4dp contables.
  return rateToUse > 0 ? roundUsd(bsToUsd(targetTotalBsS, rateToUse)) : targetTotalUSD;
}

/**
 * LOTE 22C (S5): fuente única del total Bs.S exhibido en el checkout. Con un preview fresco se usa
 * el `totalBsS` recalculado por el servidor a la tasa vigente; nunca el total persistido de la
 * venta a una tasa vieja. Cambio por Mercancía y cuentas abiertas conservan su saldo base actual.
 * @returns {number}
 */
export function resolveDisplayTotalBsS({
  preview,
  hasFreshPreview,
  isExchangeMode,
  overrideSale,
  cartTotalBsS,
  targetTotalBsS,
}) {
  if (isExchangeMode || overrideSale) return targetTotalBsS;
  if (hasFreshPreview) {
    const freshTotal = Number(preview?.totalBsS);
    if (Number.isFinite(freshTotal) && freshTotal > 0) return freshTotal;
  }
  return cartTotalBsS;
}

/**
 * Deriva el vuelto canónico desde el preview fresco del backend en ventas regulares de contado.
 * Se suprime en Cambio por Mercancía (usa su propia tarjeta), cuentas abiertas y modo Crédito.
 */
export function resolveCheckoutChangeDue({
  preview,
  hasFreshPreview,
  isExchangeMode,
  overrideSale,
  effectiveCreditMode,
} = {}) {
  if (isExchangeMode || overrideSale || effectiveCreditMode || !hasFreshPreview || !preview) {
    return { changeDueBsS: 0, changeDueUsd: 0, hasChangeDue: false };
  }
  const changeDueBsS = typeof preview.changeDueBsS === 'number' ? Math.max(0, preview.changeDueBsS) : 0;
  const changeDueUsd = typeof preview.changeDueUSD === 'number' ? Math.max(0, preview.changeDueUSD) : 0;
  const hasChangeDue = changeDueBsS > 0.009 || changeDueUsd > 0.005;
  return { changeDueBsS, changeDueUsd, hasChangeDue };
}

/**
 * Tarjeta de balance del checkout. Exportada para verificar en SSR tanto los totales como el
 * vuelto canónico en regímenes Single y Dual sin duplicar marcado.
 */
export function CheckoutBalanceCard({
  overrideSale = null,
  displayTotalBsS = 0,
  effectiveTotalUsd = 0,
  paidBsS = 0,
  paidUsd = 0,
  remainingBsS = 0,
  effectiveRemainingUsd = 0,
  hasRemaining = false,
  changeDueBsS = 0,
  changeDueUsd = 0,
  hasChangeDue = false,
  isFullyPaid = false,
  roundingAdjustment = 0,
  cashBsSSettlementToleranceBsS = 1,
  saleUnderpaymentToleranceBsS,
  saleOverpaymentToleranceBsS,
  isDual = false,
  primaryCurrencyCode = 'USD',
  formatPrimary,
  formatSecondary,
}) {
  const numericRoundingAdjustment = Number(roundingAdjustment);
  const parsedCardCashTolerance = Number(cashBsSSettlementToleranceBsS);
  const fallbackCashTolerance = Number.isFinite(parsedCardCashTolerance) && parsedCardCashTolerance >= 0
    ? parsedCardCashTolerance
    : 1;
  const parsedUnderTol = Number(saleUnderpaymentToleranceBsS);
  const underTolerance = Number.isFinite(parsedUnderTol) && parsedUnderTol >= 0
    ? parsedUnderTol
    : fallbackCashTolerance;
  const parsedOverTol = Number(saleOverpaymentToleranceBsS);
  const overTolerance = Number.isFinite(parsedOverTol) && parsedOverTol >= 0
    ? parsedOverTol
    : 1;
  const hasRoundingAdjustment = Boolean(isFullyPaid)
    && !hasChangeDue
    && Number.isFinite(numericRoundingAdjustment)
    && Math.abs(numericRoundingAdjustment) >= 0.005
    && (numericRoundingAdjustment < 0
      ? Math.abs(numericRoundingAdjustment) <= underTolerance + 0.005
      : numericRoundingAdjustment <= overTolerance + 0.005);
  const displayRemainingBsS = hasRoundingAdjustment ? 0 : remainingBsS;
  const displayRemainingUsd = hasRoundingAdjustment ? 0 : effectiveRemainingUsd;
  const hasDisplayRemaining = hasRemaining && !hasRoundingAdjustment;
  const roundingAdjustmentText = hasRoundingAdjustment
    ? numericRoundingAdjustment < 0
      ? `Ajuste por impago tolerado: -${formatSecondary(Math.abs(numericRoundingAdjustment))}`
      : `Sobrepago retenido (sin vuelto): +${formatSecondary(numericRoundingAdjustment)}`
    : null;

  return (
    <div className="chk-card chk-balance">
      <div className="chk-balance-row">
        <span className="chk-balance-label">{overrideSale ? 'Saldo pendiente' : 'Total venta'}</span>
        <div className="chk-balance-values">
          <div className="font-bold chk-balance-main chk-font-total">{formatSecondary(displayTotalBsS || 0)}</div>
          {isDual && (
            <div className="text-xs text-muted font-medium">Ref: {formatPrimary(effectiveTotalUsd)} {primaryCurrencyCode}</div>
          )}
        </div>
      </div>

      <div className="chk-balance-row">
        <span className="chk-balance-label">Pagado ahora</span>
        <div className="chk-balance-values chk-tone-ok">
          <div className="font-bold chk-balance-main chk-font-paid">{formatSecondary(paidBsS)}</div>
          {isDual && (
            <div className="text-xs text-muted font-medium">Ref: {formatPrimary(paidUsd)} {primaryCurrencyCode}</div>
          )}
        </div>
      </div>

      <div className="chk-divider" />

      <div className="chk-balance-row">
        <span className="chk-balance-label">Restante tras cobro</span>
        <div className={`chk-balance-values ${hasDisplayRemaining ? 'chk-tone-danger' : 'chk-tone-ok'}`}>
          <div className="font-bold chk-balance-main chk-font-remaining">{formatSecondary(displayRemainingBsS)}</div>
          {isDual && (
            <div className="text-xs text-muted font-medium">Ref: {formatPrimary(displayRemainingUsd)} {primaryCurrencyCode}</div>
          )}
        </div>
      </div>

      {hasRoundingAdjustment && (
        <div className="chk-balance-row chk-rounding-adjustment" data-testid="checkout-cash-rounding-adjustment" role="status">
          <span className="chk-balance-label">{roundingAdjustmentText}</span>
        </div>
      )}

      {hasChangeDue && (
        <div className="chk-balance-row chk-balance-row--change" data-testid="checkout-change-due">
          <span className="chk-balance-label">Vuelto a entregar</span>
          <div className="chk-balance-values chk-tone-change">
            <div className="font-bold chk-balance-main chk-font-change">
              {formatSecondary(changeDueBsS > 0 ? changeDueBsS : changeDueUsd)}
            </div>
            {isDual && (
              <div className="text-xs text-muted font-medium">
                Ref: {formatPrimary(changeDueUsd)} {primaryCurrencyCode}
              </div>
            )}
          </div>
        </div>
      )}
    </div>
  );
}

/**
 * 8.187-T5 (S2/S4/S6): selector puro del modo Crédito del checkout web. Convierte el estado del
 * modal (preview canónico, perfil crediticio y totales exhibidos) en la vista de financiamiento:
 * monto financiado server-first, vencimiento estimado, bloqueos de perfil y sobregiro. En modo
 * Contado queda inerte (sin gates de crédito).
 */
export function resolveCheckoutCreditView({
  isCreditMode,
  hasRegisteredCustomer,
  isCreditProfileLoading,
  creditProfileError,
  creditProfile,
  hasFreshPreview,
  preview,
  fallbackFinancedUSD,
  fallbackFinancedBsS,
}) {
  if (!isCreditMode) {
    return {
      financedUSD: 0,
      financedBsS: 0,
      profileBlockMessage: null,
      isOverLimit: false,
      overLimitMessage: null,
      canFinalize: false,
      dueDate: null,
    };
  }

  const state = computeCreditCheckoutState({
    hasRegisteredCustomer,
    isLoadingProfile: isCreditProfileLoading,
    profileError: creditProfileError,
    profile: creditProfile,
    isPreviewFresh: hasFreshPreview,
    previewRemainingUSD: preview?.remainingBalanceUSD,
    previewRemainingBsS: preview?.remainingBalanceBsS,
    fallbackFinancedUSD,
    fallbackFinancedBsS,
  });

  return {
    ...state,
    dueDate: creditProfile ? creditDueDate(creditProfile.paymentTermDays) : null,
  };
}

/**
 * Paridad visual con el card de crédito del CheckoutDialog WPF: encabezado con el cliente y la
 * acción para cambiarlo, y cuatro métricas en una sola fila. Todos los importes y el estado
 * llegan resueltos desde el servidor/perfil; este componente solo los presenta.
 */
export function CheckoutCreditPanel({
  customerName,
  creditProfile,
  creditView,
  isCreditProfileLoading,
  isDual,
  formatPrimary,
  formatSecondary,
  onChangeCustomer,
  disabled = false,
  hasValidPayments = false,
}) {
  const hasProfile = creditProfile != null;
  const showFullCreditNote = !hasValidPayments
    && !isCreditProfileLoading
    && !creditView.overLimitMessage
    && !creditView.profileBlockMessage;

  return (
    <section className="credit-checkout-panel" aria-label="Crédito del cliente">
      <div className="credit-checkout-head">
        <div className="credit-checkout-customer">
          <Wallet size={17} aria-hidden="true" />
          <span className="credit-checkout-customer-name" title={customerName}>{customerName}</span>
        </div>
        <button
          type="button"
          className="btn btn-sm credit-checkout-change-btn"
          onClick={onChangeCustomer}
          disabled={disabled}
        >
          Cambiar cliente
        </button>
      </div>

      <dl className="credit-checkout-stats">
        <div className="credit-checkout-stat">
          <dt className="credit-checkout-stat-label">CRÉDITO DISPONIBLE</dt>
          <dd className="credit-checkout-stat-value credit-checkout-stat-value--available">
            {hasProfile ? formatPrimary(creditProfile.availableCreditUSD) : '—'}
          </dd>
        </div>
        <div className="credit-checkout-stat">
          <dt className="credit-checkout-stat-label">MONTO FINANCIADO</dt>
          <dd className="credit-checkout-stat-value" data-testid="credit-financed-usd">
            {formatPrimary(creditView.financedUSD)}
          </dd>
          {isDual && (
            <dd className="credit-checkout-stat-sub">{formatSecondary(creditView.financedBsS)}</dd>
          )}
        </div>
        <div className="credit-checkout-stat">
          <dt className="credit-checkout-stat-label">VENCIMIENTO</dt>
          <dd className="credit-checkout-stat-value" data-testid="credit-due-date">
            {formatDueDateDisplay(creditView.dueDate)}
          </dd>
        </div>
        <div className="credit-checkout-stat">
          <dt className="credit-checkout-stat-label">ESTADO CREDITICIO</dt>
          <dd className="credit-checkout-stat-status">
            {hasProfile ? creditStatusLabel(creditProfile.creditStatus) : '—'}
          </dd>
        </div>
      </dl>

      {hasProfile && (
        <p className="credit-checkout-terms">
          Plazo / gracia: {creditProfile.paymentTermDays} días / {creditProfile.creditGraceDays} días
        </p>
      )}

      {isCreditProfileLoading && (
        <p className="credit-checkout-loading">Consultando perfil crediticio...</p>
      )}

      {creditView.overLimitMessage && (
        <div className="alert alert-warning chk-alert-note credit-checkout-alert" role="alert">
          <AlertTriangle size={16} /> {creditView.overLimitMessage}
        </div>
      )}
      {!isCreditProfileLoading && !creditView.overLimitMessage && creditView.profileBlockMessage && (
        <div className="alert alert-warning chk-alert-note credit-checkout-alert" role="status">
          {creditView.profileBlockMessage}
        </div>
      )}
      {showFullCreditNote && (
        <p className="credit-checkout-note">
          Crédito total: se financia el 100% de la venta. Cargue un pago inicial para registrar un crédito mixto.
        </p>
      )}
    </section>
  );
}

const CheckoutModal = forwardRef(function CheckoutModal({ isOpen, onClose, onSuccess, overrideSale = null, onCompleteSale = null, initialOperationalLocks = null }, ref) {
  const { currentSale, totalBsS: cartTotalBsS, totalUSD: cartTotalUSD, effectiveTotalUSD: cartEffectiveTotalUSD, resetCart, updateCustomer } = useCart();
  const { exchangeRate } = useExchangeRate();
  const { user } = useAuth();
  const { locks: operationalLocks } = useShiftOperationalLocks({ initialLocks: initialOperationalLocks });
  const lockConstraints = resolveCheckoutLockConstraints(operationalLocks);
  const { isSalesLocked, isCashOperationsLocked } = lockConstraints;
  const exchangeCtx = useExchangeReturn();
  const authCtx = useOptionalAuthorization();
  // 8.211-T4b2b1 (S9): los totales grandes usan la moneda local del perfil; la referencia
  // primaria (USD en Dual) solo se muestra cuando el régimen es bimonetario.
  const { profile: monetaryProfile, mode, primaryCurrencyCode, formatPrimary, formatSecondary } = useMonetaryProfile();
  const isDual = mode === MONETARY_MODE_DUAL;
  const localCurrencyCode = normalizeCurrencyCode(
    isDual ? monetaryProfile?.secondaryCurrencyCode : monetaryProfile?.primaryCurrencyCode
  )
    || normalizeCurrencyCode(monetaryProfile?.secondaryCurrencyCode)
    || normalizeCurrencyCode(monetaryProfile?.primaryCurrencyCode)
    || 'VES';

  const [methods, setMethods] = useState([]);
  const [payments, setPayments] = useState([]);
  const [changeDistributionOpen, setChangeDistributionOpen] = useState(false);
  const [isPendingPickup, setIsPendingPickup] = useState(false);
  const [isProcessing, setIsProcessing] = useState(false);
  const [error, setError] = useState(null);
  const [selectedSaleCustomer, setSelectedSaleCustomer] = useState(null);
  const [showDiscardConfirm, setShowDiscardConfirm] = useState(false);
  const [preview, setPreview] = useState(null);
  const [previewSignature, setPreviewSignature] = useState(null);
  const [previewFailed, setPreviewFailed] = useState(false);
  const [previewError, setPreviewError] = useState(null);
  // T5 (Paso 11/12): modo de cobro Contado/Crédito y estado del perfil crediticio del cliente.
  const [paymentMode, setPaymentMode] = useState('cash');
  const [creditProfile, setCreditProfile] = useState(null);
  const [creditProfileError, setCreditProfileError] = useState(null);
  const [isCreditProfileLoading, setIsCreditProfileLoading] = useState(false);
  const [creditSuccess, setCreditSuccess] = useState(null);
  const [isDownloadingReceipt, setIsDownloadingReceipt] = useState(false);
  const [customerBalances, setCustomerBalances] = useState(null);
  const [creditUsdText, setCreditUsdText] = useState('');
  const [creditLocalText, setCreditLocalText] = useState('');
  const checkoutKeyHolderRef = useRef(null);
  const checkoutSaleIdRef = useRef(null);
  const checkoutAttemptRef = useRef(null);
  const submitLockRef = useRef(false);
  const customerSelectorRef = useRef(null);
  if (!checkoutKeyHolderRef.current) {
    checkoutKeyHolderRef.current = createIdempotentAttemptHolder();
  }

  const handleRequestClose = useCallback(() => {
    // Venta a crédito ya registrada: cerrar solo completa el flujo de éxito (no hay nada que descartar).
    if (creditSuccess) {
      checkoutKeyHolderRef.current.reset();
      checkoutAttemptRef.current = null;
      setCreditSuccess(null);
      if (onSuccess) onSuccess(creditSuccess.invoiceNumber, creditSuccess.cartResetOk);
      else onClose?.();
      return true;
    }
    if (payments.length > 0) {
      setShowDiscardConfirm(true);
      return false;
    }
    checkoutKeyHolderRef.current.reset();
    checkoutAttemptRef.current = null;
    onClose?.();
    return true;
  }, [creditSuccess, onSuccess, onClose, payments.length]);

  useImperativeHandle(ref, () => ({
    requestClose: handleRequestClose,
    hasPayments: payments.length > 0,
  }), [handleRequestClose, payments.length]);

  // Determinar la venta a procesar (priorizando actualización local en la sesión de cobro)
  const activeSale = selectedSaleCustomer || overrideSale || currentSale;

  // 13A.4 / S14: la clave no sobrevive al cierre del modal ni al cambio de venta.
  useEffect(() => {
    if (!isOpen) {
      checkoutKeyHolderRef.current.reset();
      checkoutAttemptRef.current = null;
      setChangeDistributionOpen(false);
    }
  }, [isOpen]);

  useEffect(() => {
    const saleId = activeSale?.id ?? null;
    if (checkoutSaleIdRef.current !== saleId) {
      checkoutSaleIdRef.current = saleId;
      checkoutKeyHolderRef.current.reset();
      checkoutAttemptRef.current = null;
    }
  }, [activeSale?.id]);

  // A live cash lock removes already-selected physical cash tenders so only electronic
  // payments remain usable; a sales lock cancels any open change-distribution step.
  useEffect(() => {
    if (!isCashOperationsLocked) return;
    setPayments((prev) => (
      prev.some((p) => p?.isCash === true)
        ? prev.filter((p) => p?.isCash !== true)
        : prev
    ));
  }, [isCashOperationsLocked]);

  useEffect(() => {
    if (isSalesLocked) {
      setChangeDistributionOpen(false);
    }
  }, [isSalesLocked]);

  const pendingExchange = !overrideSale ? (exchangeCtx?.pendingExchange ?? null) : null;
  const isExchangeMode = Boolean(pendingExchange);
  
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
    setChangeDistributionOpen(false);
    setIsPendingPickup(false);
    setError(null);
    setPreviewError(null);
    setSelectedSaleCustomer(null);
    // T5: reabrir el modal siempre arranca en Contado, sin perfil ni comprobante pendientes.
    setPaymentMode('cash');
    setCreditProfile(null);
    setCreditProfileError(null);
    setIsCreditProfileLoading(false);
    setCreditSuccess(null);
    setIsDownloadingReceipt(false);
    setCustomerBalances(null);
    setCreditUsdText('');
    setCreditLocalText('');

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

  // Previsualización canónica del backend: redondeo fiscal, saldo, vuelto y estado de pago total
  const previewRequest = useMemo(
    () => buildCheckoutPreviewRequest({ saleId: activeSale?.id, exchangeRate: rateToUse, payments, overrideSale }),
    [activeSale?.id, rateToUse, payments, overrideSale]
  );
  const previewRequestSignature = useMemo(() => JSON.stringify(previewRequest), [previewRequest]);

  // 8.168 (CLEAN-05-RES): priorizar saldos restantes canónicos de checkout-preview cuando está sincronizado.
  const hasFreshPreview = preview != null && !previewFailed && previewSignature === previewRequestSignature;
  const paidBsS = !isExchangeMode && !overrideSale && hasFreshPreview && typeof preview.totalPaidBsS === 'number'
    ? preview.totalPaidBsS
    : payments.reduce((acc, p) => acc + p.amountBsS, 0);
  const paidUsd = !isExchangeMode && !overrideSale && hasFreshPreview && typeof preview.totalPaidUSD === 'number'
    ? preview.totalPaidUSD
    : payments.reduce((acc, p) => acc + p.amountUsd, 0);
  const baseRemainingBsS = hasFreshPreview && typeof preview.remainingBalanceBsS === 'number'
    ? Math.max(0, preview.remainingBalanceBsS)
    : Math.max(0, targetTotalBsS - paidBsS);
  const baseRemainingUsd = hasFreshPreview && typeof preview.remainingBalanceUSD === 'number'
    ? Math.max(0, preview.remainingBalanceUSD)
    : Math.max(0, targetTotalUSD - paidUsd);
  // S5: el encabezado, los saldos y el formulario comparten el total del preview fresco.
  const displayTotalBsS = resolveDisplayTotalBsS({
    preview,
    hasFreshPreview,
    isExchangeMode,
    overrideSale,
    cartTotalBsS,
    targetTotalBsS,
  });

  useEffect(() => {
    if (!isOpen || !previewRequest.saleId || creditSuccess) {
      setPreview(null);
      setPreviewSignature(null);
      setPreviewError(null);
      return;
    }

    let cancelled = false;
    setPreviewFailed(false);
    setPreviewError(null);
    getCheckoutPreview(previewRequest.saleId, previewRequest.exchangeRate, previewRequest.payments)
      .then((res) => {
        if (!cancelled) {
          if (!res) {
            setPreviewFailed(true);
            setPreviewError(null);
            setPreview(null);
            setPreviewSignature(null);
          } else {
            setPreviewFailed(false);
            setPreviewError(null);
            setPreview(res);
            setPreviewSignature(previewRequestSignature);
          }
        }
      })
      .catch((err) => {
        console.error('[CheckoutModal] Error al obtener previsualización de cobro:', err);
        if (!cancelled) {
          const { message } = resolvePreviewFailureError(err);
          setPreviewFailed(true);
          setPreviewError(message);
          setPreview(null);
          setPreviewSignature(null);
        }
      });

    return () => { cancelled = true; };
  }, [isOpen, previewRequest, previewRequestSignature, creditSuccess]);

  const hasValidPayments = payments.length > 0 && payments.every((p) => (p.amountBsS > 0 || p.amountUsd > 0));

  const isDefaultCust = isDefaultSaleCustomer(activeSale);
  const hasRegisteredCustomer = Boolean(activeSale?.customerId) && !isDefaultCust;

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
  });

  const exchangeView = computeCheckoutExchangeState({
    isExchangeMode,
    cartTotalBsS: targetTotalBsS,
    availableCreditBsS: pendingExchange?.availableCreditBsS || 0,
    paidBsS,
    isDefaultCust,
    isPendingPickup,
    hasValidPayments,
    itemCount: activeSale?.items?.length || 0,
  });

  const remainingBsS = isExchangeMode ? exchangeView.remainingBsS : baseRemainingBsS;
  const remainingUsd = isExchangeMode
    ? (rateToUse > 0 ? bsToUsd(exchangeView.remainingBsS, rateToUse) : 0)
    : baseRemainingUsd;

  const effectiveTotalUsd = resolveTotalEffectiveUsd({
    preview,
    isPreviewFresh: hasFreshPreview,
    cartEffectiveTotalUSD,
    overrideSale,
    targetTotalBsS: displayTotalBsS,
    targetTotalUSD,
    rateToUse,
  });
  const effectiveRemainingUsd = rateToUse > 0 ? bsToUsd(remainingBsS, rateToUse) : remainingUsd;
  const effectiveIsFullLiquidation = isExchangeMode ? (exchangeView.remainingBsS <= 0.009 && (activeSale?.items?.length || 0) > 0) : isFullLiquidation;

  // T5 (S2/S4): el crédito también aplica al cierre de pedidos guardados; el backend acepta
  // OnHold en CompleteCreditSaleAsync y financia el remanente del pedido.
  const isCreditMode = paymentMode === 'credit';
  // Un pago completo convierte la operación a Contado de inmediato, incluso antes de que el
  // efecto sincronice el segmented control. En modo Cambio por Mercancía no aplica crédito CxC.
  const effectiveCreditMode = !isExchangeMode && isCreditMode && !effectiveIsFullLiquidation;
  const { changeDueBsS, changeDueUsd, hasChangeDue } = resolveCheckoutChangeDue({
    preview,
    hasFreshPreview,
    isExchangeMode,
    overrideSale,
    effectiveCreditMode,
  });
  const parsedCashTolerance = Number(preview?.cashBsSSettlementToleranceBsS);
  const cashBsSSettlementToleranceBsS = Number.isFinite(parsedCashTolerance) && parsedCashTolerance >= 0
    ? parsedCashTolerance
    : 1;
  const parsedSaleUnderTol = Number(preview?.saleUnderpaymentToleranceBsS);
  const saleUnderpaymentToleranceBsS = Number.isFinite(parsedSaleUnderTol) && parsedSaleUnderTol >= 0
    ? parsedSaleUnderTol
    : cashBsSSettlementToleranceBsS;
  const parsedSaleOverTol = Number(preview?.saleOverpaymentToleranceBsS);
  const saleOverpaymentToleranceBsS = Number.isFinite(parsedSaleOverTol) && parsedSaleOverTol >= 0
    ? parsedSaleOverTol
    : 1;
  const parsedChangeShortTol = Number(preview?.changeShortfallToleranceBsS);
  const changeShortfallToleranceBsS = Number.isFinite(parsedChangeShortTol) && parsedChangeShortTol >= 0
    ? parsedChangeShortTol
    : cashBsSSettlementToleranceBsS;
  const parsedChangeOverTol = Number(preview?.changeOverpaymentToleranceBsS);
  const changeOverpaymentToleranceBsS = Number.isFinite(parsedChangeOverTol) && parsedChangeOverTol >= 0
    ? parsedChangeOverTol
    : 1;
  const isServerFullyPaid = hasFreshPreview && preview?.isFullyPaid === true;
  const rawRoundingAdjustment = hasFreshPreview && Number.isFinite(Number(roundingAdjustment))
    ? Number(roundingAdjustment)
    : 0;
  const hasCashRoundingAdjustment = isServerFullyPaid
    && !hasChangeDue
    && Math.abs(rawRoundingAdjustment) >= 0.005
    && (rawRoundingAdjustment < 0
      ? Math.abs(rawRoundingAdjustment) <= saleUnderpaymentToleranceBsS + 0.005
      : rawRoundingAdjustment <= saleOverpaymentToleranceBsS + 0.005);
  const cashRoundingAdjustmentText = hasCashRoundingAdjustment
    ? rawRoundingAdjustment < 0
      ? `Ajuste por impago tolerado: -${formatSecondary(Math.abs(rawRoundingAdjustment))}`
      : `Sobrepago retenido (sin vuelto): +${formatSecondary(rawRoundingAdjustment)}`
    : null;

  useEffect(() => {
    if (shouldSwitchCreditToCash({ isCreditMode, isFullLiquidation })) {
      setPaymentMode('cash');
    }
  }, [isCreditMode, isFullLiquidation]);

  const creditView = resolveCheckoutCreditView({
    isCreditMode: effectiveCreditMode,
    hasRegisteredCustomer,
    isCreditProfileLoading,
    creditProfileError,
    creditProfile,
    hasFreshPreview,
    preview,
    fallbackFinancedUSD: effectiveRemainingUsd,
    fallbackFinancedBsS: remainingBsS,
  });

  // T5 (S1/S4): perfil crediticio del cliente registrado cuando se activa el modo Crédito.
  // El disponible, la mora y la utilización son cálculos del servidor: acá solo se consumen.
  useEffect(() => {
    if (!isOpen || !effectiveCreditMode || creditSuccess || !activeSale?.customerId || isDefaultCust) {
      setCreditProfile(null);
      setCreditProfileError(null);
      setIsCreditProfileLoading(false);
      return undefined;
    }

    let cancelled = false;
    const customerId = activeSale.customerId;
    setIsCreditProfileLoading(true);
    setCreditProfileError(null);
    getCreditProfile(customerId)
      .then((profile) => {
        if (!cancelled) setCreditProfile(profile);
      })
      .catch((err) => {
        console.error('[CheckoutModal] Error al cargar el perfil crediticio:', err);
        if (!cancelled) {
          setCreditProfile(null);
          setCreditProfileError(`No se pudo cargar el perfil crediticio: ${err.message}`);
        }
      })
      .finally(() => {
        if (!cancelled) setIsCreditProfileLoading(false);
      });

    return () => { cancelled = true; };
  }, [isOpen, effectiveCreditMode, creditSuccess, activeSale?.customerId, isDefaultCust]);

  useEffect(() => {
    if (!isOpen || creditSuccess || !activeSale?.customerId || isDefaultCust) {
      setCustomerBalances(null);
      return undefined;
    }

    const controller = new AbortController();
    getCustomerBalances(activeSale.customerId, controller.signal)
      .then((res) => {
        if (!controller.signal.aborted) setCustomerBalances(res || null);
      })
      .catch(() => {
        if (!controller.signal.aborted) setCustomerBalances(null);
      });
    return () => controller.abort();
  }, [isOpen, creditSuccess, activeSale?.customerId, isDefaultCust]);

  const effectiveIsPendingPickup = effectiveCreditMode ? false : (isPendingPickup && isCustodyAllowed);

  const handleSelectCustomer = async (cust) => {
    if (!cust?.id) return;
    setPayments((prev) => prev.filter((p) => !p.isCustomerCredit));
    if (overrideSale) {
      const updated = await updateSaleCustomer(overrideSale.id, cust.id);
      setSelectedSaleCustomer(updated);
    } else {
      await updateCustomer(cust.id);
    }
  };

  const creditPocket = resolveCreditPocketProfile(customerBalances, monetaryProfile);
  const localCreditCode = creditPocket.localCurrencyCode;
  const localCreditSymbol = creditPocket.localCurrencySymbol;
  const localCreditLabel = creditPocket.localCurrencyLabel;
  const primaryCreditCode = creditPocket.primaryCurrencyCode;
  const primaryCreditSymbol = creditPocket.primaryCurrencySymbol;
  const appliedCreditUsd = payments
    .filter((p) => p.isCustomerCredit && normalizeCurrencyCode(p.customerCreditCurrency) === 'USD')
    .reduce((acc, p) => acc + p.amountUsd, 0);
  const appliedCreditLocal = payments
    .filter((p) => p.isCustomerCredit && normalizeCurrencyCode(p.customerCreditCurrency) === localCreditCode)
    .reduce((acc, p) => acc + p.amountBsS, 0);
  const availableCreditUsd = Math.max(0, Number(customerBalances?.balanceUsd || 0) - appliedCreditUsd);
  const availableCreditLocal = Math.max(0, Number(customerBalances?.balanceLocal || 0) - appliedCreditLocal);
  const showCustomerCreditBanner = hasRegisteredCustomer
    && customerBalances?.isEligible !== false
    && ((creditPocket.showsUsdPocket && Number(customerBalances?.balanceUsd || 0) > 0)
      || (creditPocket.showsLocalPocket && Number(customerBalances?.balanceLocal || 0) > 0));

  const handleApplyCreditPocket = (currency) => {
    setError(null);
    if (currency === 'USD') {
      if (!creditPocket.showsUsdPocket || availableCreditUsd <= 0 || rateToUse <= 0) return;
      const typed = Number(String(creditUsdText || '').replace(',', '.')) || 0;
      const maxCoverUsd = remainingBsS > 0 ? bsToUsd(remainingBsS, rateToUse) : remainingUsd;
      const applyUsd = typed > 0
        ? roundUsd(typed)
        : Math.min(availableCreditUsd, roundUsd(maxCoverUsd));
      if (applyUsd <= 0) return;
      if (applyUsd > availableCreditUsd + 0.0001) {
        setError(`El cliente solo dispone de ${primaryCreditSymbol} ${availableCreditUsd.toFixed(2)} en el bolsillo ${primaryCreditCode}.`);
        return;
      }
      const applyBsS = Math.min(remainingBsS > 0 ? remainingBsS : Number.MAX_SAFE_INTEGER, roundBs(applyUsd * rateToUse));
      setPayments((prev) => [...prev, {
        uid: makeUid('cred-usd'),
        methodId: 0,
        isCustomerCredit: true,
        customerCreditCurrency: 'USD',
        methodName: `Saldo a Favor (${primaryCreditSymbol})`,
        isCash: false,
        amountUsd: applyUsd,
        amountBsS: applyBsS > 0 ? applyBsS : roundBs(applyUsd * rateToUse),
        reference: null,
      }]);
      setCreditUsdText('');
      return;
    }

    if (!creditPocket.showsLocalPocket || availableCreditLocal <= 0 || rateToUse <= 0) return;
    const typed = Number(String(creditLocalText || '').replace(',', '.')) || 0;
    const applyBsS = typed > 0
      ? roundBs(typed)
      : Math.min(availableCreditLocal, roundBs(remainingBsS));
    if (applyBsS <= 0) return;
    if (applyBsS > availableCreditLocal + 0.01) {
      setError(`El cliente solo dispone de ${localCreditSymbol} ${availableCreditLocal.toFixed(2)} en el bolsillo local.`);
      return;
    }
    const applyUsd = roundUsd4(bsToUsd(applyBsS, rateToUse));
    setPayments((prev) => [...prev, {
      uid: makeUid(`cred-${localCreditCode.toLowerCase()}`),
      methodId: 0,
      isCustomerCredit: true,
      customerCreditCurrency: localCreditCode,
      methodName: `Saldo a Favor (${localCreditSymbol})`,
      isCash: false,
      amountUsd: applyUsd,
      amountBsS: applyBsS,
      reference: null,
    }]);
    setCreditLocalText('');
  };

  // T5 (S1/S4): escritura administrativa del perfil desde la búsqueda de clientes del POS no
  // aplica acá: el modo Crédito solo lee el perfil y bloquea la venta si no es elegible.
  const pendingPickupError = (!effectiveCreditMode && isPendingPickup && isDefaultCust)
    ? 'Para registrar un apartado pagado (Mercancía en Custodia), se requiere seleccionar o crear un cliente real (Nombre, Cédula y Teléfono). Use el selector de la parte superior.'
    : null;

  const previewBusinessError = previewFailed && previewError ? previewError : null;
  const previewConnectionError = previewFailed && !previewError;

  const noPaymentsNotice = isExchangeMode
    ? (exchangeView.surplusBlockedByGeneral
        ? null
        : ((activeSale?.items?.length || 0) <= 0
            ? 'Agregue al menos un producto al carrito para completar el cambio por mercancía.'
            : (exchangeView.needsPayment && exchangeView.remainingBsS > 0.009
                ? 'Agregue el pago de la diferencia restante para completar el cambio.'
                : null)))
    : (effectiveCreditMode
        ? (previewConnectionError
            ? 'No se pudo validar el financiamiento con el servidor. Verifique la conexión e intente nuevamente (la transacción no puede cerrarse sin la validación canónica).'
            : null)
        : (!hasValidPayments
            ? 'Agregue al menos un método de pago presionando "+ Agregar pago" para procesar el cobro.'
            : (previewConnectionError
                ? 'No se pudo validar el cobro con el servidor. Verifique la conexión e intente nuevamente (la transacción no puede cerrarse sin la validación canónica).'
                : (!overrideSale && !isFullLiquidation ? 'El monto acumulado aún no cubre el 100% del total de la venta.' : null))));

  const displayError = error || pendingPickupError || previewBusinessError;

  const maxPaymentsPerOrder = Number(preview?.maxPaymentsPerOrder) > 0
    ? Number(preview.maxPaymentsPerOrder)
    : 20;
  const persistedPaymentCount = Number.isFinite(Number(preview?.currentPaymentCount))
    ? Number(preview.currentPaymentCount)
    : (Array.isArray(overrideSale?.payments) ? overrideSale.payments.filter((p) => Number(p?.amount) > 0 || Number(p?.amountBsS) > 0).length : 0);
  const queuedPaymentCount = payments.filter((p) => Number(p?.amountUsd) > 0 || Number(p?.amountBsS) > 0).length;
  const totalPaymentCount = persistedPaymentCount + queuedPaymentCount;
  const remainingPaymentSlots = Math.max(0, maxPaymentsPerOrder - totalPaymentCount);
  const isPaymentLimitReached = totalPaymentCount >= maxPaymentsPerOrder;
  const paymentLimitNotice = isPaymentLimitReached
    ? `Este pedido alcanzó el límite máximo de ${maxPaymentsPerOrder} pagos registrados.`
    : (remainingPaymentSlots === 1
      ? `Pagos: ${totalPaymentCount} / ${maxPaymentsPerOrder} — el último pago debe liquidar el saldo restante.`
      : '');

  const handleAddPayment = (newPayment) => {
    if (isSalesLocked) {
      setError(SHIFT_LOCK_MESSAGES.salesLocked);
      return;
    }
    if (isCashOperationsLocked && newPayment?.isCash === true) {
      setError(SHIFT_LOCK_MESSAGES.cashLocked);
      return;
    }
    if (isPaymentLimitReached) {
      setError(`Este pedido alcanzó el límite máximo de ${maxPaymentsPerOrder} pagos registrados.`);
      return;
    }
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

  const buildRawPayments = () => payments.map(mapCheckoutPaymentToPayload);

  /**
   * T5 (S2/S4/S5): cierre a crédito. Solo se envía el abono inicial (si existe); el remanente
   * queda como Cuenta por Cobrar y solo lo cobrado ingresa a caja. El 403 de sobregiro se
   * traduce a un mensaje claro que pide la autorización presencial desde una caja WPF.
   */
  const handleFinalizeCreditSale = async () => {
    if (isSalesLocked) {
      setError(SHIFT_LOCK_MESSAGES.salesLocked);
      return;
    }
    if (!activeSale?.id || !creditView.canFinalize) {
      setError('Revise el perfil crediticio y el monto financiado antes de continuar.');
      return;
    }

    setIsProcessing(true);
    setError(null);

    const saleId = activeSale.id;
    const rawPayments = buildRawPayments();
    const attemptSignature = buildCheckoutAttemptSignature({
      kind: 'complete-credit',
      saleId,
      payments: rawPayments,
    });
    const idempotencyKey = checkoutKeyHolderRef.current.getKey(attemptSignature);
    const checkoutAttempt = resolveCheckoutAttempt(checkoutAttemptRef.current, {
      signature: attemptSignature,
      idempotencyKey,
      exchangeRate: rateToUse,
      payments: rawPayments,
      roundingAdjustment: 0,
      isPendingPickup: false,
    });
    checkoutAttemptRef.current = checkoutAttempt;
    const frozenAttempt = checkoutAttempt.payloadSnapshot;
    const financed = {
      financedUSD: creditView.financedUSD,
      financedBsS: creditView.financedBsS,
      dueDate: creditView.dueDate,
    };

    const completeCreditSuccess = async (invoiceNumber) => {
      checkoutKeyHolderRef.current.reset();
      checkoutAttemptRef.current = null;

      // Limpiar carrito e iniciar nueva venta (mismo contrato del cierre de contado).
      let cartResetOk = true;
      if (!overrideSale) {
        cartResetOk = await resetCart();
        if (!cartResetOk) {
          console.warn('[CheckoutModal] Venta a crédito registrada, pero el carrito no pudo iniciar una nueva venta.');
        }
      }

      setCreditSuccess({
        saleId,
        invoiceNumber,
        cartResetOk,
        paidNowUsd: paidUsd,
        paidNowBsS: paidBsS,
        ...financed,
      });
    };

    try {
      const outcome = await completeCreditSaleWithAuthorization({
        saleId,
        exchangeRate: frozenAttempt.exchangeRate,
        payments: frozenAttempt.payments,
        cashierId: user?.id,
        idempotencyKey,
        customerId: creditProfile?.customerId ?? activeSale?.customerId ?? null,
        customerName: activeSale?.customerName ?? null,
        fallbackFinancedUSD: creditView.financedUSD,
        fallbackAvailableCreditUSD: creditProfile?.availableCreditUSD ?? 0,
        startWait: authCtx?.startWait,
      });

      if (outcome.ok) {
        await completeCreditSuccess(outcome.invoiceNumber);
        return;
      }

      const err = outcome.error;
      if (outcome.overLimitContext) {
        setError(creditOverLimitMessage({
          financedUSD: outcome.overLimitContext.financedUSD ?? creditView.financedUSD,
          availableCreditUSD: outcome.overLimitContext.availableCreditUSD ?? creditProfile?.availableCreditUSD ?? 0,
        }));
      } else if (err && isUncertainRequestError(err)) {
        // 13A.5 / S15: timeout o 422 con resultado incierto: reconciliar contra el servidor antes
        // de mostrar error. Si la venta ya se confirmó, se completa el flujo de éxito.
        try {
          const fresh = await getSale(saleId);
          if (fresh && String(fresh.status).toLowerCase() === 'completed') {
            await completeCreditSuccess(fresh.invoiceNumber);
            return;
          }
        } catch (reconcileErr) {
          console.warn('[CheckoutModal] No se pudo reconciliar la venta a crédito:', reconcileErr);
        }
        setError(resolveCheckoutServerError(err, outcome.message || 'Ocurrió un error al registrar la venta a crédito.'));
      } else {
        setError(resolveCheckoutServerError(err, outcome.message || 'Ocurrió un error al registrar la venta a crédito.'));
      }

      if (isConfirmedCheckoutRejection(err)) {
        checkoutKeyHolderRef.current.reset();
        checkoutAttemptRef.current = null;
      }
    } finally {
      setIsProcessing(false);
    }
  };

  const handleFinalizeExchange = async () => {
    if (isSalesLocked) {
      setError(SHIFT_LOCK_MESSAGES.salesLocked);
      return;
    }
    if (!pendingExchange || !exchangeView.canFinalize) {
      setError('Verifique el cliente y el monto de diferencia antes de confirmar el cambio.');
      return;
    }

    setIsProcessing(true);
    setError(null);
    try {
      const reassignCustomerId = (!isDefaultCust && activeSale?.customerId)
        ? activeSale.customerId
        : (pendingExchange.reassignCustomerId ?? null);

      const exchangeOrder = {
        priceListType: activeSale?.priceListType || 'Retail',
        isPendingPickup: effectiveIsPendingPickup,
        items: (activeSale?.items || []).map((item) => ({
          productId: item.productId,
          quantity: item.quantity,
          isCustomPrice: Boolean(item.isCustomPrice),
          customUnitPriceUsd: item.isCustomPrice ? (item.unitPrice ?? item.unitPriceUSD ?? null) : null,
          customUnitPriceLocal: item.isCustomPrice ? (item.unitPriceBsS ?? null) : null,
        })),
        payments: payments.map((p) => {
          const mapped = mapCheckoutPaymentToPayload(p);
          return {
            paymentMethodId: mapped.paymentMethodId,
            customerCreditCurrency: mapped.customerCreditCurrency || null,
            amount: mapped.amount,
            amountLocal: mapped.amountLocal,
            reference: mapped.referenceNumber || null,
          };
        }),
      };

      const attemptSignature = JSON.stringify({
        kind: 'sales-return-exchange',
        saleId: pendingExchange.originalSaleId,
        resolutionType: RETURN_RESOLUTION_TYPES.MerchandiseExchange,
        reasonCategory: Number(pendingExchange.reasonCategory ?? 1),
        notes: pendingExchange.notes ?? null,
        reassignCustomerId,
        items: pendingExchange.returnItems || [],
        exchangeOrder,
      });
      const idempotencyKey = checkoutKeyHolderRef.current.getKey(attemptSignature);
      const attemptStartedAt = Date.now();

      const outcome = await executeSalesReturnWithAuthorization({
        saleId: pendingExchange.originalSaleId,
        payload: {
          resolutionType: RETURN_RESOLUTION_TYPES.MerchandiseExchange,
          reasonCategory: Number(pendingExchange.reasonCategory ?? 1),
          notes: pendingExchange.notes ?? null,
          reassignCustomerId,
          items: pendingExchange.returnItems || [],
          exchangeOrder,
        },
        requestOptions: {
          idempotencyKey,
          claimToken: pendingExchange.claimContext?.claimToken ?? null,
          claimSession: pendingExchange.claimContext?.sessionId ?? null,
          requireActiveClaim: Boolean(pendingExchange.claimContext?.requireActiveClaim),
        },
        customerName: activeSale?.customerName || pendingExchange.customerName,
        fallbackTotalBsS: pendingExchange.totalReturnedBsS ?? pendingExchange.availableCreditBsS ?? 0,
        startWait: authCtx?.startWait,
      });

      if (!outcome.ok) {
        // 13A.5 / S15: si el cambio quedó incierto (timeout/422), reconciliar contra las
        // devoluciones ya registradas antes de empujar al cajero a repetirlo.
        if (isUncertainRequestError(outcome.error)) {
          try {
            const returns = await getReturnsForSale(pendingExchange.originalSaleId);
            const confirmed = findReturnConfirmedAfterAttempt(returns, attemptStartedAt);
            if (confirmed) {
              checkoutKeyHolderRef.current.reset();
              checkoutAttemptRef.current = null;
              const cartResetOk = await resetCart();
              if (onSuccess) {
                onSuccess({
                  exchangeReturn: confirmed,
                  invoiceNumber: confirmed.exchangeInvoiceNumber || confirmed.returnNumber,
                }, cartResetOk);
              }
              return;
            }
          } catch (reconcileErr) {
            console.warn('[CheckoutModal] No se pudo reconciliar el cambio por mercancía:', reconcileErr);
          }
        }
        setError(resolveCheckoutServerError(outcome.error, outcome.message || 'No se pudo completar el cambio por mercancía.'));
        return;
      }

      checkoutKeyHolderRef.current.reset();
      checkoutAttemptRef.current = null;
      const cartResetOk = await resetCart();
      if (!cartResetOk) {
        console.warn('[CheckoutModal] Cambio registrado, pero el carrito no pudo iniciar una nueva venta.');
      }
      if (onSuccess) {
        onSuccess(
          {
            exchangeReturn: outcome.result,
            invoiceNumber: outcome.result.exchangeInvoiceNumber || outcome.result.returnNumber,
          },
          cartResetOk
        );
      }
    } catch (err) {
      console.error('[CheckoutModal] Error al procesar cambio por mercancía:', err);
      setError(resolveCheckoutServerError(err, 'Ocurrió un error al procesar el cambio por mercancía.'));
    } finally {
      setIsProcessing(false);
    }
  };

  /**
   * Cierre efectivo de contado (venta normal o pedido guardado). Congela el intento con
   * `changeLegs` incluido para que un reintento del mismo cobro reutilice la misma clave.
   */
  const completeCashSale = async (changeLegs = []) => {
    const normalizedChangeLegs = (Array.isArray(changeLegs) ? changeLegs : []).map((leg) => ({
      paymentMethodId: leg.paymentMethodId,
      amount: Number(leg.amount) || 0,
      ...(leg.referenceNumber ? { referenceNumber: leg.referenceNumber } : {}),
    }));
    const rawPayments = buildRawPayments();
    const attemptSignature = buildCheckoutAttemptSignature({
      kind: 'complete-sale',
      saleId: activeSale.id,
      roundingAdjustment,
      isPendingPickup: effectiveIsPendingPickup,
      payments: rawPayments,
      changeLegs: normalizedChangeLegs,
    });
    const idempotencyKey = checkoutKeyHolderRef.current.getKey(attemptSignature);
    const checkoutAttempt = resolveCheckoutAttempt(checkoutAttemptRef.current, {
      signature: attemptSignature,
      idempotencyKey,
      exchangeRate: rateToUse,
      payments: rawPayments,
      roundingAdjustment,
      isPendingPickup: effectiveIsPendingPickup,
      changeLegs: normalizedChangeLegs,
    });
    checkoutAttemptRef.current = checkoutAttempt;
    const frozenAttempt = checkoutAttempt.payloadSnapshot;

    try {
      if (onCompleteSale) {
        await onCompleteSale(
          frozenAttempt.payments,
          frozenAttempt.roundingAdjustment,
          frozenAttempt.isPendingPickup,
          idempotencyKey,
          isFullLiquidation,
          frozenAttempt.exchangeRate
        );
        checkoutKeyHolderRef.current.reset();
        checkoutAttemptRef.current = null;
      } else {
        const invoiceNumber = await completeSale(
          activeSale.id,
          frozenAttempt.exchangeRate,
          frozenAttempt.payments,
          frozenAttempt.roundingAdjustment,
          user?.id,
          frozenAttempt.isPendingPickup,
          idempotencyKey,
          frozenAttempt.changeLegs
        );

        checkoutKeyHolderRef.current.reset();
        checkoutAttemptRef.current = null;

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
      return { ok: true };
    } catch (err) {
      console.error('[CheckoutModal] Error al completar venta:', err);
      if (isUncertainRequestError(err)) {
        // 13A.5 / S15: reconciliación post-timeout / 422 contra el estado real del servidor.
        try {
          const fresh = await getSale(activeSale.id);
          if (fresh && String(fresh.status).toLowerCase() === 'completed') {
            if (onCompleteSale) {
              // El replay con la MISMA clave devuelve el mismo resultado y permite al caller
              // mostrar su pantalla de éxito (pedido liquidado / abono registrado).
              try {
                await onCompleteSale(
                  frozenAttempt.payments,
                  frozenAttempt.roundingAdjustment,
                  frozenAttempt.isPendingPickup,
                  idempotencyKey,
                  isFullLiquidation,
                  frozenAttempt.exchangeRate
                );
                checkoutKeyHolderRef.current.reset();
                checkoutAttemptRef.current = null;
                return { ok: true };
              } catch (replayErr) {
                console.warn('[CheckoutModal] La venta está confirmada; el replay del caller falló:', replayErr);
              }
            }
            checkoutKeyHolderRef.current.reset();
            checkoutAttemptRef.current = null;
            if (!onCompleteSale && !overrideSale) {
              await resetCart();
            }
            if (onSuccess) {
              onSuccess(fresh.invoiceNumber, true);
            }
            return { ok: true };
          }
        } catch (reconcileErr) {
          console.warn('[CheckoutModal] No se pudo reconciliar la venta:', reconcileErr);
        }
      }
      if (isConfirmedCheckoutRejection(err)) {
        checkoutKeyHolderRef.current.reset();
        checkoutAttemptRef.current = null;
      }
      setError(resolveCheckoutServerError(err, 'Ocurrió un error al procesar la transacción.'));
      return { ok: false, error: resolveCheckoutServerError(err, 'Ocurrió un error al procesar la transacción.') };
    } finally {
      setIsProcessing(false);
    }
  };

  const handleConfirmChangeDistribution = async (changeLegs) => {
    if (submitLockRef.current) return;
    submitLockRef.current = true;
    try {
      if (isSalesLocked) {
        setError(SHIFT_LOCK_MESSAGES.salesLocked);
        throw new Error(SHIFT_LOCK_MESSAGES.salesLocked);
      }
      if (!activeSale?.id || !canFinalize || !hasValidPayments) {
        const message = 'Debe agregar al menos un método de pago con monto válido antes de continuar.';
        setError(message);
        throw new Error(message);
      }
      if (isCashOperationsLocked) {
        const legsUsePhysicalCash = (changeLegs || []).some((leg) => {
          const method = (methods || []).find((candidate) => String(candidate?.id) === String(leg?.paymentMethodId));
          return method?.isCash === true;
        });
        if (legsUsePhysicalCash) {
          const message = SHIFT_LOCK_MESSAGES.cashLocked;
          setError(message);
          throw new Error(message);
        }
      }
      setIsProcessing(true);
      setError(null);
      const result = await completeCashSale(changeLegs);
      if (!result?.ok) {
        throw new Error(result?.error || 'Ocurrió un error al procesar la transacción.');
      }
      setChangeDistributionOpen(false);
    } finally {
      submitLockRef.current = false;
    }
  };

  const handleCancelChangeDistribution = () => {
    if (isProcessing) return;
    setChangeDistributionOpen(false);
  };

  const handleFinalizeSale = async () => {
    if (submitLockRef.current) return;
    submitLockRef.current = true;
    try {
      if (isSalesLocked) {
        setError(SHIFT_LOCK_MESSAGES.salesLocked);
        return;
      }
      if (isCashOperationsLocked && payments.some((p) => p?.isCash === true)) {
        setError(SHIFT_LOCK_MESSAGES.cashLocked);
        return;
      }
      if (isExchangeMode) {
        await handleFinalizeExchange();
        return;
      }
      if (effectiveCreditMode) {
        await handleFinalizeCreditSale();
        return;
      }

      // Si el preview ya confirmó el 100% del pedido, la venta se cierra por el camino de contado
      // aunque el segmented control todavía marque Crédito en este render.
      if (isCreditMode) {
        setPaymentMode('cash');
      }

      if (!activeSale?.id || !canFinalize || !hasValidPayments) {
        setError('Debe agregar al menos un método de pago con monto válido antes de continuar.');
        return;
      }

      // Validación de Cliente para Mercancía en Custodia (Pendiente por Retirar)
      if (isPendingPickup && isDefaultCust) {
        setError('Para registrar un apartado pagado (Mercancía en Custodia), se requiere seleccionar o crear un cliente real (Nombre, Cédula y Teléfono). Asigne un cliente a la venta antes de continuar.');
        return;
      }

      // S4/S7: con vuelto vigente, el modal se exige si la auto-entrega Bs.S está apagada o si
      // los pagos incluyen USD/moneda no local. Con auto activo y pagos solo Bs.S se omite.
      if (shouldOpenCheckoutChangeDistribution({
        preview,
        hasChangeDue,
        payments,
        methods,
        localCurrencyCode,
      })) {
        setChangeDistributionOpen(true);
        return;
      }

      setIsProcessing(true);
      setError(null);
      await completeCashSale([]);
    } finally {
      submitLockRef.current = false;
    }
  };

  const handleDownloadCreditReceipt = async () => {
    if (!creditSuccess?.saleId) return;

    setIsDownloadingReceipt(true);
    setError(null);
    try {
      const blob = await getCreditSaleReceipt(creditSuccess.saleId);
      saveReceiptBlob(blob, creditSaleReceiptFileName(creditSuccess.invoiceNumber, creditSuccess.saleId));
    } catch (err) {
      console.error('[CheckoutModal] Error al descargar el comprobante de venta a crédito:', err);
      setError(err.message || 'No se pudo descargar el comprobante de venta a crédito.');
    } finally {
      setIsDownloadingReceipt(false);
    }
  };

  const finalizeDisabled = isProcessing
    || isSalesLocked
    || (isExchangeMode
      ? !exchangeView.canFinalize
      : (effectiveCreditMode
          ? !creditView.canFinalize
          : (!canFinalize || (isPendingPickup && isDefaultCust))));

  // T5 (S5): el comprobante de venta a crédito se ofrece apenas la venta queda registrada, antes
  // de cerrar el modal (mismo texto de factura que el resto del POS).
  if (creditSuccess) {
    return (
      <Modal
        isOpen={isOpen}
        onClose={handleRequestClose}
        title="Venta a Crédito Registrada"
        maxWidth="560px"
      >
        <div className="credit-success-panel">
          <div className="credit-success-badge">
            Factura N° {Number(creditSuccess.invoiceNumber) > 0 ? String(creditSuccess.invoiceNumber).padStart(6, '0') : creditSuccess.saleId}
          </div>
          <p className="credit-success-note">
            La venta quedó registrada como Cuenta por Cobrar: el inventario se descontó y solo el abono inicial ingresó a caja.
          </p>

          <dl className="credit-summary-list">
            <div className="credit-summary-row">
              <dt>Monto financiado:</dt>
              <dd>
                <strong>{formatPrimary(creditSuccess.financedUSD)}</strong>
                {isDual && <span className="text-muted"> ({formatSecondary(creditSuccess.financedBsS)})</span>}
              </dd>
            </div>
            <div className="credit-summary-row">
              <dt>Abono inicial cobrado:</dt>
              <dd>{formatPrimary(creditSuccess.paidNowUsd)} {isDual && <span className="text-muted">({formatSecondary(creditSuccess.paidNowBsS)})</span>}</dd>
            </div>
            <div className="credit-summary-row">
              <dt>Vencimiento estimado:</dt>
              <dd>{formatDueDateDisplay(creditSuccess.dueDate)}</dd>
            </div>
          </dl>

          {error && (
            <div className="alert alert-danger mb-3 chk-alert-note">
              <AlertTriangle size={16} /> {error}
            </div>
          )}

          <button
            type="button"
            className="btn btn-outline btn-block"
            onClick={handleDownloadCreditReceipt}
            disabled={isDownloadingReceipt}
          >
            {isDownloadingReceipt
              ? <><Loader2 className="animate-spin" size={18} /> Generando comprobante...</>
              : <><Download size={18} /> Descargar Comprobante de Venta a Crédito</>}
          </button>

          <button
            type="button"
            className="btn btn-primary btn-block btn-lg mt-2"
            onClick={handleRequestClose}
          >
            <Check size={20} /> Listo
          </button>
        </div>
      </Modal>
    );
  }

  const modalTitle = isExchangeMode
    ? `Cambio por Mercancía · Factura origen N° ${String(pendingExchange.originalInvoiceNumber || pendingExchange.originalSaleId).padStart(6, '0')}`
    : (overrideSale ? 'Liquidar / Registrar Abono' : 'Cobranza');
  const hasRemaining = remainingBsS > 0.009 && !isServerFullyPaid;
  const coversTotal = !effectiveCreditMode && hasValidPayments && !hasRemaining;
  const footerMessage = displayError
    ? { tone: 'error', text: displayError }
    : (isSalesLocked
      ? { tone: 'error', text: SHIFT_LOCK_MESSAGES.salesLocked }
      : (noPaymentsNotice
        ? { tone: 'neutral', text: noPaymentsNotice }
        : (hasCashRoundingAdjustment
          ? { tone: 'ok', text: cashRoundingAdjustmentText }
          : (coversTotal
            ? { tone: 'ok', text: 'Los pagos cubren el total. Ya puede finalizar.' }
            : { tone: 'neutral', text: 'Agregue los pagos y confirme para finalizar.' }))));
  const pickupBlocked = !effectiveIsFullLiquidation || isDefaultCust;

  return (
    <>
      <Modal
        isOpen={isOpen}
        onClose={handleRequestClose}
        hideHeader
        ariaLabel={modalTitle}
        maxWidth="860px"
        className="chk-modal"
      >
        <div className="chk-header">
          <div className="chk-header-left">
            <span className="chk-icon-badge" aria-hidden="true"><Banknote size={18} /></span>
            <h3 className="chk-title">{modalTitle}</h3>
            <CustomerSelectorCard
              ref={customerSelectorRef}
              compact
              currentCustomer={activeSale?.customer || (activeSale?.customerName ? { id: activeSale.customerId, name: activeSale.customerName, cedulaOrRif: activeSale.customerCedula } : null)}
              isPendingPickup={effectiveIsPendingPickup}
              onSelectCustomer={handleSelectCustomer}
              disabled={isProcessing}
              readOnly={!!overrideSale}
            />
          </div>
          <div className="chk-header-right">
            {/* T5 (S2): contado o crédito también al liquidar un pedido guardado. */}
            {!isExchangeMode && (
              <div className="chk-seg checkout-mode-toggle" role="group" aria-label="Modalidad de cobro">
                <button
                  type="button"
                  className={`chk-seg-btn${!effectiveCreditMode ? ' is-active' : ''}`}
                  onClick={() => setPaymentMode('cash')}
                  disabled={isProcessing}
                  aria-pressed={!effectiveCreditMode}
                >
                  Contado
                </button>
                <button
                  type="button"
                  className={`chk-seg-btn${effectiveCreditMode ? ' is-active' : ''}`}
                  onClick={() => setPaymentMode('credit')}
                  disabled={isProcessing || isFullLiquidation}
                  aria-pressed={effectiveCreditMode}
                >
                  Crédito (CxC)
                </button>
              </div>
            )}
            <button type="button" className="modal-close-btn chk-close" onClick={handleRequestClose} aria-label="Cerrar">
              <X size={18} />
            </button>
          </div>
        </div>

        <div className="chk-body">
          <ShiftLockBanners
            locks={operationalLocks}
            testIdPrefix="checkout"
            className="chk-lock-banners"
          />
          <div className="chk-col chk-col--left">
            {isExchangeMode && (
              <div className="sr-card">
                <p className="sr-card-label">Crédito por Devolución Aplicado ({localCreditLabel})</p>
                <div className="checkout-summary-row" style={{ marginBottom: '6px' }}>
                  <span>Total Nuevo Carrito:</span>
                  <strong>{formatSecondary(targetTotalBsS || 0)}</strong>
                </div>
                <div className="checkout-summary-row" style={{ marginBottom: '6px', color: 'var(--color-primary)' }}>
                  <span>Crédito Devolución Aplicado:</span>
                  <strong>- {formatSecondary(exchangeView.appliedCreditBsS)}</strong>
                </div>
                {exchangeView.surplusBsS > 0.009 ? (
                  <div className="checkout-summary-row" style={{ color: '#059669' }}>
                    <span>Excedente a Saldo a Favor (Bolsillo {localCreditLabel}):</span>
                    <strong>{formatSecondary(exchangeView.surplusBsS)}</strong>
                  </div>
                ) : (
                  <div className="checkout-summary-row">
                    <span>Diferencia Neta a Cobrar:</span>
                    <strong>{formatSecondary(exchangeView.differenceBsS)}</strong>
                  </div>
                )}
                {exchangeView.changeBsS > 0.009 && (
                  <div className="checkout-summary-row" style={{ marginTop: '6px', color: '#0284c7' }}>
                    <span>Vuelto sobre diferencia pagada:</span>
                    <strong>{formatSecondary(exchangeView.changeBsS)}</strong>
                  </div>
                )}
              </div>
            )}

            {isExchangeMode && exchangeView.surplusBlockedByGeneral && (
              <div className="sr-banner sr-banner--warn">
                <span>
                  El nuevo carrito es menor al crédito devuelto y <strong>CLIENTE GENERAL</strong> no puede acumular Saldo a Favor. Agregue mercancía o asigne un cliente registrado.
                </span>
                <button
                  type="button"
                  className="btn btn-primary btn-sm"
                  onClick={() => customerSelectorRef.current?.openPicker?.()}
                >
                  Seleccionar / Registrar Cliente
                </button>
              </div>
            )}

            <CheckoutBalanceCard
              overrideSale={overrideSale}
              displayTotalBsS={displayTotalBsS}
              effectiveTotalUsd={effectiveTotalUsd}
              paidBsS={paidBsS}
              paidUsd={paidUsd}
              remainingBsS={remainingBsS}
              effectiveRemainingUsd={effectiveRemainingUsd}
              hasRemaining={hasRemaining}
              changeDueBsS={changeDueBsS}
              changeDueUsd={changeDueUsd}
              hasChangeDue={hasChangeDue}
              isFullyPaid={isServerFullyPaid}
              roundingAdjustment={rawRoundingAdjustment}
              cashBsSSettlementToleranceBsS={cashBsSSettlementToleranceBsS}
              saleUnderpaymentToleranceBsS={saleUnderpaymentToleranceBsS}
              saleOverpaymentToleranceBsS={saleOverpaymentToleranceBsS}
              isDual={isDual}
              primaryCurrencyCode={primaryCurrencyCode}
              formatPrimary={formatPrimary}
              formatSecondary={formatSecondary}
            />

            {effectiveCreditMode && (
              <CheckoutCreditPanel
                customerName={hasRegisteredCustomer ? (activeSale?.customer?.name || activeSale?.customerName) : 'Sin cliente registrado'}
                creditProfile={creditProfile}
                creditView={creditView}
                isCreditProfileLoading={isCreditProfileLoading}
                isDual={isDual}
                formatPrimary={formatPrimary}
                formatSecondary={formatSecondary}
                onChangeCustomer={() => customerSelectorRef.current?.openPicker()}
                disabled={isProcessing}
                hasValidPayments={hasValidPayments}
              />
            )}

            {showCustomerCreditBanner && (
              <div className="chk-card chk-pockets">
                <div className="chk-card-title">
                  <Wallet size={15} aria-hidden="true" /> Saldo a Favor Disponible
                </div>
                {creditPocket.showsUsdPocket && (
                  <div className="chk-pocket-row">
                    <div className="chk-pocket-meta">
                      <span className="chk-pocket-label">Bolsillo {primaryCreditCode}</span>
                      <span className="chk-pocket-val">{primaryCreditSymbol} {formatNumberEs(availableCreditUsd)}</span>
                    </div>
                    <div className="chk-pocket-actions">
                      <input
                        type="text"
                        inputMode="decimal"
                        maxLength={15}
                        className="chk-pocket-input"
                        placeholder="Máx"
                        aria-label={`Monto a aplicar del bolsillo ${primaryCreditCode}`}
                        value={creditUsdText}
                        onChange={(e) => setCreditUsdText(sanitizeDecimalInput(e.target.value))}
                        onPaste={(e) => {
                          e.preventDefault();
                          setCreditUsdText(sanitizeDecimalInput(e.clipboardData?.getData('text') ?? ''));
                        }}
                        disabled={isProcessing}
                      />
                      <button
                        type="button"
                        className="chk-apply-btn"
                        disabled={isProcessing || availableCreditUsd <= 0 || remainingBsS <= 0}
                        onClick={() => handleApplyCreditPocket('USD')}
                      >
                        Aplicar
                      </button>
                    </div>
                  </div>
                )}

                {creditPocket.showsLocalPocket && (
                  <div className="chk-pocket-row">
                    <div className="chk-pocket-meta">
                      <span className="chk-pocket-label">Bolsillo {localCreditLabel}</span>
                      <span className="chk-pocket-val">{localCreditSymbol} {formatNumberEs(availableCreditLocal)}</span>
                    </div>
                    <div className="chk-pocket-actions">
                      <input
                        type="text"
                        inputMode="decimal"
                        maxLength={18}
                        className="chk-pocket-input"
                        placeholder="Máx"
                        aria-label={`Monto a aplicar del bolsillo ${localCreditLabel}`}
                        value={creditLocalText}
                        onChange={(e) => setCreditLocalText(sanitizeDecimalInput(e.target.value, { allowLocalThousands: true }))}
                        onPaste={(e) => {
                          e.preventDefault();
                          setCreditLocalText(sanitizeDecimalInput(e.clipboardData?.getData('text') ?? '', { allowLocalThousands: true }));
                        }}
                        disabled={isProcessing}
                      />
                      <button
                        type="button"
                        className="chk-apply-btn"
                        disabled={isProcessing || availableCreditLocal <= 0 || remainingBsS <= 0}
                        onClick={() => handleApplyCreditPocket(localCreditCode)}
                      >
                        Aplicar
                      </button>
                    </div>
                  </div>
                )}
              </div>
            )}

            {!effectiveCreditMode && (
              <div className={`chk-pickup-box${isPendingPickup ? ' chk-pickup-box--pending' : ''}${pickupBlocked ? ' chk-pickup-box--disabled' : ''}`}>
                <label className={`chk-pickup-label${isPendingPickup ? ' chk-pickup-label--pending' : ''}`}>
                  <input
                    type="checkbox"
                    checked={isPendingPickup}
                    disabled={pickupBlocked}
                    onChange={(e) => setIsPendingPickup(e.target.checked)}
                    className={`chk-pickup-checkbox${pickupBlocked ? ' chk-pickup-checkbox--disabled' : ''}`}
                  />
                  <Package size={18} className="chk-pickup-icon" aria-hidden="true" />
                  <span>Mercancía en Custodia (Pendiente por Retirar)</span>
                </label>

                {!effectiveIsFullLiquidation ? (
                  <div className="chk-pickup-note chk-warning-note">
                    Requiere pagar el 100% de la venta para enviar a Retiros Pendientes.
                  </div>
                ) : isDefaultCust ? (
                  <div className="chk-pickup-note chk-warning-note">
                    Requiere seleccionar un cliente real (Nombre, Cédula y Teléfono).
                  </div>
                ) : isPendingPickup && (
                  <div className="chk-pickup-note chk-info-note">
                    El cliente paga el 100% en caja y los productos quedan resguardados para su retiro. El inventario se descuenta de inmediato.
                  </div>
                )}
              </div>
            )}
          </div>

          <div className="chk-col chk-col--right">
            {(!isExchangeMode || exchangeView.needsPayment) ? (
              <PaymentForm
                methods={methods}
                remainingBsS={remainingBsS}
                remainingUsd={effectiveRemainingUsd}
                exchangeRate={rateToUse}
                onAddPayment={handleAddPayment}
                cashDisabled={isCashOperationsLocked}
                disabled={isSalesLocked}
                paymentLimitReached={isPaymentLimitReached}
                paymentLimitNotice={paymentLimitNotice}
              />
            ) : (
              <div className="sr-banner sr-banner--info">
                <span>El crédito de la devolución cubre el 100% del carrito de cambio. No se requiere cobro adicional en caja.</span>
              </div>
            )}

            <PaymentList payments={payments} onRemovePayment={handleRemovePayment} />
          </div>
        </div>

        <div className="chk-footer checkout-footer">
          <p
            className={`chk-footer-msg chk-footer-msg--${footerMessage.tone}`}
            role={footerMessage.tone === 'error' ? 'alert' : 'status'}
            title={footerMessage.text}
          >
            {footerMessage.text}
          </p>
          <div className="chk-footer-actions">
            <button type="button" className="chk-cancel-btn" onClick={handleRequestClose}>
              Cancelar
            </button>
            <button
              type="button"
              className="btn btn-primary chk-cta"
              disabled={finalizeDisabled}
              onClick={handleFinalizeSale}
            >
              {isProcessing ? (
                <>
                  <Loader2 className="animate-spin" size={18} /> Procesando...
                </>
              ) : (
                <>
                  {isExchangeMode ? (
                    <>
                      <ArrowLeftRight size={18} /> Confirmar Cambio por Mercancía
                    </>
                  ) : effectiveCreditMode ? (
                    <>
                      <Wallet size={18} /> Registrar Venta a Crédito
                    </>
                  ) : effectiveIsPendingPickup ? (
                    <>
                      <PackageCheck size={18} /> Cobrar y Enviar a Retiros Pendientes
                    </>
                  ) : overrideSale ? (
                    isFullLiquidation ? (
                      <>
                        <Check size={18} /> Liquidar Pedido
                      </>
                    ) : (
                      <>
                        <Check size={18} /> Registrar Abono
                      </>
                    )
                  ) : (
                    <>
                      <Check size={18} /> Finalizar Venta
                    </>
                  )}
                </>
              )}
            </button>
          </div>
        </div>
      </Modal>

    {/* S7: distribución multi-pierna del vuelto cuando corresponde exigirla */}
    <ChangeDistributionModal
      isOpen={changeDistributionOpen}
      onClose={handleCancelChangeDistribution}
      onConfirm={handleConfirmChangeDistribution}
      changeDueBsS={changeDueBsS}
      changeDueUsd={changeDueUsd}
      exchangeRate={
        hasFreshPreview && Number(preview?.appliedRate ?? preview?.exchangeRate) > 0
          ? Number(preview.appliedRate ?? preview.exchangeRate)
          : rateToUse
      }
      appliedRate={hasFreshPreview && Number(preview?.appliedRate) > 0 ? Number(preview.appliedRate) : null}
      methods={methods}
      payments={payments}
      localCurrencyCode={localCurrencyCode}
      cashBsSSettlementToleranceBsS={cashBsSSettlementToleranceBsS}
      changeShortfallToleranceBsS={changeShortfallToleranceBsS}
      changeOverpaymentToleranceBsS={changeOverpaymentToleranceBsS}
      processing={isProcessing}
      cashDisabled={isCashOperationsLocked}
      cashDisabledReason={SHIFT_LOCK_MESSAGES.cashLocked}
    />

    {/* Confirmación personalizada si intenta salir con al menos 1 pago registrado */}
    <ConfirmModal
      isOpen={showDiscardConfirm}
      onClose={() => setShowDiscardConfirm(false)}
      onConfirm={() => {
        setShowDiscardConfirm(false);
        setPayments([]);
        checkoutKeyHolderRef.current.reset();
        checkoutAttemptRef.current = null;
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

