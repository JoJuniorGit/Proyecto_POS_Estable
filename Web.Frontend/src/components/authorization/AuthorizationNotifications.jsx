import { useCallback, useEffect, useId, useRef, useState } from 'react';
import { Check, ShieldAlert, X } from 'lucide-react';
import { registerOpenModal } from '../../utils/modalRegistry';
import {
  formatAmount,
  formatQuantity,
  getCachedMonetaryProfile,
} from '../../utils/formatters';
import {
  DEFAULT_MONETARY_PROFILE,
  displayCurrencyCode,
  normalizeMonetaryProfile,
  symbolForCode,
} from '../../utils/monetaryProfile';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import { AUTHORIZATION_EVENT_NAMES, authorizationHub } from '../../services/authorizationHub.js';
import {
  deriveManualPriceAuthorizationPrices,
  getRemainingSeconds,
} from '../../services/authorizationFlow.js';
import { getPettyCashCategoryLabel } from '../../services/pettyCashApi.js';
import './AuthorizationNotifications.css';

// 8.150 (T8, design D7): textos de la notificacion admin. El mensaje de carrera es el formato
// exacto de la spec "Esta solicitud ya fue resuelta por {resolverName}."; el backend puede
// enviarlo ya formado y el cliente lo prefiere (ver applyResolveAuthorizationOutcome).
export const AUTHORIZATION_NOTIFICATION_STRINGS = Object.freeze({
  title: 'Solicitud de autorización',
  approve: 'Aprobar',
  reject: 'Rechazar',
  reasonLabel: 'Motivo (opcional)',
  reasonPlaceholder: 'Motivo (opcional)',
  reasonObservationLabel: 'Motivo / observación (opcional)',
  reasonObservationPlaceholder: 'Opcional para aprobar; recomendable al rechazar...',
  footerHint: 'Visible hasta que un supervisor resuelva.',
  terminal: 'Terminal',
  cashier: 'Cajero',
  reference: 'Ref.',
  remaining: 'Tiempo restante',
  expired: 'Solicitud expirada.',
  cancelled: 'Solicitud cancelada por el cajero.',
  pendingCount: 'solicitudes pendientes',
  dismiss: 'Cerrar',
  resolveFailed: 'No se pudo resolver la solicitud de autorización.',
  fallbackCashier: 'otro usuario',
  fallbackCashierMeta: 'Sin especificar',
  fallbackTerminalMeta: 'Sin terminal',
  prevRequest: 'Solicitud anterior',
  nextRequest: 'Solicitud siguiente',
  submitting: 'Procesando...',
});

// 8.151 (W2, R7/design D4d): los ids resueltos por esta terminal solo tapan el eco de la
// resolucion propia hasta que el push llega; se consumen con el push y se acotan para que el
// ref no crezca sin limite durante sesiones largas.
export const MAX_OWN_RESOLVED_IDS = 50;

export function pruneOwnResolvedIds(ids, maxSize = MAX_OWN_RESOLVED_IDS) {
  const entries = [...ids];
  if (entries.length <= maxSize) return new Set(entries);
  return new Set(entries.slice(entries.length - maxSize));
}

export const AUTHORIZATION_ACTION_LABELS = Object.freeze({
  ManualPriceOverride: 'modificar el precio manual',
  // Quick win 8.188 (Paso 13): paridad con el label WPF de la caja chica.
  PettyCashExpense: 'un gasto de caja chica',
  CustomerAdvanceRefund: 'devolución en efectivo de anticipo',
  SalesReturn: 'procesar una devolución de venta',
  CreditOverLimit: 'exceder el crédito disponible del cliente',
});

// Lote 10 (S8): etiquetas del enum SalesReturnResolutionType emitido por el backend.
const RETURN_RESOLUTION_LABELS = Object.freeze({
  0: 'Saldo a Favor',
  1: 'Cambio por Mercancía',
  2: 'Reducción de deuda CxC',
});

const ACTION_VISUAL_META = Object.freeze({
  ManualPriceOverride: {
    actionKey: 'ManualPriceOverride',
    actionTitle: 'Precio Manual',
    tone: 'violet',
  },
  CreditOverLimit: {
    actionKey: 'CreditOverLimit',
    actionTitle: 'Sobregiro de Crédito',
    tone: 'amber',
  },
  PettyCashExpense: {
    actionKey: 'PettyCashExpense',
    actionTitle: 'Gasto de Caja Chica',
    tone: 'terracotta',
  },
  SalesReturn: {
    actionKey: 'SalesReturn',
    actionTitle: 'Devolución / Cambio',
    tone: 'blue',
  },
  CustomerAdvanceRefund: {
    actionKey: 'CustomerAdvanceRefund',
    actionTitle: 'Reembolso de Anticipo',
    tone: 'crimson',
  },
});

const DEFAULT_ACTION_VISUAL_META = Object.freeze({
  actionKey: 'Default',
  actionTitle: 'Autorización',
  tone: 'neutral',
});

const DEFAULT_LIFETIME_SECONDS = 60;

function formatCountdown(totalSeconds) {
  const safe = Math.max(0, Math.floor(Number(totalSeconds) || 0));
  const minutes = String(Math.floor(safe / 60)).padStart(2, '0');
  const seconds = String(safe % 60).padStart(2, '0');
  return `${minutes}:${seconds}`;
}

function formatQtyEs(value) {
  return formatQuantity(value).replace('.', ',');
}

function computeLifetimeSeconds(createdAt, expiresAt) {
  if (!createdAt || !expiresAt) return DEFAULT_LIFETIME_SECONDS;
  const start = Date.parse(createdAt);
  const end = Date.parse(expiresAt);
  if (!Number.isFinite(start) || !Number.isFinite(end) || end <= start) {
    return DEFAULT_LIFETIME_SECONDS;
  }
  return (end - start) / 1000;
}

export function formatAuthAmount(value) {
  return formatAmount(value, 'Venezuelan', 2);
}

export function getCountdownUrgency(remainingSeconds) {
  const safe = Math.max(0, Math.floor(Number(remainingSeconds) || 0));
  if (safe > 30) return 'normal';
  if (safe >= 15) return 'warning';
  return 'critical';
}

export function getCountdownProgressPercent(
  remainingSeconds,
  totalLifetimeSeconds = DEFAULT_LIFETIME_SECONDS
) {
  const parsedTotal = Number(totalLifetimeSeconds);
  const safeTotal = Number.isFinite(parsedTotal) && parsedTotal > 0
    ? parsedTotal
    : DEFAULT_LIFETIME_SECONDS;
  const parsedRemaining = Number(remainingSeconds);
  const safeRemaining = Number.isFinite(parsedRemaining) ? Math.max(0, parsedRemaining) : 0;
  return Math.min(100, Math.max(0, (safeRemaining / safeTotal) * 100));
}

function buildAuthorizationActionLabel(actionType) {
  if (!actionType) return 'una acción protegida';
  return AUTHORIZATION_ACTION_LABELS[actionType] ?? actionType;
}

/**
 * 8.211-T4b2b2b (S9): etiquetas/códigos del perfil activo para el contexto de autorización.
 * Los valores del contexto (`customUnitPriceUsd`, `amountBsS`, etc.) no se reinterpretan: sólo
 * cambia su presentación. Sin perfil se conserva el default Dual USD/VES.
 * @param {object} [profile]
 */
export function resolveAuthorizationCurrencyLabels(profile) {
  const normalized = normalizeMonetaryProfile(
    profile ?? getCachedMonetaryProfile() ?? DEFAULT_MONETARY_PROFILE
  );
  const local = resolveLocalCurrencyProfile(normalized);
  const primaryLabel = displayCurrencyCode(normalized.primaryCurrencyCode) || 'USD';

  return {
    isDual: local.isDual,
    primaryLabel,
    primarySymbol: symbolForCode(normalized, normalized.primaryCurrencyCode) || '$',
    localLabel: local.label || 'Bs.S',
    localSymbol: local.symbol || local.label || 'Bs.S',
  };
}

/**
 * Frente 2: modelo de presentación compartido por la notificación del supervisor y el modal de
 * espera del cajero. `basePrice*` es display-only del contexto; el precio solicitado cae a los
 * campos legacy `customUnitPrice*` solo cuando no hay `newPrice*`. Sin base válida devuelve null
 * para conservar el render clave-valor histórico (caja chica, crédito, devoluciones intactos).
 * @param {object} context
 * @param {{ isDual: boolean, primarySymbol: string, localSymbol: string }} labels
 */
export function buildManualPriceComparisonModel(context, labels) {
  const prices = deriveManualPriceAuthorizationPrices(context ?? {});
  const primarySymbol = labels?.primarySymbol || '$';
  const localSymbol = labels?.localSymbol || labels?.localLabel || 'Bs.S';
  const isDual = Boolean(labels?.isDual);
  const money = (symbol, value) => (
    value == null ? null : `${symbol} ${formatAuthAmount(value)}`
  );

  const baseUsd = money(primarySymbol, prices.basePriceUsd);
  const baseLocal = isDual ? money(localSymbol, prices.basePriceLocal) : null;
  const newUsd = money(primarySymbol, prices.newPriceUsd);
  const newLocal = isDual ? money(localSymbol, prices.newPriceLocal) : null;
  if ((baseUsd == null && baseLocal == null) || (newUsd == null && newLocal == null)) {
    return null;
  }

  // Variación solo con USD: la moneda local arrastra el ruido de la tasa. Un 0% redondeado no
  // se muestra para no sugerir un cambio que no existe.
  let variation = null;
  let variationTone = 'neutral';
  if (prices.basePriceUsd != null && prices.newPriceUsd != null) {
    const deltaPct = Math.round(
      ((prices.newPriceUsd - prices.basePriceUsd) / prices.basePriceUsd) * 100
    );
    if (deltaPct !== 0) {
      variation = `${deltaPct > 0 ? '+' : ''}${deltaPct}%`;
      variationTone = deltaPct > 0 ? 'higher' : 'lower';
    }
  }

  const qty = Number(context?.quantity);
  const quantityBadge = Number.isFinite(qty) && qty > 0 ? `× ${formatQtyEs(qty)}` : null;
  const sku = typeof context?.sku === 'string' && context.sku.trim()
    ? context.sku.trim()
    : null;

  return {
    productName: context?.productName || 'Producto sin especificar',
    sku,
    quantityBadge,
    baseUsd,
    baseLocal,
    newUsd,
    newLocal,
    variation,
    variationTone,
  };
}

function ComparisonBoxIcon() {
  return (
    <svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="m21 8-9-5-9 5 9 5 9-5z" />
      <path d="M3 8v8l9 5 9-5V8" />
      <path d="M12 13v8" />
    </svg>
  );
}

function ComparisonArrowIcon() {
  return (
    <svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d="M5 12h14" />
      <path d="m13 6 6 6-6 6" />
    </svg>
  );
}

/**
 * Tarjeta comparativa compacta base -> nuevo. Vive en este módulo para que la notificación admin
 * y el modal de espera rendericen exactamente el mismo bloque (sin duplicar markup).
 */
export function ManualPriceComparisonCard({ comparison }) {
  if (!comparison) return null;

  return (
    <div className="mpc-card" data-testid="authorization-price-comparison">
      <div className="mpc-head">
        <div className="mpc-product">
          <span className="mpc-badge" aria-hidden="true">
            <ComparisonBoxIcon />
          </span>
          <div className="mpc-product-text">
            <span className="mpc-product-name" title={comparison.productName}>
              {comparison.productName}
            </span>
            {comparison.sku && (
              <span className="mpc-product-sku">{`SKU: ${comparison.sku}`}</span>
            )}
          </div>
        </div>
        {comparison.quantityBadge && (
          <span className="mpc-qty">{comparison.quantityBadge}</span>
        )}
      </div>

      <div className="mpc-body">
        <div className="mpc-panel mpc-panel-base">
          <span className="mpc-label">PRECIO BASE</span>
          {comparison.baseUsd && (
            <span
              className="mpc-base-usd"
              data-testid="authorization-price-base-usd"
            >
              {comparison.baseUsd}
            </span>
          )}
          {comparison.baseLocal && (
            <span
              className="mpc-base-local"
              data-testid="authorization-price-base-local"
            >
              {comparison.baseLocal}
            </span>
          )}
        </div>

        <div className="mpc-connector">
          <span className="mpc-arrow" aria-hidden="true">
            <ComparisonArrowIcon />
          </span>
          {comparison.variation && (
            <span
              className={`mpc-variation mpc-variation-${comparison.variationTone}`}
              data-testid="authorization-price-variation"
            >
              <span className="mpc-sr-only">Variación </span>
              {comparison.variation}
            </span>
          )}
        </div>

        <div className="mpc-panel mpc-panel-new">
          <span className="mpc-label mpc-label-new">PRECIO NUEVO</span>
          {comparison.newUsd && (
            <span
              className="mpc-new-usd"
              data-testid="authorization-price-new-usd"
            >
              {comparison.newUsd}
            </span>
          )}
          {comparison.newLocal && (
            <span
              className="mpc-new-local"
              data-testid="authorization-price-new-local"
            >
              {comparison.newLocal}
            </span>
          )}
        </div>
      </div>
    </div>
  );
}

export function buildAuthorizationCardModel(notification, monetaryProfile) {
  const actionType = notification?.actionType ?? null;
  const ctx = notification?.context && typeof notification.context === 'object'
    ? notification.context
    : null;
  const labels = resolveAuthorizationCurrencyLabels(monetaryProfile);
  const visual = (actionType && ACTION_VISUAL_META[actionType]) || DEFAULT_ACTION_VISUAL_META;

  const cashier = notification?.requestedByName?.trim()
    || AUTHORIZATION_NOTIFICATION_STRINGS.fallbackCashierMeta;
  const terminal = notification?.terminal?.trim()
    || AUTHORIZATION_NOTIFICATION_STRINGS.fallbackTerminalMeta;

  let reference = null;
  if (Number(notification?.saleId) > 0) {
    reference = `Factura #${notification.saleId}`;
  } else if (
    ctx?.sessionId != null
    && (actionType === 'PettyCashExpense' || ctx.amountBsS != null || ctx.amountUsd != null)
  ) {
    reference = `Sesión #${ctx.sessionId}`;
  }

  let detail = {
    kind: 'Fallback',
    message: notification?.message || '',
  };

  if (ctx) {
    const isManualPrice = actionType === 'ManualPriceOverride'
      || (!actionType && (ctx.productName || ctx.customUnitPriceUsd != null || ctx.customUnitPriceLocal != null));
    const isCreditOverLimit = actionType === 'CreditOverLimit'
      || (!actionType && (ctx.financedUSD != null || ctx.availableCreditUSD != null));
    const isPettyCash = actionType === 'PettyCashExpense'
      || (!actionType && ctx.sessionId != null && (ctx.amountBsS != null || ctx.amountUsd != null));
    const returnTotalBsS = ctx.totalReturnedBsS ?? ctx.returnTotalBsS;
    const isSalesReturn = actionType === 'SalesReturn'
      || (!actionType && returnTotalBsS != null);
    const refundCurrency = ctx.currency ?? ctx.customerCreditCurrency;
    const refundAmount = ctx.amount ?? ctx.customerCreditAmount;
    const isAdvanceRefund = actionType === 'CustomerAdvanceRefund'
      || (!actionType && Boolean(refundCurrency) && refundAmount != null && ctx.sessionId == null);

    if (isManualPrice) {
      const qty = ctx.quantity != null ? Number(ctx.quantity) : null;
      const validQty = qty != null && Number.isFinite(qty) ? qty : null;
      const metrics = [];

      if (ctx.customUnitPriceUsd != null) {
        metrics.push({
          label: `PRECIO ${labels.primaryLabel.toUpperCase()}`,
          value: `${labels.primarySymbol} ${formatAuthAmount(ctx.customUnitPriceUsd)}`,
        });
      }
      if (labels.isDual && ctx.customUnitPriceLocal != null) {
        metrics.push({
          label: `PRECIO ${labels.localLabel.toUpperCase()}`,
          value: `${labels.localSymbol} ${formatAuthAmount(ctx.customUnitPriceLocal)}`,
        });
      }

      let lineTotal = null;
      if (validQty != null && validQty > 1) {
        const totals = [];
        if (ctx.customUnitPriceUsd != null) {
          totals.push(`${labels.primarySymbol} ${formatAuthAmount(Number(ctx.customUnitPriceUsd) * validQty)}`);
        }
        if (labels.isDual && ctx.customUnitPriceLocal != null) {
          totals.push(`${labels.localSymbol} ${formatAuthAmount(Number(ctx.customUnitPriceLocal) * validQty)}`);
        }
        if (totals.length > 0) {
          lineTotal = {
            label: `Total línea (× ${formatQtyEs(validQty)})`,
            value: totals.join(' · '),
          };
        }
      }

      detail = {
        kind: 'ManualPriceOverride',
        productName: ctx.productName || 'Producto sin especificar',
        quantityBadge: validQty != null ? `× ${formatQtyEs(validQty)}` : null,
        metrics,
        lineTotal,
        // Frente 2: la comparativa reemplaza el recuadro plano solo cuando el backend (o el
        // flujo de espera) aportó un precio base válido; sin base se conserva el render legacy.
        comparison: buildManualPriceComparisonModel(ctx, labels),
      };
    } else if (isCreditOverLimit) {
      const metrics = [];
      if (ctx.financedUSD != null) {
        metrics.push({
          label: 'MONTO FINANCIADO',
          value: `${labels.primarySymbol} ${formatAuthAmount(ctx.financedUSD)}`,
        });
      }
      if (ctx.availableCreditUSD != null) {
        metrics.push({
          label: 'CRÉDITO DISPONIBLE',
          value: `${labels.primarySymbol} ${formatAuthAmount(ctx.availableCreditUSD)}`,
        });
      }

      let excessBadge = null;
      if (ctx.financedUSD != null && ctx.availableCreditUSD != null) {
        const excess = Number(ctx.financedUSD) - Number(ctx.availableCreditUSD);
        if (Number.isFinite(excess) && excess > 0) {
          excessBadge = `Exceso +${labels.primarySymbol} ${formatAuthAmount(excess)}`;
        }
      }

      detail = {
        kind: 'CreditOverLimit',
        customerName: ctx.customerName || 'Cliente sin especificar',
        excessBadge,
        metrics,
      };
    } else if (isPettyCash) {
      const metrics = [];
      if (labels.isDual) {
        if (ctx.amountBsS != null) {
          metrics.push({
            label: `MONTO ${labels.localLabel.toUpperCase()}`,
            value: `${labels.localSymbol} ${formatAuthAmount(ctx.amountBsS)}`,
          });
        }
        if (ctx.amountUsd != null) {
          metrics.push({
            label: `MONTO ${labels.primaryLabel.toUpperCase()}`,
            value: `${labels.primarySymbol} ${formatAuthAmount(ctx.amountUsd)}`,
          });
        }
      } else {
        const candidates = [ctx.amountBsS, ctx.amountUsd];
        const primaryAmount = candidates.find((val) => val != null && Number(val) !== 0)
          ?? candidates.find((val) => val != null);
        if (primaryAmount != null) {
          metrics.push({
            label: `MONTO ${labels.primaryLabel.toUpperCase()}`,
            value: `${labels.primarySymbol} ${formatAuthAmount(primaryAmount)}`,
          });
        }
      }

      detail = {
        kind: 'PettyCashExpense',
        categoryLabel: ctx.category != null
          ? getPettyCashCategoryLabel(ctx.category)
          : 'Gasto de Caja Chica',
        isCancellation: ctx.isCancellation === true,
        expenseRef: ctx.expenseId != null ? `#${ctx.expenseId}` : null,
        beneficiary: ctx.beneficiary || null,
        concept: ctx.concept || null,
        metrics,
      };
    } else if (isSalesReturn) {
      const metrics = [];
      if (returnTotalBsS != null) {
        metrics.push({
          label: `TOTAL DEVUELTO ${labels.localLabel.toUpperCase()}`,
          value: `${labels.localSymbol} ${formatAuthAmount(returnTotalBsS)}`,
        });
      }

      let goodQty = 0;
      let mermaQty = 0;
      let custodyQty = 0;
      if (Array.isArray(ctx.returnLines)) {
        for (const line of ctx.returnLines) {
          goodQty += Number(line?.goodConditionQty) || 0;
          mermaQty += Number(line?.damagedMermaQty) || 0;
          custodyQty += Number(line?.custodyReleasedQty) || 0;
        }
      }
      const lineBreakdown = [];
      if (goodQty > 0) lineBreakdown.push({ key: 'good', label: `${formatQtyEs(goodQty)} buen estado` });
      if (mermaQty > 0) lineBreakdown.push({ key: 'merma', label: `${formatQtyEs(mermaQty)} merma` });
      if (custodyQty > 0) lineBreakdown.push({ key: 'custody', label: `${formatQtyEs(custodyQty)} custodia` });

      const exchangeCustomPricesCount = Array.isArray(ctx.exchangeCustomPrices)
        ? ctx.exchangeCustomPrices.length
        : 0;

      detail = {
        kind: 'SalesReturn',
        resolutionLabel: RETURN_RESOLUTION_LABELS[Number(ctx.resolutionType)] ?? 'Devolución',
        customerName: ctx.customerName || null,
        priceListLabel: ctx.exchangePriceListType
          ? (ctx.exchangePriceListType === 'Wholesale' ? 'Mayorista' : 'Detal')
          : null,
        metrics,
        lineBreakdown,
        exchangeCustomPricesCount,
      };
    } else if (isAdvanceRefund) {
      const symbol = refundCurrency === 'USD' ? labels.primarySymbol : labels.localSymbol;
      const currencyBadge = refundCurrency === 'USD'
        ? labels.primaryLabel
        : (refundCurrency || labels.localLabel);
      const metrics = refundAmount != null
        ? [{
            label: 'MONTO A REEMBOLSAR',
            value: `${symbol} ${formatAuthAmount(refundAmount)}`,
          }]
        : [];

      detail = {
        kind: 'CustomerAdvanceRefund',
        customerName: ctx.customerName || 'Cliente sin especificar',
        currencyBadge,
        metrics,
      };
    }
  }

  return {
    actionKey: visual.actionKey,
    actionTitle: visual.actionTitle,
    tone: visual.tone,
    cashier,
    terminal,
    reference,
    detail,
  };
}

export function buildAuthorizationDetail(context, profile) {
  if (!context || typeof context !== 'object') return '';

  const labels = resolveAuthorizationCurrencyLabels(profile);
  const parts = [];

  if (context.productName) {
    parts.push(context.quantity != null
      ? `Producto: ${context.productName} × ${context.quantity}`
      : `Producto: ${context.productName}`);
  }
  // En `Single` la primaria es la única moneda: la línea local duplicada no se muestra.
  if (context.customUnitPriceUsd != null) {
    parts.push(`Precio ${labels.primaryLabel}: ${labels.primarySymbol} ${Number(context.customUnitPriceUsd).toFixed(2)}`);
  }
  if (labels.isDual && context.customUnitPriceLocal != null) {
    // El label ya nombra la moneda local: repetir el símbolo producía "Bs.S: Bs.S 55.50".
    parts.push(`Precio ${labels.localLabel}: ${formatAuthAmount(context.customUnitPriceLocal)}`);
  }

  // Lote 10 (S8): caja chica con las claves exactas del backend (sesión, categoría, montos,
  // beneficiario/concepto normalizados y bandera de anulación).
  if (context.sessionId != null && (context.amountBsS != null || context.amountUsd != null)) {
    parts.push(`Sesión #${context.sessionId}`);
    if (context.category != null) {
      parts.push(getPettyCashCategoryLabel(context.category));
    }
    if (context.beneficiary) parts.push(`Beneficiario: ${context.beneficiary}`);
    if (context.concept) parts.push(`Concepto: ${context.concept}`);
    if (context.isCancellation === true) parts.push('Anulación de gasto');
    const amounts = [];
    if (labels.isDual) {
      if (context.amountBsS != null) amounts.push(`${labels.localSymbol} ${Number(context.amountBsS).toFixed(2)}`);
      if (context.amountUsd != null) amounts.push(`${labels.primarySymbol} ${Number(context.amountUsd).toFixed(2)}`);
    } else {
      // Single: ambos campos representan el mismo monto local/primario; se muestra una sola
      // línea, prefiriendo el valor no nulo/no cero por si el payload legacy trae solo uno.
      const candidates = [context.amountBsS, context.amountUsd];
      const primaryAmount = candidates.find((value) => value != null && Number(value) !== 0)
        ?? candidates.find((value) => value != null);
      if (primaryAmount != null) {
        amounts.push(`${labels.primarySymbol} ${Number(primaryAmount).toFixed(2)}`);
      }
    }
    if (amounts.length > 0) parts.push(amounts.join(' / '));
  }

  // Lote 10 (S8): devolución de anticipo usa `currency` + `amount` (contrato real del backend).
  const refundCurrency = context.currency ?? context.customerCreditCurrency;
  const refundAmount = context.amount ?? context.customerCreditAmount;
  if (refundCurrency && refundAmount != null && context.sessionId == null) {
    if (context.customerName) parts.push(`Cliente: ${context.customerName}`);
    const symbol = refundCurrency === 'USD' ? labels.primarySymbol : labels.localSymbol;
    parts.push(`Retiro: ${symbol} ${Number(refundAmount).toFixed(2)}`);
  }

  // Lote 10 (S8): sobregiro de crédito con monto financiado y cupo disponible.
  if (context.financedUSD != null || context.availableCreditUSD != null) {
    if (context.customerName) parts.push(`Cliente: ${context.customerName}`);
    if (context.financedUSD != null) {
      parts.push(`Financiado: ${labels.primarySymbol} ${Number(context.financedUSD).toFixed(2)}`);
    }
    if (context.availableCreditUSD != null) {
      parts.push(`Disponible: ${labels.primarySymbol} ${Number(context.availableCreditUSD).toFixed(2)}`);
    }
  }

  // Lote 10 (S8): devolución de venta con resolución, líneas (buena/merma/custodia) y precios
  // manuales del cambio; el total ya no es el único dato visible. El backend canónico emite
  // `totalReturnedBsS`; `returnTotalBsS` queda como fallback del contrato de solicitud.
  const returnTotalBsS = context.totalReturnedBsS ?? context.returnTotalBsS;
  if (returnTotalBsS != null) {
    if (context.customerName) parts.push(`Cliente: ${context.customerName}`);
    const resolution = RETURN_RESOLUTION_LABELS[Number(context.resolutionType)];
    parts.push(`Devolución${resolution ? ` (${resolution})` : ''}: ${labels.localSymbol} ${Number(returnTotalBsS).toFixed(2)}`);
    if (context.exchangePriceListType) {
      parts.push(`Lista: ${context.exchangePriceListType === 'Wholesale' ? 'Mayorista' : 'Detal'}`);
    }
    if (Array.isArray(context.returnLines)) {
      const lineParts = context.returnLines
        .filter((line) => Number(line.goodConditionQty) !== 0 || Number(line.damagedMermaQty) !== 0 || Number(line.custodyReleasedQty) !== 0)
        .map((line) => {
          const detail = [];
          if (Number(line.goodConditionQty) !== 0) detail.push(`${line.goodConditionQty} buena(s)`);
          if (Number(line.damagedMermaQty) !== 0) detail.push(`${line.damagedMermaQty} merma`);
          if (Number(line.custodyReleasedQty) !== 0) detail.push(`${line.custodyReleasedQty} custodia`);
          return `Línea #${line.originalOrderItemId}: ${detail.join(', ')}`;
        });
      if (lineParts.length > 0) parts.push(lineParts.join('; '));
    }
    if (Array.isArray(context.exchangeCustomPrices) && context.exchangeCustomPrices.length > 0) {
      parts.push(`Precios manuales del cambio: ${context.exchangeCustomPrices.length}`);
    }
  }

  return parts.join('. ');
}

export function buildAuthorizationNotificationMessage(request, profile) {
  const cashier = request?.requestedByName;
  const subject = cashier ? `El cajero ${cashier}` : 'Un cajero';
  const action = buildAuthorizationActionLabel(request?.actionType);
  const saleClause = request?.saleId != null ? ` en la Factura #${request.saleId}` : '';
  const base = `${subject} solicita autorización para ${action}${saleClause}.`;
  const detail = buildAuthorizationDetail(request?.context, profile);
  return detail ? `${base} ${detail}` : base;
}

export function buildAlreadyResolvedMessage(resolverName) {
  return `Esta solicitud ya fue resuelta por ${resolverName || AUTHORIZATION_NOTIFICATION_STRINGS.fallbackCashier}.`;
}

// 8.150 (T8): reducer puro de la cola; cada evento del hub conserva las solicitudes restantes.
export function enqueueAuthorizationNotification(queue, payload, profile) {
  if (!payload || payload.requestId == null) return queue;
  if (queue.some((item) => item.requestId === payload.requestId)) return queue;

  return [...queue, {
    requestId: payload.requestId,
    actionType: payload.actionType ?? null,
    saleId: payload.saleId ?? null,
    requestedByName: payload.requestedByName ?? null,
    terminal: payload.terminal ?? null,
    context: payload.context ?? null,
    createdAt: payload.createdAt ?? null,
    expiresAt: payload.expiresAt ?? null,
    message: buildAuthorizationNotificationMessage(payload, profile),
  }];
}

export function removeAuthorizationNotification(queue, requestId) {
  return queue.filter((item) => item.requestId !== requestId);
}

export function applyAuthorizationResolvedEvent(queue, payload, { isOwnResolution = false } = {}) {
  const requestId = payload?.requestId;
  const wasQueued = queue.some((item) => item.requestId === requestId);
  const nextQueue = removeAuthorizationNotification(queue, requestId);

  if (!wasQueued || isOwnResolution) return { queue: nextQueue, notice: null };

  // 8.151 (W2, R4/design D4): la cancelacion del solicitante cierra con su nota exacta y
  // jamas con el mensaje de carrera, aunque el payload traiga un resolvedByName.
  if (payload?.status === 'Cancelled') {
    return { queue: nextQueue, notice: AUTHORIZATION_NOTIFICATION_STRINGS.cancelled };
  }

  return { queue: nextQueue, notice: buildAlreadyResolvedMessage(payload?.resolvedByName) };
}

export function applyAuthorizationExpiredEvent(queue, payload) {
  const nextQueue = removeAuthorizationNotification(queue, payload?.requestId);
  const wasQueued = nextQueue.length !== queue.length;
  return {
    queue: nextQueue,
    notice: wasQueued ? AUTHORIZATION_NOTIFICATION_STRINGS.expired : null,
  };
}

export function applyResolveAuthorizationOutcome(queue, { requestId, success, message = null, resolvedByName = null } = {}) {
  const nextQueue = removeAuthorizationNotification(queue, requestId);
  if (success) return { queue: nextQueue, notice: null };

  const notice = message || (resolvedByName ? buildAlreadyResolvedMessage(resolvedByName) : null);
  return { queue: nextQueue, notice };
}

function ActionIcon({ actionKey }) {
  switch (actionKey) {
    case 'ManualPriceOverride':
      return (
        <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
          <path d="M12.586 2.586A2 2 0 0 0 11.172 2H4a2 2 0 0 0-2 2v7.172a2 2 0 0 0 .586 1.414l6.5 6.5a2 2 0 0 0 2.828 0l5.172-5.172a2 2 0 0 0 0-2.828z" />
          <circle cx="7.5" cy="7.5" r="1" fill="currentColor" stroke="none" />
          <path d="m14.5 18.5 5-5 2 2-5 5-2.5.5z" />
        </svg>
      );
    case 'CreditOverLimit':
      return (
        <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
          <rect x="2" y="5" width="20" height="14" rx="2" />
          <line x1="2" y1="10" x2="22" y2="10" />
          <line x1="6" y1="15" x2="10" y2="15" />
        </svg>
      );
    case 'PettyCashExpense':
      return (
        <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
          <rect x="2" y="6" width="20" height="12" rx="2" />
          <circle cx="12" cy="12" r="2.5" />
          <path d="M6 12h.01M18 12h.01" />
        </svg>
      );
    case 'SalesReturn':
      return (
        <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
          <path d="M3 12a9 9 0 1 0 3-6.7L3 8" />
          <path d="M3 3v5h5" />
        </svg>
      );
    case 'CustomerAdvanceRefund':
      return (
        <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
          <path d="M12 2v20" />
          <path d="M17 6H9.5a3.5 3.5 0 0 0 0 7h5a3.5 3.5 0 0 1 0 7H6" />
        </svg>
      );
    default:
      return (
        <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
          <path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z" />
          <line x1="12" y1="8" x2="12" y2="12" />
          <line x1="12" y1="16" x2="12.01" y2="16" />
        </svg>
      );
  }
}

function ClockIcon() {
  return (
    <svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <circle cx="12" cy="12" r="9" />
      <polyline points="12 7 12 12 15.5 14" />
    </svg>
  );
}

function DetailMetrics({ metrics }) {
  if (!metrics || metrics.length === 0) return null;
  return (
    <div className={`an-metrics ${metrics.length === 1 ? 'an-metrics-single' : ''}`}>
      {metrics.map((metric) => (
        <div key={metric.label} className="an-metric">
          <span className="an-metric-label">{metric.label}</span>
          <span className="an-metric-value">{metric.value}</span>
        </div>
      ))}
    </div>
  );
}

function AuthorizationDetailCard({ detail }) {
  if (!detail) return null;

  if (detail.kind === 'ManualPriceOverride') {
    if (detail.comparison) {
      return <ManualPriceComparisonCard comparison={detail.comparison} />;
    }

    return (
      <div className="an-detail-card">
        <div className="an-detail-top">
          <span className="an-detail-primary">{detail.productName}</span>
          {detail.quantityBadge && (
            <span className="an-pill an-pill-violet">{detail.quantityBadge}</span>
          )}
        </div>
        <DetailMetrics metrics={detail.metrics} />
        {detail.lineTotal && (
          <div className="an-detail-footer-row">
            <span className="an-detail-footer-label">{detail.lineTotal.label}</span>
            <span className="an-detail-footer-value">{detail.lineTotal.value}</span>
          </div>
        )}
      </div>
    );
  }

  if (detail.kind === 'CreditOverLimit') {
    return (
      <div className="an-detail-card">
        <div className="an-detail-top">
          <span className="an-detail-primary">{detail.customerName}</span>
          {detail.excessBadge && (
            <span className="an-pill an-pill-danger">{detail.excessBadge}</span>
          )}
        </div>
        <DetailMetrics metrics={detail.metrics} />
      </div>
    );
  }

  if (detail.kind === 'PettyCashExpense') {
    return (
      <div className="an-detail-card">
        <div className="an-detail-top">
          <span className="an-detail-primary">{detail.categoryLabel}</span>
          <div className="an-detail-badges">
            {detail.isCancellation && (
              <span className="an-pill an-pill-danger">ANULACIÓN</span>
            )}
            {detail.expenseRef && (
              <span className="an-pill an-pill-neutral">{detail.expenseRef}</span>
            )}
          </div>
        </div>
        {(detail.beneficiary || detail.concept) && (
          <div className="an-detail-kv-list">
            {detail.beneficiary && (
              <div className="an-detail-kv">
                <span className="an-detail-kv-label">Beneficiario:</span>
                <span className="an-detail-kv-value">{detail.beneficiary}</span>
              </div>
            )}
            {detail.concept && (
              <div className="an-detail-kv">
                <span className="an-detail-kv-label">Concepto:</span>
                <span className="an-detail-kv-value">{detail.concept}</span>
              </div>
            )}
          </div>
        )}
        <DetailMetrics metrics={detail.metrics} />
      </div>
    );
  }

  if (detail.kind === 'SalesReturn') {
    return (
      <div className="an-detail-card">
        <div className="an-detail-top">
          <span className="an-detail-primary">{detail.resolutionLabel}</span>
          {detail.priceListLabel && (
            <span className="an-pill an-pill-neutral">Lista {detail.priceListLabel}</span>
          )}
        </div>
        {detail.customerName && (
          <div className="an-detail-kv-list">
            <div className="an-detail-kv">
              <span className="an-detail-kv-label">Cliente:</span>
              <span className="an-detail-kv-value">{detail.customerName}</span>
            </div>
          </div>
        )}
        <DetailMetrics metrics={detail.metrics} />
        {(detail.lineBreakdown.length > 0 || detail.exchangeCustomPricesCount > 0) && (
          <div className="an-detail-chips">
            {detail.lineBreakdown.map((item) => (
              <span key={item.key} className={`an-pill an-pill-line-${item.key}`}>
                {item.label}
              </span>
            ))}
            {detail.exchangeCustomPricesCount > 0 && (
              <span className="an-pill an-pill-violet">
                {`Precios manuales: ${detail.exchangeCustomPricesCount}`}
              </span>
            )}
          </div>
        )}
      </div>
    );
  }

  if (detail.kind === 'CustomerAdvanceRefund') {
    return (
      <div className="an-detail-card">
        <div className="an-detail-top">
          <span className="an-detail-primary">{detail.customerName}</span>
          {detail.currencyBadge && (
            <span className="an-pill an-pill-neutral">{detail.currencyBadge}</span>
          )}
        </div>
        <DetailMetrics metrics={detail.metrics} />
      </div>
    );
  }

  return (
    <div className="an-detail-card">
      <p className="an-fallback-message">{detail.message}</p>
    </div>
  );
}

export function AuthorizationNotificationNotice({ notice = null, onDismiss = null }) {
  if (!notice) return null;

  return (
    <div className="an-notice" role="alert">
      <ShieldAlert size={18} />
      <span className="an-notice-message">{notice}</span>
      {onDismiss && (
        <button
          type="button"
          className="an-notice-dismiss"
          onClick={onDismiss}
          aria-label={AUTHORIZATION_NOTIFICATION_STRINGS.dismiss}
        >
          <X size={16} />
        </button>
      )}
    </div>
  );
}

export function AuthorizationNotificationModal({
  notification = null,
  queuedCount = 0,
  activeIndex = 0,
  remainingSeconds = 0,
  isSubmitting = false,
  error = null,
  monetaryProfile = null,
  onApprove,
  onReject,
  onSelectPrev = null,
  onSelectNext = null,
}) {
  const modalRef = useRef(null);
  const titleId = useId();
  const [reason, setReason] = useState('');
  const requestId = notification?.requestId ?? null;

  useEffect(() => {
    setReason('');
  }, [requestId]);

  useEffect(() => {
    if (!notification) return undefined;
    return registerOpenModal();
  }, [notification]);

  useEffect(() => {
    if (!notification) return undefined;

    function handleKeyDown(e) {
      if (e.key !== 'Tab' || !modalRef.current) return;

      const focusable = modalRef.current.querySelectorAll(
        'button:not(:disabled), [href], input:not(:disabled), select:not(:disabled), textarea:not(:disabled), [tabindex]:not([tabindex="-1"])'
      );
      if (focusable.length === 0) return;

      const first = focusable[0];
      const last = focusable[focusable.length - 1];

      if (e.shiftKey && document.activeElement === first) {
        e.preventDefault();
        last.focus();
      } else if (!e.shiftKey && document.activeElement === last) {
        e.preventDefault();
        first.focus();
      }
    }

    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [notification]);

  if (!notification) return null;

  const card = buildAuthorizationCardModel(notification, monetaryProfile);
  const urgency = getCountdownUrgency(remainingSeconds);
  const lifetimeSeconds = computeLifetimeSeconds(notification.createdAt, notification.expiresAt);
  const progressPercent = getCountdownProgressPercent(remainingSeconds, lifetimeSeconds);
  const safeQueueIndex = queuedCount > 0 ? Math.min(Math.max(activeIndex, 0), queuedCount - 1) : 0;

  const handleApprove = () => {
    const trimmed = reason.trim();
    onApprove?.(trimmed || null);
  };

  const handleReject = () => {
    const trimmed = reason.trim();
    onReject?.(trimmed || null);
  };

  return (
    <div className="modal-overlay an-overlay">
      <div
        ref={modalRef}
        className="modal-container an-container"
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
      >
        <div className="an-header">
          <div className="an-header-row">
            <div className="an-header-identity">
              <div className={`an-action-badge an-tone-${card.tone}`}>
                <ActionIcon actionKey={card.actionKey} />
              </div>
              <div className="an-header-titles">
                <h3 id={titleId} className="an-title">{card.actionTitle}</h3>
                <span className="an-subtitle">{AUTHORIZATION_NOTIFICATION_STRINGS.title}</span>
              </div>
            </div>

            <div className="an-header-controls">
              {queuedCount > 1 && (
                <div
                  className="an-queue-nav"
                  aria-label={`${queuedCount} ${AUTHORIZATION_NOTIFICATION_STRINGS.pendingCount}`}
                >
                  {onSelectPrev && (
                    <button
                      type="button"
                      className="an-queue-btn"
                      onClick={onSelectPrev}
                      disabled={isSubmitting}
                      aria-label={AUTHORIZATION_NOTIFICATION_STRINGS.prevRequest}
                    >
                      ‹
                    </button>
                  )}
                  <span className="an-queue-pill">{`${safeQueueIndex + 1} de ${queuedCount}`}</span>
                  {onSelectNext && (
                    <button
                      type="button"
                      className="an-queue-btn"
                      onClick={onSelectNext}
                      disabled={isSubmitting}
                      aria-label={AUTHORIZATION_NOTIFICATION_STRINGS.nextRequest}
                    >
                      ›
                    </button>
                  )}
                </div>
              )}

              {notification.expiresAt && (
                <div
                  className={`an-countdown-pill an-urgency-${urgency}`}
                  aria-label={AUTHORIZATION_NOTIFICATION_STRINGS.remaining}
                >
                  <ClockIcon />
                  <span className="an-countdown">{formatCountdown(remainingSeconds)}</span>
                </div>
              )}
            </div>
          </div>

          {notification.expiresAt && (
            <div className="an-progress-track" aria-hidden="true">
              <div
                className={`an-progress-fill an-urgency-${urgency}`}
                style={{ width: `${progressPercent}%` }}
              />
            </div>
          )}
        </div>

        <div className="an-body">
          <div className="an-meta-strip">
            <div className="an-meta-item">
              <span className="an-meta-label">{`${AUTHORIZATION_NOTIFICATION_STRINGS.cashier}:`}</span>
              <span className="an-meta-value">{card.cashier}</span>
            </div>
            <div className="an-meta-item">
              <span className="an-meta-label">{`${AUTHORIZATION_NOTIFICATION_STRINGS.terminal}:`}</span>
              <span className="an-meta-value">{card.terminal}</span>
            </div>
            {card.reference && (
              <div className="an-meta-item">
                <span className="an-meta-label">{`${AUTHORIZATION_NOTIFICATION_STRINGS.reference}:`}</span>
                <span className="an-meta-value">{card.reference}</span>
              </div>
            )}
          </div>

          <AuthorizationDetailCard detail={card.detail} />

          {error && <div className="an-error" role="alert">{error}</div>}

          <label className="an-field">
            <span className="an-field-label">
              {AUTHORIZATION_NOTIFICATION_STRINGS.reasonObservationLabel}
            </span>
            <input
              type="text"
              className="an-input"
              placeholder={AUTHORIZATION_NOTIFICATION_STRINGS.reasonObservationPlaceholder}
              value={reason}
              onChange={(e) => setReason(e.target.value)}
              disabled={isSubmitting}
            />
          </label>
        </div>

        <div className="an-footer">
          <div className="an-actions">
            <button
              type="button"
              className="an-btn an-btn-approve"
              data-testid="authorization-approve"
              onClick={handleApprove}
              disabled={isSubmitting}
            >
              {isSubmitting
                ? <span className="an-btn-spinner" aria-hidden="true" />
                : <Check size={18} strokeWidth={2.5} aria-hidden="true" />}
              <span>{AUTHORIZATION_NOTIFICATION_STRINGS.approve}</span>
            </button>
            <button
              type="button"
              className="an-btn an-btn-reject"
              data-testid="authorization-reject"
              onClick={handleReject}
              disabled={isSubmitting}
            >
              <X size={18} strokeWidth={2.5} aria-hidden="true" />
              <span>{AUTHORIZATION_NOTIFICATION_STRINGS.reject}</span>
            </button>
          </div>
          <span className="an-footer-hint">
            {isSubmitting
              ? AUTHORIZATION_NOTIFICATION_STRINGS.submitting
              : AUTHORIZATION_NOTIFICATION_STRINGS.footerHint}
          </span>
        </div>
      </div>
    </div>
  );
}

/**
 * 8.150 (T8, design D7): cola de notificaciones admin. Interrumpe con la solicitud mas antigua,
 * permite navegar entre pendientes, resuelve por hub con fallback REST y cierra el modal en cuanto
 * llega la resolucion remota. `onOpenChange` expone el gating de hotkeys al contenedor App.
 */
export default function AuthorizationNotifications({ onOpenChange = null }) {
  const { profile: monetaryProfile } = useMonetaryProfile();
  const [queue, setQueue] = useState([]);
  const [activeIndex, setActiveIndex] = useState(0);
  const [notice, setNotice] = useState(null);
  const [resolveError, setResolveError] = useState(null);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [now, setNow] = useState(() => Date.now());

  const queueRef = useRef([]);
  const activeIndexRef = useRef(0);
  const pendingResolutionRef = useRef(null);
  const ownResolvedRef = useRef(new Set());

  const commitQueue = useCallback((updater) => {
    const next = typeof updater === 'function' ? updater(queueRef.current) : updater;
    queueRef.current = next;
    setQueue(next);
    setActiveIndex((prev) => {
      const clamped = next.length > 0 ? Math.min(Math.max(prev, 0), next.length - 1) : 0;
      activeIndexRef.current = clamped;
      return clamped;
    });
  }, []);

  const handleRequested = useCallback((payload) => {
    commitQueue((current) => enqueueAuthorizationNotification(current, payload, monetaryProfile));
  }, [commitQueue, monetaryProfile]);

  const handleResolved = useCallback((payload) => {
    const requestId = payload?.requestId;
    const isOwnResolution = pendingResolutionRef.current === requestId
      || ownResolvedRef.current.has(requestId);
    const result = applyAuthorizationResolvedEvent(queueRef.current, payload, { isOwnResolution });
    commitQueue(result.queue);
    // 8.151 (W2, R7/D4d): el eco consumio el id propio; la entrada no se acumula.
    if (requestId != null) ownResolvedRef.current.delete(requestId);
    if (result.notice) setNotice(result.notice);
  }, [commitQueue]);

  const handleExpired = useCallback((payload) => {
    const result = applyAuthorizationExpiredEvent(queueRef.current, payload);
    commitQueue(result.queue);
    if (result.notice) setNotice(result.notice);
  }, [commitQueue]);

  const reconcileQueue = useCallback(async () => {
    for (const item of [...queueRef.current]) {
      let status;
      try {
        status = await authorizationHub.getStatus(item.requestId);
      } catch (err) {
        if (err?.status === 404) handleExpired({ requestId: item.requestId });
        continue;
      }

      if (status?.status === 'Approved' || status?.status === 'Rejected' || status?.status === 'Cancelled') {
        handleResolved({
          requestId: item.requestId,
          status: status.status,
          resolvedByName: status.resolvedByName ?? null,
        });
      } else if (status?.status === 'Expired'
        || (status?.expiresAt && getRemainingSeconds(status.expiresAt) <= 0)) {
        handleExpired({ requestId: item.requestId });
      }
    }
  }, [handleExpired, handleResolved]);

  useEffect(() => {
    const offRequested = authorizationHub.on(AUTHORIZATION_EVENT_NAMES.requested, handleRequested);
    const offResolved = authorizationHub.on(AUTHORIZATION_EVENT_NAMES.resolved, handleResolved);
    const offExpired = authorizationHub.on(AUTHORIZATION_EVENT_NAMES.expired, handleExpired);
    const offReconnected = authorizationHub.onReconnected(reconcileQueue);
    authorizationHub.connect();
    return () => {
      offRequested();
      offResolved();
      offExpired();
      offReconnected();
    };
  }, [handleRequested, handleResolved, handleExpired, reconcileQueue]);

  useEffect(() => {
    if (queue.length === 0) return undefined;

    const interval = setInterval(() => {
      const timestamp = Date.now();
      const survivors = queueRef.current.filter(
        (item) => !item.expiresAt || getRemainingSeconds(item.expiresAt, timestamp) > 0
      );
      if (survivors.length !== queueRef.current.length) {
        commitQueue(survivors);
        setNotice(AUTHORIZATION_NOTIFICATION_STRINGS.expired);
      }
      setNow(timestamp);
    }, 500);

    return () => clearInterval(interval);
  }, [queue.length, commitQueue]);

  useEffect(() => {
    onOpenChange?.(queue.length > 0);
  }, [queue.length, onOpenChange]);

  useEffect(() => () => {
    onOpenChange?.(false);
  }, [onOpenChange]);

  useEffect(() => {
    if (!notice) return undefined;
    const timer = setTimeout(() => setNotice(null), 8000);
    return () => clearTimeout(timer);
  }, [notice]);

  const handleSelectPrev = useCallback(() => {
    if (pendingResolutionRef.current !== null || queueRef.current.length <= 1) return;
    setResolveError(null);
    setActiveIndex((prev) => {
      const nextIndex = prev > 0 ? prev - 1 : queueRef.current.length - 1;
      activeIndexRef.current = nextIndex;
      return nextIndex;
    });
  }, []);

  const handleSelectNext = useCallback(() => {
    if (pendingResolutionRef.current !== null || queueRef.current.length <= 1) return;
    setResolveError(null);
    setActiveIndex((prev) => {
      const nextIndex = prev < queueRef.current.length - 1 ? prev + 1 : 0;
      activeIndexRef.current = nextIndex;
      return nextIndex;
    });
  }, []);

  const submitResolution = useCallback(async (approved, reason = null) => {
    const currentQueue = queueRef.current;
    const safeIdx = currentQueue.length > 0
      ? Math.min(Math.max(activeIndexRef.current, 0), currentQueue.length - 1)
      : 0;
    const activeItem = currentQueue[safeIdx];
    if (!activeItem || pendingResolutionRef.current !== null) return;

    const requestId = activeItem.requestId;
    pendingResolutionRef.current = requestId;
    setIsSubmitting(true);
    setResolveError(null);

    try {
      await authorizationHub.resolveAuthorization(requestId, approved, reason);
      ownResolvedRef.current.add(requestId);
      ownResolvedRef.current = pruneOwnResolvedIds(ownResolvedRef.current);
      commitQueue((current) => removeAuthorizationNotification(current, requestId));
    } catch (err) {
      if (err?.status === 409 || err?.status === 404) {
        const outcome = applyResolveAuthorizationOutcome(queueRef.current, {
          requestId,
          success: false,
          message: err?.message ?? null,
          resolvedByName: err?.body?.resolvedByName ?? null,
        });
        commitQueue(outcome.queue);
        setNotice(outcome.notice || AUTHORIZATION_NOTIFICATION_STRINGS.resolveFailed);
      } else {
        setResolveError(err?.message || AUTHORIZATION_NOTIFICATION_STRINGS.resolveFailed);
      }
    } finally {
      pendingResolutionRef.current = null;
      setIsSubmitting(false);
    }
  }, [commitQueue]);

  const approveActive = useCallback((reason = null) => submitResolution(true, reason), [submitResolution]);
  const rejectActive = useCallback((reason = null) => submitResolution(false, reason), [submitResolution]);

  const safeIndex = queue.length > 0 ? Math.min(Math.max(activeIndex, 0), queue.length - 1) : 0;
  const activeItem = queue.length > 0 ? queue[safeIndex] : null;
  const remainingSeconds = activeItem ? getRemainingSeconds(activeItem.expiresAt, now) : 0;
  // El mensaje se deriva del perfil activo para que un cambio de símbolos/modo se refleje sin
  // reconstruir la cola ni alterar el payload original.
  const activeForDisplay = activeItem
    ? { ...activeItem, message: buildAuthorizationNotificationMessage(activeItem, monetaryProfile) }
    : null;

  return (
    <>
      <AuthorizationNotificationNotice notice={notice} onDismiss={() => setNotice(null)} />
      <AuthorizationNotificationModal
        notification={activeForDisplay}
        queuedCount={queue.length}
        activeIndex={safeIndex}
        remainingSeconds={remainingSeconds}
        isSubmitting={isSubmitting}
        error={resolveError}
        monetaryProfile={monetaryProfile}
        onApprove={approveActive}
        onReject={rejectActive}
        onSelectPrev={handleSelectPrev}
        onSelectNext={handleSelectNext}
      />
    </>
  );
}
