import DecimalJs from 'decimal.js';
import type { LocalProductInput, OfflineSalePaymentRecord, OfflineSaleRecord, Product } from '../db/store';
import { cashRuleName, D, effectivePriceBsS, round4, roundDigital, toBsS, toUsd } from './money';
import type { RandomBytes } from './uuid';
import { uuidV7 } from './uuid';

export type Decimal = ReturnType<typeof D>;

export interface DraftLine {
  lineId: number;
  product: Product;
  quantity: Decimal;
  unitPrice: Decimal;
  unitPriceBsS: Decimal;
  subtotal: Decimal;
  subtotalBsS: Decimal;
  isCustomPrice: boolean;
  isWholesaleApplied: boolean;
  cashRule: number;
  defaultCashRule: number;
  neverRoundDown: boolean;
}

export interface DraftSale {
  id: string;
  syncId: string;
  rate: Decimal;
  priceListType: 'Retail' | 'Wholesale';
  lines: DraftLine[];
  subtotal: Decimal;
  totalUsd: Decimal;
  totalBsS: Decimal;
  subtotalBsS: Decimal;
  cashierId: number | null;
  nextLineId: number;
}

export interface PaymentInput {
  methodName: string;
  currencyCode: 'USD' | 'VES';
  amount: string;
  referenceNumber?: string | null;
}

export interface ComputedPayment {
  methodName: string;
  amount: Decimal;
  amountBsS: Decimal;
  exchangeRate: Decimal;
  referenceNumber: string | null;
  currencyCode: 'USD' | 'VES';
  originalAmount: Decimal;
}

export interface CheckoutPreview {
  totalUsd: Decimal;
  totalBsS: Decimal;
  paidUsd: Decimal;
  paidBsS: Decimal;
  remainingUsd: Decimal;
  remainingBsS: Decimal;
  roundingAdjustment: Decimal;
  changeUsd: Decimal;
  changeBsS: Decimal;
  isFullyPaid: boolean;
  payments: ComputedPayment[];
}

const UNDERPAYMENT_TOLERANCE_USD = 0.05;

export function createDraft(input: {
  syncId: string;
  rate: string;
  cashierId: number | null;
}): DraftSale {
  return {
    id: input.syncId,
    syncId: input.syncId,
    rate: D(input.rate),
    priceListType: 'Retail',
    lines: [],
    subtotal: D(0),
    totalUsd: D(0),
    totalBsS: D(0),
    subtotalBsS: D(0),
    cashierId: input.cashierId,
    nextLineId: 1,
  };
}

export function addItem(
  draft: DraftSale,
  product: Product,
  quantity: string | number,
  options: {
    customUnitPriceUsd?: string | null;
    allowCustomPrice: boolean;
    defaultCashRule: number;
    neverRoundDown: boolean;
  },
): DraftSale {
  if (draft.rate.lte(0)) throw new Error('No hay una tasa de cambio local. Sincronice antes de vender.');
  if (product.isDeleted || !product.isActive) throw new Error(`El producto '${product.name}' no está disponible.`);
  if (product.isCashAdvance) throw new Error('El adelanto de efectivo requiere conexión con el hub.');
  if (product.isGroupHeader) throw new Error(`'${product.name}' es un grupo de variantes: elija una variante.`);
  if (product.hasIndependentPricing && product.isGroupHeader) {
    throw new Error(`'${product.name}' no tiene precio propio.`);
  }

  const isCustomPrice = options.customUnitPriceUsd !== undefined && options.customUnitPriceUsd !== null;
  if (isCustomPrice && !options.allowCustomPrice) {
    throw new Error('Solo un administrador o gerente puede aplicar un precio manual.');
  }
  if (isCustomPrice && D(options.customUnitPriceUsd as string).lt(0)) {
    throw new Error('El precio manual no puede ser negativo.');
  }

  const normalizedQuantity = normalizeQuantity(product, quantity);
  const cashRule = product.roundingRuleCashBs ?? options.defaultCashRule;
  const existing = draft.lines.find(
    (line) => line.product.localId === product.localId && line.isCustomPrice === isCustomPrice,
  );

  const lines = existing
    ? draft.lines.map((line) =>
        line.lineId === existing.lineId
          ? recalcLine(
              {
                ...line,
                quantity: line.quantity.plus(normalizedQuantity),
              },
              draft.priceListType,
              draft.rate,
              options.customUnitPriceUsd ?? null,
              options.neverRoundDown,
            )
          : line,
      )
    : [
        ...draft.lines,
        recalcLine(
          {
            lineId: draft.nextLineId,
            product,
            quantity: normalizedQuantity,
            unitPrice: D(0),
            unitPriceBsS: D(0),
            subtotal: D(0),
            subtotalBsS: D(0),
            isCustomPrice,
            isWholesaleApplied: false,
            cashRule,
            defaultCashRule: options.defaultCashRule,
            neverRoundDown: options.neverRoundDown,
          },
          draft.priceListType,
          draft.rate,
          options.customUnitPriceUsd ?? null,
          options.neverRoundDown,
        ),
      ];

  return recalculate({
    ...draft,
    lines,
    nextLineId: existing ? draft.nextLineId : draft.nextLineId + 1,
  });
}

export function updateQuantity(
  draft: DraftSale,
  lineId: number,
  quantity: string | number,
  options: { neverRoundDown: boolean },
): DraftSale {
  const line = draft.lines.find((candidate) => candidate.lineId === lineId);
  if (!line) return draft;
  const normalized = normalizeQuantity(line.product, quantity);
  return recalculate({
    ...draft,
    lines: draft.lines.map((candidate) =>
      candidate.lineId === lineId
        ? recalcLine(
            { ...candidate, quantity: normalized },
            draft.priceListType,
            draft.rate,
            candidate.isCustomPrice ? candidate.unitPrice.toFixed() : null,
            options.neverRoundDown,
          )
        : candidate,
    ),
  });
}

export function removeLine(draft: DraftSale, lineId: number): DraftSale {
  return recalculate({ ...draft, lines: draft.lines.filter((line) => line.lineId !== lineId) });
}

export function setPriceList(draft: DraftSale, priceListType: 'Retail' | 'Wholesale'): DraftSale {
  return recalculate({
    ...draft,
    priceListType,
    lines: draft.lines.map((line) =>
      recalcLine(line, priceListType, draft.rate, line.isCustomPrice ? line.unitPrice.toFixed() : null, line.neverRoundDown),
    ),
  });
}

export function setRate(draft: DraftSale, rate: string, neverRoundDown: boolean): DraftSale {
  return recalculate({
    ...draft,
    rate: D(rate),
    lines: draft.lines.map((line) =>
      recalcLine(line, draft.priceListType, D(rate), line.isCustomPrice ? line.unitPrice.toFixed() : null, neverRoundDown),
    ),
  });
}

export function previewPayments(
  draft: DraftSale,
  inputs: PaymentInput[],
  extra: { totalUsd?: string; totalBsS?: string } = {},
): CheckoutPreview {
  const payments: ComputedPayment[] = inputs.map((input) => {
    const rate = draft.rate;
    const raw = D(input.amount || 0);
    if (raw.lt(0)) throw new Error('El monto del pago no puede ser negativo.');
    if (input.currencyCode === 'USD') {
      const amount = roundDigital(raw);
      return {
        methodName: input.methodName,
        amount,
        amountBsS: toBsS(amount, rate),
        exchangeRate: rate,
        referenceNumber: input.referenceNumber?.trim() || null,
        currencyCode: 'USD',
        originalAmount: amount,
      };
    }
    const amountBsS = roundDigital(raw);
    return {
      methodName: input.methodName,
      amount: toUsd(amountBsS, rate, 4),
      amountBsS,
      exchangeRate: rate,
      referenceNumber: input.referenceNumber?.trim() || null,
      currencyCode: 'VES',
      originalAmount: amountBsS,
    };
  });

  const paidUsd = roundDigital(payments.reduce((sum, payment) => sum.plus(payment.amount), D(0)));
  const paidBsS = roundDigital(payments.reduce((sum, payment) => sum.plus(payment.amountBsS), D(0)));
  // 8.254: línea cobrable de deuda CxC (solo venta en línea) suma al total a cobrar.
  const totalUsd = roundDigital(draft.totalUsd.plus(D(extra.totalUsd ?? 0)));
  const totalBsS = roundDigital(draft.totalBsS.plus(D(extra.totalBsS ?? 0)));
  const remainingUsd = DecimalMaxZero(roundDigital(totalUsd.minus(paidUsd)));
  const remainingBsS = DecimalMaxZero(roundDigital(totalBsS.minus(paidBsS)));
  const isFullyPaid = !(
    remainingUsd.gt(UNDERPAYMENT_TOLERANCE_USD) &&
    remainingBsS.gt(D(UNDERPAYMENT_TOLERANCE_USD).mul(draft.rate))
  );
  const roundingAdjustment = remainingUsd.lte(0.01) ? roundDigital(paidBsS.minus(totalBsS)) : D(0);
  const paidExcess = roundDigital(paidBsS.minus(totalBsS));
  const changeBsS = paidExcess.gt(D(UNDERPAYMENT_TOLERANCE_USD).mul(draft.rate)) ? paidExcess : D(0);
  const changeUsd = changeBsS.gt(0) ? toUsd(changeBsS, draft.rate) : D(0);

  return {
    totalUsd,
    totalBsS,
    paidUsd,
    paidBsS,
    remainingUsd,
    remainingBsS,
    roundingAdjustment,
    changeUsd,
    changeBsS,
    isFullyPaid,
    payments,
  };
}

export function completeSale(input: {
  draft: DraftSale;
  preview: CheckoutPreview;
  businessDay: string;
  occurredAtUtc: string;
  random: RandomBytes;
  cashierId: number | null;
}): OfflineSaleRecord {
  const { draft, preview } = input;
  if (draft.lines.length === 0) throw new Error('El carrito está vacío.');
  if (!preview.isFullyPaid) {
    throw new Error('El monto ingresado no cubre la totalidad de la venta. El cobro debe liquidarse al 100%.');
  }

  const saleSyncId = draft.syncId;
  const clientChangeId = uuidV7(input.random, Date.parse(input.occurredAtUtc));
  const items = draft.lines.map((line) => ({
    productLocalId: line.product.localId,
    productSyncId: line.product.syncId,
    productName: line.product.name,
    quantity: line.quantity.toFixed(),
    unitPrice: round4(line.unitPrice).toFixed(),
    subtotal: round4(line.subtotal).toFixed(),
    unitPriceBsS: roundDigital(line.unitPriceBsS).toFixed(),
    subtotalBsS: roundDigital(line.subtotalBsS).toFixed(),
    unitCostUsd: null,
    unitCostLocal: null,
    roundingRuleCashBs: line.cashRule,
    isCustomPrice: line.isCustomPrice,
    // 06-B (A): versión que produjo el precio; el hub valida contra ella.
    priceVersionSyncId: line.isCustomPrice ? null : line.product.activePriceVersionSyncId,
  }));

  const payments: OfflineSalePaymentRecord[] = preview.payments.map((payment) => ({
    paymentMethodName: payment.methodName,
    amount: payment.amount.toFixed(),
    amountBsS: payment.amountBsS.toFixed(),
    exchangeRate: payment.exchangeRate.toFixed(),
    referenceNumber: payment.referenceNumber,
    currencyCode: payment.currencyCode,
    originalAmount: payment.originalAmount.toFixed(),
  }));

  const movements = groupMovements(items, saleSyncId, input.occurredAtUtc, input.random);
  const finalPaidAmountBsS = roundDigital(
    preview.payments.reduce((sum, payment) => sum.plus(payment.amountBsS), D(0)),
  );

  const payload = {
    saleSyncId,
    occurredAt: input.occurredAtUtc,
    businessDay: input.businessDay,
    customerSyncId: null,
    customerName: null,
    customerCedula: null,
    priceListType: draft.priceListType,
    saleType: 'Merchandise',
    appliedRate: draft.rate.toNumber(),
    subtotal: draft.subtotal.toNumber(),
    totalUsd: draft.totalUsd.toNumber(),
    totalBsS: draft.totalBsS.toNumber(),
    subtotalBsS: draft.subtotalBsS.toNumber(),
    roundingAdjustment: preview.roundingAdjustment.toNumber(),
    finalPaidAmountBsS: finalPaidAmountBsS.toNumber(),
    primaryCurrencyCode: 'USD',
    secondaryCurrencyCode: 'VES',
    monetaryMode: 'Dual',
    appliedRateSource: 'Bcv',
    items: items.map((item) => ({
      productSyncId: item.productSyncId,
      productName: item.productName,
      quantity: Number(item.quantity),
      unitPrice: Number(item.unitPrice),
      subtotal: Number(item.subtotal),
      unitPriceBsS: Number(item.unitPriceBsS),
      subtotalBsS: Number(item.subtotalBsS),
      unitCostUsd: null,
      unitCostLocal: null,
      roundingRuleCashBs: cashRuleName(item.roundingRuleCashBs),
      isCustomPrice: item.isCustomPrice,
      priceVersionSyncId: item.priceVersionSyncId,
    })),
    payments: payments.map((payment) => ({
      paymentMethodName: payment.paymentMethodName,
      amount: Number(payment.amount),
      amountBsS: Number(payment.amountBsS),
      exchangeRate: Number(payment.exchangeRate),
      referenceNumber: payment.referenceNumber,
      currencyCode: payment.currencyCode,
      originalAmount: Number(payment.originalAmount),
    })),
    movements: movements.map((movement) => ({
      syncId: movement.syncId,
      productSyncId: movement.productSyncId,
      quantityChange: Number(movement.quantityChange),
      reason: movement.reason,
      movementDate: movement.movementDateUtc,
    })),
  };

  return {
    syncId: saleSyncId,
    occurredAtUtc: input.occurredAtUtc,
    businessDay: input.businessDay,
    priceListType: draft.priceListType,
    saleType: 'Merchandise',
    appliedRate: draft.rate.toFixed(),
    subtotal: draft.subtotal.toFixed(),
    totalUsd: draft.totalUsd.toFixed(),
    totalBsS: draft.totalBsS.toFixed(),
    subtotalBsS: draft.subtotalBsS.toFixed(),
    roundingAdjustment: preview.roundingAdjustment.toFixed(),
    finalPaidAmountBsS: finalPaidAmountBsS.toFixed(),
    primaryCurrencyCode: 'USD',
    secondaryCurrencyCode: 'VES',
    monetaryMode: 'Dual',
    appliedRateSource: 'Bcv',
    cashierId: input.cashierId,
    customerName: 'Cliente General',
    customerCedula: 'V-00000000',
    customerSyncId: null,
    items,
    payments,
    movements: movements.map((movement) => ({
      ...movement,
      quantityChange: movement.quantityChange,
    })),
    outbox: { clientChangeId, payloadJson: JSON.stringify(payload) },
  };
}

export function draftProductInput(product: Product): LocalProductInput {
  return {
    sku: product.sku,
    name: product.name,
    description: product.description,
    isActive: product.isActive,
    isFractional: product.isFractional,
    unitOfMeasure: product.unitOfMeasure,
    hasWholesale: product.hasWholesale,
    minWholesaleQuantity: product.minWholesaleQuantity,
    conversionFactor: product.conversionFactor,
    groupKey: product.groupKey,
    parentSyncId: product.parentSyncId,
    lowStockThreshold: product.lowStockThreshold,
    priceRetailUsd: product.priceRetailUsd,
    priceWholesaleUsd: product.priceWholesaleUsd,
    profitMarginRetail: product.profitMarginRetail,
    profitMarginWholesale: product.profitMarginWholesale,
    roundingRuleUsd: product.roundingRuleUsd,
    roundingRuleCashBs: product.roundingRuleCashBs,
  };
}

function recalcLine(
  line: DraftLine,
  priceListType: 'Retail' | 'Wholesale',
  rate: Decimal,
  customUnitPriceUsd: string | null,
  neverRoundDown: boolean,
): DraftLine {
  const retail = D(line.product.priceRetailUsd).gt(0) ? D(line.product.priceRetailUsd) : D(line.product.priceUsd);
  const wholesale = D(line.product.priceWholesaleUsd).gt(0) ? D(line.product.priceWholesaleUsd) : retail;
  const minWholesale = D(line.product.minWholesaleQuantity).gt(0) ? D(line.product.minWholesaleQuantity) : D(6);

  let unitPrice: Decimal;
  let isWholesaleApplied = false;
  if (line.isCustomPrice) {
    unitPrice = D(customUnitPriceUsd ?? line.unitPrice);
  } else if (
    priceListType === 'Wholesale' &&
    line.product.hasWholesale &&
    line.quantity.gte(minWholesale)
  ) {
    unitPrice = wholesale;
    isWholesaleApplied = true;
  } else {
    unitPrice = retail;
  }

  const roundedUnit = round4(unitPrice);
  const unitPriceBsS = effectivePriceBsS(
    roundedUnit,
    rate,
    line.isCustomPrice ? null : line.cashRule,
    neverRoundDown,
  );

  return {
    ...line,
    unitPrice: roundedUnit,
    unitPriceBsS,
    subtotal: round4(line.quantity.mul(roundedUnit)),
    subtotalBsS: roundDigital(line.quantity.mul(unitPriceBsS)),
    isWholesaleApplied,
  };
}

function recalculate(draft: DraftSale): DraftSale {
  const subtotal = round4(draft.lines.reduce((sum, line) => sum.plus(line.subtotal), D(0)));
  const subtotalBsS = roundDigital(draft.lines.reduce((sum, line) => sum.plus(line.subtotalBsS), D(0)));
  return {
    ...draft,
    subtotal,
    subtotalBsS,
    totalUsd: roundDigital(subtotal),
    totalBsS: roundDigital(subtotalBsS),
  };
}

function normalizeQuantity(product: Product, quantity: string | number): Decimal {
  const decimal = D(quantity);
  if (decimal.lte(0)) throw new Error('La cantidad debe ser mayor a cero.');
  if (product.isFractional) return decimal.toDecimalPlaces(3, DecimalJs.ROUND_HALF_UP);
  return decimal.trunc().lt(1) ? D(1) : decimal.trunc();
}

function DecimalMaxZero(value: Decimal): Decimal {
  return value.lt(0) ? D(0) : value;
}

function groupMovements(
  items: OfflineSaleRecord['items'],
  saleSyncId: string,
  occurredAtUtc: string,
  random: RandomBytes,
): Array<{ syncId: string; productSyncId: string; quantityChange: string; reason: string; movementDateUtc: string }> {
  const byProduct = new Map<string, Decimal>();
  for (const item of items) {
    byProduct.set(item.productSyncId, (byProduct.get(item.productSyncId) ?? D(0)).plus(item.quantity));
  }
  return Array.from(byProduct.entries()).map(([productSyncId, quantity]) => ({
    syncId: uuidV7(random, Date.parse(occurredAtUtc)),
    productSyncId,
    quantityChange: quantity.negated().toFixed(),
    reason: 'Venta sync',
    movementDateUtc: occurredAtUtc,
  }));
}
