/**
 * Fixtures de la galería dev de modales. No son datos productivos: solo dan forma
 * representativa a cada superficie para la captura visual.
 */

export const adminUser = {
  id: 1,
  name: 'Administrador',
  username: 'admin',
  role: 'Admin',
  cedula: '12345678',
};

export const monetaryProfile = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
  cashRoundingRule: 'Exact',
};

export const paymentMethods = [
  { id: 1, name: 'Efectivo Bs.S', code: 'VES_CASH', currency: 'Bs.S', isCash: true, isActive: true, displayOrder: 1 },
  { id: 2, name: 'Efectivo USD', code: 'USD_CASH', currency: 'USD', isCash: true, isActive: true, displayOrder: 2 },
  { id: 3, name: 'Pago Móvil', code: 'PM', currency: 'Bs.S', isCash: false, requiresReference: true, isActive: true, displayOrder: 3 },
];

export const customer = {
  id: 1,
  name: 'María Rodríguez',
  cedulaOrRif: 'V-12.345.678',
  phone: '0414-1234567',
  creditLimitUSD: 300,
  isActive: true,
};

export const product = {
  id: 1,
  name: 'Harina PAN 1kg',
  sku: 'HAR-001',
  barcode: '7591001',
  priceUSD: 1.5,
  priceRetailUSD: 1.5,
  priceWholesaleUSD: 1.35,
  priceBsS: 75,
  stockQuantity: 100,
  isActive: true,
  isFractional: false,
  unitOfMeasure: 'Und',
};

export const parentProduct = {
  ...product,
  id: 10,
  name: 'Jabón Asepxia',
  sku: 'JAB-010',
  priceUSD: 2.0,
  priceRetailUSD: 2.0,
  priceBsS: 100,
};

export const variants = [
  { id: 11, name: 'Jabón Asepxia 2x110g', sku: 'JAB-011', priceUSD: 2.0, priceRetailUSD: 2.0, priceBsS: 100, stockQuantity: 24, isActive: true },
  { id: 12, name: 'Jabón Asepxia 3x110g', sku: 'JAB-012', priceUSD: 2.8, priceRetailUSD: 2.8, priceBsS: 140, stockQuantity: 12, isActive: true },
];

export const sale = {
  id: 101,
  saleId: 101,
  invoiceNumber: 42,
  status: 'OnHold',
  date: new Date().toISOString(),
  customerId: 1,
  customerName: 'María Rodríguez',
  customerCedula: 'V-12.345.678',
  customerCedulaOrRif: 'V-12.345.678',
  subtotal: 4.3,
  subtotalUSD: 4.3,
  subtotalBsS: 215,
  totalUSD: 4.3,
  totalBsS: 215,
  effectiveTotalUSD: 4.3,
  appliedRate: 50,
  exchangeRate: 50,
  roundingAdjustment: 0,
  totalPaidUSD: 0,
  remainingBalanceUSD: 4.3,
  deliveryStatus: 'Delivered',
  priceListType: 'Retail',
  items: [
    {
      id: 1,
      saleItemId: 1,
      originalOrderItemId: 1,
      productId: 1,
      productName: 'Harina PAN 1kg',
      quantity: 2,
      unitPrice: 1.5,
      unitPriceUSD: 1.5,
      unitPriceBsS: 75,
      subtotal: 3,
      subtotalUSD: 3,
      subtotalBsS: 150,
      isFractional: false,
      unitOfMeasure: 'Und',
      availableDeliveredQuantity: 2,
      availableCustodyQuantity: 0,
      originalUnitPriceBsS: 75,
    },
    {
      id: 2,
      saleItemId: 2,
      originalOrderItemId: 2,
      productId: 2,
      productName: 'Arroz Primor 1kg',
      quantity: 1,
      unitPrice: 1.3,
      unitPriceUSD: 1.3,
      unitPriceBsS: 65,
      subtotal: 1.3,
      subtotalUSD: 1.3,
      subtotalBsS: 65,
      isFractional: false,
      unitOfMeasure: 'Und',
      availableDeliveredQuantity: 1,
      availableCustodyQuantity: 0,
      originalUnitPriceBsS: 65,
    },
  ],
  payments: [],
};

export const returnableSale = {
  saleId: 1,
  invoiceNumber: 42,
  isEligible: true,
  customerId: 1,
  customerName: 'María Rodríguez',
  customerCedula: 'V-12.345.678',
  originalExchangeRate: 50,
  hasOpenReceivable: false,
  openDebtUsd: 0,
  items: [
    {
      originalOrderItemId: 1,
      productId: 1,
      productName: 'Harina PAN 1kg',
      quantity: 2,
      availableDeliveredQuantity: 2,
      availableCustodyQuantity: 0,
      originalUnitPriceBsS: 75,
      isFractional: false,
      isCashAdvance: false,
    },
    {
      originalOrderItemId: 2,
      productId: 2,
      productName: 'Arroz Primor 1kg',
      quantity: 1,
      availableDeliveredQuantity: 1,
      availableCustodyQuantity: 0,
      originalUnitPriceBsS: 65,
      isFractional: false,
      isCashAdvance: false,
    },
  ],
};

export const receivable = {
  receivableId: 10,
  customerId: 1,
  customerName: 'María Rodríguez',
  customerCedulaOrRif: 'V-12.345.678',
  saleId: 1,
  invoiceNumber: 42,
  originalUSD: 100,
  balanceUSD: 60,
  originalBsS: 5000,
  historicalRate: 50,
  balanceTodayBsS: 3000,
  issuedAtUtc: new Date(Date.now() - 12 * 86400000).toISOString(),
  dueDateUtc: new Date(Date.now() + 18 * 86400000).toISOString(),
  status: 'Parcial',
  isOverdue: false,
};

export const paidReceivable = {
  obligationId: 10,
  invoiceNumber: 42,
  saleId: 1,
  customerName: 'María Rodríguez',
  customerDocument: 'V-12.345.678',
  issuedAt: new Date(Date.now() - 20 * 86400000).toISOString(),
  dueDate: new Date(Date.now() + 10 * 86400000).toISOString(),
  paidAt: new Date(Date.now() - 10 * 86400000).toISOString(),
  daysToSettle: 10,
  settledOnTime: true,
  originalAmountUsd: 100,
  totalPaidUsd: 100,
  totalPaidLocalHistorical: 5000,
  paymentsCount: 1,
  paymentMethodsSummary: 'Pago Móvil',
};

export const paidReceivablePayment = {
  paymentId: 1,
  paidAt: paidReceivable.paidAt,
  cashierName: 'Administrador',
  customerName: 'María Rodríguez',
  customerDocument: 'V-12.345.678',
  paymentMethodName: 'Pago Móvil',
  paymentCurrency: 'VES',
  amountPaidInCurrency: 5000,
  exchangeRateApplied: 50,
  amountCreditedUsd: 100,
  reference: '123456789',
  imputationMode: 'Por factura',
  status: 'Activo',
  allocations: [
    { obligationId: 10, invoiceNumber: 42, amountUsd: 100, amountBsS: 5000 },
  ],
  invoiceSummary: 'F00042',
};

export const paidTimeline = {
  obligationId: 10,
  invoiceNumber: 42,
  saleId: 1,
  customerName: 'María Rodríguez',
  customerDocument: 'V-12.345.678',
  status: 'Pagada',
  originalAmountUsd: 100,
  totalPaidUsd: 100,
  balanceUsd: 0,
  issuedAt: paidReceivable.issuedAt,
  dueDate: paidReceivable.dueDate,
  payments: [
    {
      paymentId: 1,
      sequenceNumber: 1,
      paidAt: paidReceivable.paidAt,
      paymentMethodName: 'Pago Móvil',
      paymentCurrency: 'VES',
      amountPaidInCurrency: 5000,
      exchangeRateApplied: 50,
      amountCreditedUsd: 100,
      reference: '123456789',
      imputationMode: 'Por factura',
      cashierName: 'Administrador',
      runningBalanceAfterUsd: 0,
      status: 'Activo',
      notes: null,
    },
  ],
};

export const creditStatement = {
  profile: {
    customerId: 1,
    customerName: 'María Rodríguez',
    isActive: true,
    isCreditEnabled: true,
    creditStatus: 0,
    creditLimitUSD: 300,
    currentDebtUSD: 60,
    availableCreditUSD: 240,
    utilizationPercent: 20,
    paymentTermDays: 30,
    creditGraceDays: 5,
    overdueUSD: 0,
    overdueCount: 0,
  },
  todayRate: 50,
  currentDebtTodayBsS: 3000,
  receivables: [
    {
      receivableId: 10,
      saleId: 1,
      invoiceNumber: 42,
      originalUSD: 100,
      balanceUSD: 60,
      originalBsS: 5000,
      historicalRate: 50,
      balanceTodayBsS: 3000,
      issuedAtUtc: new Date(Date.now() - 12 * 86400000).toISOString(),
      dueDateUtc: new Date(Date.now() + 18 * 86400000).toISOString(),
      status: 'Parcial',
      isOverdue: false,
    },
  ],
  payments: [
    {
      paymentId: 1,
      amountUSD: 40,
      amountBsS: 2000,
      paymentRate: 50,
      fxDifferenceBsS: 0,
      receivedAtUtc: new Date(Date.now() - 3 * 86400000).toISOString(),
      paymentMethodName: 'Pago Móvil',
      referenceNumber: '123456789',
    },
  ],
};

export const creditDetail = {
  customerId: 1,
  customerName: 'María Rodríguez',
  cedulaOrRif: 'V-12.345.678',
  phone: '0414-1234567',
  isDual: true,
  balanceLocal: 1250,
  balanceUsd: 25,
  advanceExpirationDays: 30,
  lots: [
    {
      id: 1,
      receiptNumber: 'AVC-000123',
      currency: 'VES',
      currencyDisplay: 'Bs.S',
      originalAmount: 1250,
      remainingAmount: 1250,
      statusLabel: 'Activo',
      createdAtUtc: new Date(Date.now() - 5 * 86400000).toISOString(),
      expiresAtUtc: new Date(Date.now() + 25 * 86400000).toISOString(),
    },
  ],
  movements: [],
};

export const advanceTicket = {
  lotId: 1,
  receiptNumber: 'AVC-000123',
  businessName: 'CommandCenter POS',
  businessRif: 'J-12345678-9',
  businessAddress: 'Av. Principal, Local 4, Caracas',
  businessPhone: '0212-1234567',
  createdAtUtc: new Date().toISOString(),
  createdAtLocalFormatted: new Date().toLocaleString('es-VE'),
  cashierName: 'Administrador',
  customerName: 'María Rodríguez',
  customerCedulaOrRif: 'V-12.345.678',
  paymentMethodName: 'Pago Móvil',
  paymentReference: '123456789',
  currency: 'VES',
  currencySymbol: 'Bs.S',
  amountReceived: 1250,
  balanceBefore: 0,
  balanceAfter: 1250,
  expiresAtUtc: new Date(Date.now() + 30 * 86400000).toISOString(),
  expirationLabel: 'Vence en 30 días',
  statusLabel: 'Activo',
  legalNotice: 'Este documento acredita saldo a favor para consumos futuros; no constituye factura fiscal.',
  thermalLines: ['CommandCenter POS', 'RIF: J-12345678-9', 'ANTICIPO AVC-000123', 'Cliente: María Rodríguez', 'Monto: Bs.S 1.250,00'],
};

export const pickup = {
  saleId: 2013,
  invoiceNumber: 279,
  date: new Date(Date.now() - 3 * 3600000).toISOString(),
  customerName: 'María Rodríguez',
  customerCedula: 'V-12.345.678',
  customerPhone: '0414-1234567',
  totalUSD: 10,
  totalBsS: 500,
  appliedRate: 50,
  totalUnits: 3,
  deliveredUnits: 1,
  deliveryStatus: 'PartiallyDelivered',
  items: [
    {
      saleItemId: 981,
      id: 981,
      productId: 1,
      productName: 'Harina PAN 1kg',
      quantity: 2,
      deliveredQuantity: 1,
      pendingQuantity: 1,
      unitPriceBsS: 75,
      subtotalBsS: 150,
      isFractional: false,
    },
    {
      saleItemId: 982,
      id: 982,
      productId: 2,
      productName: 'Arroz Primor 1kg',
      quantity: 1,
      deliveredQuantity: 0,
      pendingQuantity: 1,
      unitPriceBsS: 65,
      subtotalBsS: 65,
      isFractional: false,
    },
  ],
};

// Dense scenario for the partial-delivery modal: proves the product table keeps the
// vertical budget and scrolls under the sticky header instead of growing the modal.
const densePickupProductNames = [
  'Aceite Vatel 1L',
  'Leche Santa Bárbara 1L',
  'Café Fama de América 500g',
  'Azúcar Refinada 1kg',
  'Pasta Primor 1kg',
  'Atún Margarita 140g',
  'Sal Refinada 1kg',
  'Mayonesa Kraft 445g',
  'Salsa de Tomate Pampero 400g',
  'Jabón Las Llaves 250g',
  'Arroz Mary 1kg',
  'Caraotas Negras 1kg',
  'Harina de Maíz 1kg',
  'Galletas María 200g',
  'Jugo Yukery 1L',
  'Agua Minalba 5L',
];

const densePickupItems = densePickupProductNames.map((productName, index) => {
  const pendingQuantity = (index % 4) + 1;
  const unitPriceBsS = 50 + index * 5;
  return {
    saleItemId: 1031 + index,
    id: 1031 + index,
    productId: 31 + index,
    productName,
    quantity: pendingQuantity,
    deliveredQuantity: 0,
    pendingQuantity,
    unitPriceBsS,
    subtotalBsS: unitPriceBsS * pendingQuantity,
    isFractional: index % 6 === 0,
  };
});

export const partialDeliveryPickup = {
  ...pickup,
  items: [...pickup.items, ...densePickupItems],
};

export const orderDetail = {
  ...pickup,
  title: 'Detalle de pedido',
  documentLabel: 'F-00279',
  statusLabel: 'Parcial',
  statusTone: 'warning',
  customerDocument: pickup.customerCedula,
  customerPhone: pickup.customerPhone,
  operatorName: 'Administrador',
  // El contrato del modal lee las variantes `*Local`/`*Primary`; `pickup` (usado por
  // 11-partial-delivery) conserva su propia forma y no se muta. La tercera línea reconcilia
  // las líneas con los totales del pie (10 USD / 500 Bs.S a tasa 50).
  items: [
    ...pickup.items.map((item) => ({
      id: item.id,
      productName: item.productName,
      quantity: item.quantity,
      deliveredQuantity: item.deliveredQuantity,
      pendingQuantity: item.pendingQuantity,
      unitLabel: 'Und',
      unitPriceLocal: item.unitPriceBsS,
      unitPricePrimary: item.unitPriceBsS / pickup.appliedRate,
      subtotalLocal: item.subtotalBsS,
      subtotalPrimary: item.subtotalBsS / pickup.appliedRate,
    })),
    {
      id: 983,
      productName: 'Aceite Vatel 1L',
      quantity: 3,
      deliveredQuantity: 0,
      pendingQuantity: 3,
      unitLabel: 'Und',
      unitPriceLocal: 95,
      unitPricePrimary: 1.9,
      subtotalLocal: 285,
      subtotalPrimary: 5.7,
    },
  ],
  payments: [],
  showDeliveryProgress: true,
  rateLabel: 'Tasa aplicada',
  rateValue: 50,
  primaryTotal: 10,
  localTotal: 500,
  primaryTotalLabel: 'Total Factura',
  secondaryTotalLabel: 'Total equivalente',
  totalPaidUSD: 0,
  remainingBalanceUSD: 10,
};

export const pettyCashExpense = {
  id: 7,
  voucherNumber: 14,
  voucherCode: 'VCC-000014',
  sessionId: 1,
  category: 0,
  currency: 0,
  amountBsS: 350,
  amountUsd: 7,
  historicalRate: 50,
  concept: 'Compra de bolsas y guantes para el mostrador.',
  beneficiary: 'Juan Pérez',
  referenceNumber: 'REF-0014',
  createdByUserId: 1,
  createdAtUtc: new Date(Date.now() - 2 * 3600000).toISOString(),
  status: 0,
};

export const physicalMethods = [
  { paymentMethodId: 1, name: 'Efectivo Bs.S', currency: 'Bs.S', amountBsS: 7500, amountUsd: 150 },
  { paymentMethodId: 2, name: 'Efectivo USD', currency: 'USD', amountBsS: 5000, amountUsd: 100 },
];

export const returnTicket = {
  returnId: 5,
  returnNumber: 'DEV-000005',
  originalOrderId: 1,
  originalInvoiceNumber: 42,
  createdAtUtc: new Date().toISOString(),
  cashierName: 'Administrador',
  customerName: 'María Rodríguez',
  customerCedula: 'V-12.345.678',
  reasonLabel: 'Producto defectuoso o dañado',
  resolutionLabel: 'Cambio de producto',
  totalReturnedBsS: 215,
  totalReturnedUsd: 4.3,
  cxcDebtReducedUsd: 0,
  creditNoteGeneratedBsS: 0,
  localCurrencyCode: 'VES',
  localCurrencySymbol: 'Bs.S',
  isDual: true,
  companyName: 'COMMANDCENTER POS',
  companyRif: 'J-12345678-9',
  companyAddress: 'Av. Principal, Local 4, Caracas',
  items: [
    { productName: 'Harina PAN 1kg', goodConditionQty: 1, damagedMermaQty: 0, custodyReleasedQty: 0, lineTotalBsS: 75, lineTotalUsd: 1.5 },
  ],
};
