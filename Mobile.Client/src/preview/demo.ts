import { Alert, Platform } from 'react-native';
import type { HubApi } from '../api/client';
import type {
  HubSaleHistoryDto,
  OcrExtractionResultDto,
  PriceListApplyRequestDto,
  PriceListApplyResultDto,
  PriceListPreviewDto,
  SalesAuditGroupDto,
  SalesAuditResponseDto,
  SupplierInvoiceDetailDto,
  SupplierInvoiceLineDto,
  SupplierLastUploadDto,
  SupplierProductPriceDto,
  SupplierSummaryDto,
  SyncSnapshotProductDto,
} from '../api/types';
import type { LocalStore, OfflineSaleRecord, SnapshotData } from '../db/store';
import { venezuelaDate } from '../domain/businessDay';
import { expoSecureStorage } from '../auth/expoSecureStorage';

const SEED_KEY = 'preview_seed_v1';
const RATE = '36.5';
const BASE_TIME = new Date();
const nowIso = (): string => new Date().toISOString();
const daysAgoIso = (days: number, hours = 0): string =>
  new Date(BASE_TIME.getTime() - days * 86_400_000 - hours * 3_600_000).toISOString();
const id = (suffix: number): string => `0191a000-0000-7000-8000-${String(suffix).padStart(12, '0')}`;

/** Web review preview only: enabled with `?preview=1` on the browser preview build. */
export function isPreviewMode(): boolean {
  if (Platform.OS !== 'web') return false;
  try {
    const location = (globalThis as unknown as { location?: { search?: string } }).location;
    return new URLSearchParams(location?.search ?? '').get('preview') === '1';
  } catch {
    return false;
  }
}

let alertBridgeInstalled = false;

/**
 * react-native-web's Alert.alert is a no-op; the browser preview bridges it to window.alert /
 * window.confirm so confirmations, validation errors and discard prompts stay visible.
 */
export function installPreviewAlertBridge(): void {
  if (alertBridgeInstalled || Platform.OS !== 'web') return;
  alertBridgeInstalled = true;
  const windowRef = globalThis as unknown as {
    alert?: (message: string) => void;
    confirm?: (message: string) => boolean;
  };
  const alertTarget = Alert as unknown as {
    alert: (
      title: string,
      message?: string,
      buttons?: Array<{ text?: string; style?: string; onPress?: () => void }>,
    ) => void;
  };
  alertTarget.alert = (title, message, buttons) => {
    const text = `${title}${message ? `\n\n${message}` : ''}`;
    if (buttons && buttons.length > 0) {
      const accept = buttons.find((button) => button.style === 'destructive')
        ?? buttons.find((button) => button.style !== 'cancel')
        ?? buttons[buttons.length - 1];
      if (!accept) return;
      if (windowRef.confirm?.(text)) accept.onPress?.();
      return;
    }
    windowRef.alert?.(text);
  };
}

/** Seeds the demo Admin session into the web storage used by AuthService. */
export async function seedPreviewAuth(): Promise<void> {
  const expectedHub = 'Vista previa local';
  const currentHub = await expoSecureStorage.getItem('cc.hubUrl');
  if (currentHub === expectedHub) {
    // Refresh the offline window on every preview load so the PIN unlock stays available.
    await expoSecureStorage.setItem('cc.lastOnlineLoginAt', nowIso());
    return;
  }
  await expoSecureStorage.setItem('cc.hubUrl', expectedHub);
  await expoSecureStorage.setItem('cc.deviceId', 'preview-device');
  await expoSecureStorage.setItem('cc.token', 'preview-token');
  await expoSecureStorage.setItem(
    'cc.user',
    JSON.stringify({ id: 1, cedula: '12345678', name: 'Admin Demo', role: 3, isActive: true }),
  );
  await expoSecureStorage.setItem('cc.cedula', '12345678');
  await expoSecureStorage.setItem('cc.lastOnlineLoginAt', nowIso());
  await expoSecureStorage.setItem('cc.windowHours', '72');
  // Clear any PIN from a previous preview seed so the first run shows the PIN setup screen.
  await expoSecureStorage.deleteItem('cc.pinHash');
  await expoSecureStorage.deleteItem('cc.pinSalt');
  await expoSecureStorage.deleteItem('cc.pinAt');
}

interface DemoSupplier extends SupplierSummaryDto {
  id: number;
}

interface DemoHubProduct {
  id: number;
  sku: string;
  name: string;
  costPriceUSD: number;
  profitMarginRetail: number;
  profitMarginWholesale: number;
  hasWholesale: boolean;
  unitsPerPackage: number;
  stock: number;
}

const DEMO_SUPPLIERS: DemoSupplier[] = [
  {
    id: 1,
    rifOrNit: 'J-12345678-9',
    commercialName: 'Droguería Demo',
    invoiceCurrency: 'USD',
    columnMapping: null,
  } as unknown as DemoSupplier,
  {
    id: 2,
    rifOrNit: 'J-87654321-0',
    commercialName: 'Distribuidora Norte',
    invoiceCurrency: 'USD',
    columnMapping: null,
  } as unknown as DemoSupplier,
  {
    id: 3,
    rifOrNit: 'J-00000000-0',
    commercialName: 'Droguería Sin Archivos',
    invoiceCurrency: 'USD',
    columnMapping: null,
  } as unknown as DemoSupplier,
];

const DEMO_PRODUCTS: DemoHubProduct[] = [
  {
    id: 1,
    sku: 'HAR-001',
    name: 'Harina P.A.N. 1kg',
    costPriceUSD: 1.05,
    profitMarginRetail: 35,
    profitMarginWholesale: 28,
    hasWholesale: true,
    unitsPerPackage: 1,
    stock: 24,
  },
  {
    id: 2,
    sku: 'AZU-002',
    name: 'Azúcar refinada 1kg',
    costPriceUSD: 1.9,
    profitMarginRetail: 30,
    profitMarginWholesale: 30,
    hasWholesale: false,
    unitsPerPackage: 1,
    stock: 18,
  },
  {
    id: 3,
    sku: 'LEC-003',
    name: 'Leche en polvo 900g',
    costPriceUSD: 5.4,
    profitMarginRetail: 40,
    profitMarginWholesale: 32,
    hasWholesale: true,
    unitsPerPackage: 12,
    stock: 9,
  },
  {
    id: 4,
    sku: 'CAF-004',
    name: 'Café molido 500g',
    costPriceUSD: 3.6,
    profitMarginRetail: 38,
    profitMarginWholesale: 30,
    hasWholesale: true,
    unitsPerPackage: 1,
    stock: 14,
  },
  {
    id: 5,
    sku: 'DET-005',
    name: 'Detergente 1kg',
    costPriceUSD: 2.6,
    profitMarginRetail: 32,
    profitMarginWholesale: 32,
    hasWholesale: false,
    unitsPerPackage: 1,
    stock: 11,
  },
];

const DEMO_SUPPLIER_PRICES: Record<number, SupplierProductPriceDto[]> = {
  1: [
    { supplierId: 2, supplierName: 'Distribuidora Norte', priceUsd: 1.32, updatedAtUtc: daysAgoIso(2), fileName: 'Precios_Norte.xlsx' },
    { supplierId: 1, supplierName: 'Droguería Demo', priceUsd: 1.28, updatedAtUtc: daysAgoIso(0, 2), fileName: 'Lista_Drogueria_Demo.xlsx' },
  ],
  3: [
    { supplierId: 2, supplierName: 'Distribuidora Norte', priceUsd: 5.9, updatedAtUtc: daysAgoIso(9), fileName: 'Precios_Norte.xlsx' },
  ],
};

function demoCategory(syncId: string, name: string): { syncId: string; name: string; normalizedName: string } {
  return { syncId, name, normalizedName: name.toUpperCase() };
}

function snapshotProduct(
  product: DemoHubProduct,
  categorySyncId: string,
  retailPrice: number,
  wholesalePrice: number,
): SyncSnapshotProductDto {
  const createdAt = daysAgoIso(30);
  const activeVersionId = id(2000 + product.id);
  return {
    syncId: id(1000 + product.id),
    sku: product.sku,
    name: product.name,
    description: `${product.name} (producto de demostración)`,
    isActive: true,
    isFractional: false,
    hasWholesale: product.hasWholesale,
    isCashAdvance: false,
    isGroupHeader: false,
    isStockShared: false,
    hasIndependentPricing: false,
    unitOfMeasure: 'Und',
    minWholesaleQuantity: 6,
    conversionFactor: 1,
    stockQuantity: product.stock,
    reservedQuantity: 0,
    lowStockThreshold: 3,
    priceUsd: retailPrice,
    priceRetailUsd: retailPrice,
    priceWholesaleUsd: wholesalePrice,
    priceBsS: Math.round(retailPrice * Number(RATE) * 100) / 100,
    roundingRuleUsd: 0,
    roundingRuleCashBs: 0,
    categorySyncIds: [categorySyncId],
    activePriceVersion: {
      syncId: activeVersionId,
      versionNumber: 1,
      priceUsd: retailPrice,
      priceRetailUsd: retailPrice,
      priceWholesaleUsd: wholesalePrice,
      profitMarginRetail: product.profitMarginRetail,
      profitMarginWholesale: product.profitMarginWholesale,
      roundingRuleUsd: 0,
      roundingRuleCashBs: 0,
      source: 'Manual',
      effectiveAtUtc: createdAt,
      createdAtUtc: createdAt,
    },
    createdAtUtc: createdAt,
    updatedAtUtc: createdAt,
  };
}

function snapshotData(): SnapshotData {
  const categoryIds = [id(3001), id(3002), id(3003)];
  const categories = [
    demoCategory(categoryIds[0], 'Alimentos'),
    demoCategory(categoryIds[1], 'Lácteos'),
    demoCategory(categoryIds[2], 'Limpieza'),
  ] as SnapshotData['categories'];
  const categoryFor: Record<number, string> = {
    1: categoryIds[0],
    2: categoryIds[0],
    3: categoryIds[1],
    4: categoryIds[0],
    5: categoryIds[2],
  };
  const products = DEMO_PRODUCTS.map((product) => {
    const retail = Math.round(product.costPriceUSD * (1 + product.profitMarginRetail / 100) * 100) / 100;
    const wholesale = product.hasWholesale
      ? Math.round(product.costPriceUSD * (1 + product.profitMarginWholesale / 100) * 100) / 100
      : retail;
    return snapshotProduct(product, categoryFor[product.id], retail, wholesale);
  });
  return {
    products,
    categories,
    settings: {
      'Pricing.DefaultCashBsRoundingRule': '0',
      'Pricing.DefaultEnforceMinimumMarginFloor': 'true',
      'Inventory.AllowNegativeStock': 'true',
    },
    exchangeRate: {
      syncId: id(4001),
      rate: Number(RATE),
      date: venezuelaDate(BASE_TIME),
      effectiveAtUtc: daysAgoIso(1),
      createdAtUtc: daysAgoIso(1),
      source: 'Bcv',
    } as SnapshotData['exchangeRate'],
    serverSequence: 100,
    snapshotVersion: 'preview-1',
    checksum: 'preview',
  };
}

function demoOcr(): OcrExtractionResultDto {
  return {
    lines: [
      {
        supplierCode: 'HAR-001',
        barcode: '7591234567890',
        name: 'Harina P.A.N. 1kg',
        quantity: 10,
        unitCost: 1.15,
        nameConfidence: 95,
        quantityConfidence: 92,
        unitCostConfidence: 93,
        extractedConversionFactor: null,
      },
      {
        supplierCode: 'AZU-002',
        barcode: null,
        name: 'Azúcar refinada 1kg',
        quantity: 8,
        unitCost: 2.05,
        nameConfidence: 88,
        quantityConfidence: 86,
        unitCostConfidence: 90,
        extractedConversionFactor: null,
      },
      {
        supplierCode: 'NUE-777',
        barcode: '7599999000011',
        name: 'Galletas demo 300g',
        quantity: 4,
        unitCost: 1.1,
        nameConfidence: 82,
        quantityConfidence: 80,
        unitCostConfidence: 84,
        extractedConversionFactor: null,
      },
    ],
    detectedRif: 'J-12345678-9',
    detectedSupplierName: 'Droguería Demo',
    detectedInvoiceNumber: '000123',
    detectedExchangeRate: null,
    rawExtractedText: null,
    preprocessedPreviewPng: null,
  };
}

function demoPriceListPreview(fileName: string, autoCreateMissing: boolean): PriceListPreviewDto {
  const rows: PriceListPreviewDto['rows'] = [
    {
      rowNumber: 4,
      code: 'HAR-001',
      barcode: '7591234567890',
      name: 'Harina P.A.N. 1kg',
      sourcePrice: 1.35,
      sourceCurrency: 'USD',
      priceUsd: 1.35,
      productId: 1,
      productSku: 'HAR-001',
      productName: 'Harina P.A.N. 1kg',
      matchMethod: 'ByBarcode',
      currentPriceUsd: 1.42,
      selectedPriceUsd: 1.42,
      marginPct: 0,
      skipReason: 'El precio actual ya es el máximo.',
      willCreateProduct: false,
    },
    {
      rowNumber: 5,
      code: 'AZU-002',
      barcode: null,
      name: 'Azúcar refinada 1kg',
      sourcePrice: 2.25,
      sourceCurrency: 'USD',
      priceUsd: 2.25,
      productId: 2,
      productSku: 'AZU-002',
      productName: 'Azúcar refinada 1kg',
      matchMethod: 'BySku',
      currentPriceUsd: 2.47,
      selectedPriceUsd: 2.47,
      marginPct: 0,
      skipReason: 'El precio actual ya es el máximo.',
      willCreateProduct: false,
    },
    {
      rowNumber: 6,
      code: 'LEC-003',
      barcode: null,
      name: 'Leche en polvo 900g',
      sourcePrice: 6.2,
      sourceCurrency: 'USD',
      priceUsd: 6.2,
      productId: 3,
      productSku: 'LEC-003',
      productName: 'Leche en polvo 900g',
      matchMethod: 'BySku',
      currentPriceUsd: 7.56,
      selectedPriceUsd: 7.56,
      marginPct: 0,
      skipReason: 'El precio actual ya es el máximo.',
      willCreateProduct: false,
    },
    autoCreateMissing
      ? {
          rowNumber: 7,
          code: 'GAL-777',
          barcode: '7590000111222',
          name: 'Galletas demo 300g',
          sourcePrice: 1.1,
          sourceCurrency: 'USD',
          priceUsd: 1.1,
          productId: null,
          productSku: null,
          productName: null,
          matchMethod: 'Create',
          currentPriceUsd: null,
          selectedPriceUsd: 1.1,
          marginPct: null,
          skipReason: null,
          willCreateProduct: true,
        }
      : {
          rowNumber: 7,
          code: 'GAL-777',
          barcode: '7590000111222',
          name: 'Galletas demo 300g',
          sourcePrice: 1.1,
          sourceCurrency: 'USD',
          priceUsd: 1.1,
          productId: null,
          productSku: null,
          productName: null,
          matchMethod: 'None',
          currentPriceUsd: null,
          selectedPriceUsd: null,
          marginPct: null,
          skipReason: 'Sin producto para el código o código de barras.',
          willCreateProduct: false,
        },
  ];
  return {
    fileName,
    fileHash: `demo-${autoCreateMissing ? 'create' : 'no-create'}`,
    sheetName: 'Lista de Precios',
    headerRowNumber: 3,
    headers: ['Código', 'Nombre', 'Código de Barras', 'Precio USD'],
    codeColumn: 'Código',
    nameColumn: 'Nombre',
    barcodeColumn: 'Código de Barras',
    priceColumn: 'Precio USD',
    sourceCurrency: 'USD',
    appliedRate: Number(RATE),
    totalRows: rows.length,
    validRows: rows.length,
    matchedRows: 3,
    unmatchedRows: 1,
    rows,
    warnings: [],
    willCreateRows: autoCreateMissing ? 1 : 0,
  };
}

function demoStagedInvoice(): SupplierInvoiceDetailDto {
  const createdAt = nowIso();
  const line = (
    lineId: number,
    product: DemoHubProduct | null,
    complete: Partial<SupplierInvoiceLineDto>,
  ): SupplierInvoiceLineDto => ({
    id: lineId,
    supplierCode: complete.supplierCode ?? (product?.sku ?? 'NUEVO-1'),
    barcode: complete.barcode ?? null,
    name: complete.name ?? (product?.name ?? 'Producto sin enlazar'),
    quantity: complete.quantity ?? 5,
    unitCostDocument: complete.unitCostDocument ?? (product?.costPriceUSD ?? 2.5),
    unitCostUSD: complete.unitCostUSD ?? (product?.costPriceUSD ?? 2.5),
    status: product ? 'Update' : 'New',
    resolvedProductId: product?.id ?? null,
    oldCostPriceUSD: product?.costPriceUSD ?? null,
    oldProfitMarginRetail: product?.profitMarginRetail ?? null,
    oldProfitMarginWholesale: product?.profitMarginWholesale ?? null,
    oldStockQuantity: product?.stock ?? null,
    marginRetailOverride: product?.profitMarginRetail ?? 30,
    marginWholesaleOverride: product?.profitMarginWholesale ?? 30,
    suggestedRetailPriceUSD: product ? 6.5 : null,
    suggestedWholesalePriceUSD: product ? 5.5 : null,
    isApproved: true,
    matchMethod: product ? 'BySku' : 'None',
    ocrNameConfidence: 90,
    ocrQuantityConfidence: 88,
    ocrUnitCostConfidence: 91,
    conversionFactor: 1,
    roundingRule: null,
    ...complete,
  });
  return {
    id: 900,
    supplierId: 2,
    status: 'PendingSync',
    currency: 'USD',
    appliedRate: 1,
    lines: [
      line(9001, DEMO_PRODUCTS[3], { supplierCode: 'CAF-004', name: 'Café molido 500g', quantity: 6, unitCostDocument: 3.75, unitCostUSD: 3.75 }),
      line(9002, null, { supplierCode: 'NUEVO-2', name: 'Producto sin enlazar', quantity: 3, unitCostDocument: 2.4, unitCostUSD: 2.4 }),
    ],
  };
}

function demoLastUploads(): SupplierLastUploadDto[] {
  return [
    {
      supplierId: 1,
      supplierName: 'Droguería Demo',
      fileName: 'Lista_Drogueria_Demo.xlsx',
      lastUploadedAtUtc: daysAgoIso(0, 2),
    },
    {
      supplierId: 2,
      supplierName: 'Distribuidora Norte',
      fileName: 'Precios_Norte.xlsx',
      lastUploadedAtUtc: daysAgoIso(1),
    },
    {
      supplierId: 3,
      supplierName: 'Droguería Sin Archivos',
      fileName: null,
      lastUploadedAtUtc: null,
    },
  ];
}

/** Seeds demo data into the local store once (persists in browser storage between loads). */
export async function seedPreviewData(store: LocalStore): Promise<void> {
  if ((await store.getMeta(SEED_KEY)) === '1') return;

  await store.applySnapshot(snapshotData());
  await store.replacePaymentMethods([
    { id: 1, name: 'Efectivo USD', isCash: true, isActive: true, requiresReference: false, currency: 'USD', displayOrder: 1 },
    { id: 2, name: 'Efectivo Bs.S', isCash: true, isActive: true, requiresReference: false, currency: 'VES', displayOrder: 2 },
    { id: 3, name: 'Pago Móvil', isCash: false, isActive: true, requiresReference: true, currency: 'VES', displayOrder: 3 },
    { id: 4, name: 'Punto de Venta', isCash: false, isActive: true, requiresReference: true, currency: 'VES', displayOrder: 4 },
  ]);

  // Invoice pending OCR preview (match-preview, VAT, C/U and direct confirm can be reviewed).
  const invoiceOcr = await store.enqueueDocument({
    kind: 'invoice',
    fileName: 'factura_drogueria_demo.jpg',
    mimeType: 'image/jpeg',
    sizeBytes: 184320,
    localUri: 'preview://factura_drogueria_demo.jpg',
    supplierId: 1,
    supplierName: 'Droguería Demo',
  });
  await store.markDocumentPreview(invoiceOcr.id, JSON.stringify(demoOcr()));

  // Invoice already staged (staged review with editable margins/C-U and link/create product).
  const stagedDoc = await store.enqueueDocument({
    kind: 'invoice',
    fileName: 'factura_norte_pendiente.pdf',
    mimeType: 'application/pdf',
    sizeBytes: 245760,
    localUri: 'preview://factura_norte_pendiente.pdf',
    supplierId: 2,
    supplierName: 'Distribuidora Norte',
  });
  await store.markDocumentPreview(stagedDoc.id, JSON.stringify(demoStagedInvoice()));
  await store.markDocumentStatus(stagedDoc.id, 'staged', '900');

  // Two pending price lists, one per supplier (multi-list queue + supplier spaces).
  const firstList = await store.enqueueDocument({
    kind: 'price_list',
    fileName: 'Lista_Drogueria_Demo.xlsx',
    mimeType: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
    sizeBytes: 24576,
    localUri: 'preview://Lista_Drogueria_Demo.xlsx',
    supplierId: 1,
    supplierName: 'Droguería Demo',
  });
  await store.markDocumentPreview(firstList.id, JSON.stringify(demoPriceListPreview('Lista_Drogueria_Demo.xlsx', true)));
  const secondList = await store.enqueueDocument({
    kind: 'price_list',
    fileName: 'Precios_Norte.xlsx',
    mimeType: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
    sizeBytes: 20480,
    localUri: 'preview://Precios_Norte.xlsx',
    supplierId: 2,
    supplierName: 'Distribuidora Norte',
  });
  await store.markDocumentPreview(secondList.id, JSON.stringify(demoPriceListPreview('Precios_Norte.xlsx', false)));

  // One pending upload (no hub in preview) to show the offline queue state.
  await store.enqueueDocument({
    kind: 'price_list',
    fileName: 'Lista_Sin_Proveedor.csv',
    mimeType: 'text/csv',
    sizeBytes: 4096,
    localUri: 'preview://Lista_Sin_Proveedor.csv',
  });

  // Two local sales (today's business day and yesterday) for the history screen.
  const harina = (await store.searchProducts({ search: 'HAR-001', limit: 1 }))[0];
  const azucar = (await store.searchProducts({ search: 'AZU-002', limit: 1 }))[0];
  const today = venezuelaDate(new Date());
  const yesterday = venezuelaDate(new Date(Date.now() - 86_400_000));
  if (harina && azucar) {
    const saleToday: OfflineSaleRecord = {
      syncId: id(7001),
      occurredAtUtc: nowIso(),
      businessDay: today,
      priceListType: 'Retail',
      saleType: 'Merchandise',
      appliedRate: RATE,
      subtotal: '3.94',
      totalUsd: '3.94',
      totalBsS: '143.81',
      subtotalBsS: '143.81',
      roundingAdjustment: '0',
      finalPaidAmountBsS: '143.81',
      primaryCurrencyCode: 'USD',
      secondaryCurrencyCode: 'VES',
      monetaryMode: 'Dual',
      appliedRateSource: 'Bcv',
      cashierId: 1,
      customerSyncId: null,
      customerName: 'Cliente Demo',
      customerCedula: 'V-12345678',
      items: [
        {
          productLocalId: harina.localId,
          productSyncId: harina.syncId,
          productName: harina.name,
          quantity: '2',
          unitPrice: '1.42',
          subtotal: '2.84',
          unitPriceBsS: '51.83',
          subtotalBsS: '103.66',
          unitCostUsd: null,
          unitCostLocal: null,
          roundingRuleCashBs: 0,
          isCustomPrice: false,
        },
        {
          productLocalId: azucar.localId,
          productSyncId: azucar.syncId,
          productName: azucar.name,
          quantity: '1',
          unitPrice: '2.47',
          subtotal: '2.47',
          unitPriceBsS: '90.16',
          subtotalBsS: '40.15',
          unitCostUsd: null,
          unitCostLocal: null,
          roundingRuleCashBs: 0,
          isCustomPrice: false,
        },
      ],
      payments: [
        {
          paymentMethodName: 'Efectivo USD',
          amount: '3.94',
          amountBsS: '143.81',
          exchangeRate: RATE,
          referenceNumber: null,
          currencyCode: 'USD',
          originalAmount: '3.94',
        },
      ],
      movements: [
        {
          syncId: id(7101),
          productSyncId: harina.syncId,
          quantityChange: '-2',
          reason: 'Sale',
          movementDateUtc: nowIso(),
        },
        {
          syncId: id(7102),
          productSyncId: azucar.syncId,
          quantityChange: '-1',
          reason: 'Sale',
          movementDateUtc: nowIso(),
        },
      ],
      outbox: { clientChangeId: id(7201), payloadJson: '{}' },
    };
    await store.saveOfflineSale(saleToday);

    const saleYesterday: OfflineSaleRecord = {
      ...saleToday,
      syncId: id(7002),
      occurredAtUtc: daysAgoIso(1, 1),
      businessDay: yesterday,
      customerName: 'Cliente de ayer',
      items: [
        {
          productLocalId: harina.localId,
          productSyncId: harina.syncId,
          productName: harina.name,
          quantity: '1',
          unitPrice: '1.42',
          subtotal: '1.42',
          unitPriceBsS: '51.83',
          subtotalBsS: '51.83',
          unitCostUsd: null,
          unitCostLocal: null,
          roundingRuleCashBs: 0,
          isCustomPrice: false,
        },
      ],
      payments: [
        {
          paymentMethodName: 'Efectivo Bs.S',
          amount: '51.83',
          amountBsS: '51.83',
          exchangeRate: RATE,
          referenceNumber: null,
          currencyCode: 'VES',
          originalAmount: '51.83',
        },
      ],
      movements: [
        {
          syncId: id(7103),
          productSyncId: harina.syncId,
          quantityChange: '-1',
          reason: 'Sale',
          movementDateUtc: daysAgoIso(1, 1),
        },
      ],
      outbox: { clientChangeId: id(7202), payloadJson: '{}' },
    };
    await store.saveOfflineSale(saleYesterday);
  }

  await store.setMeta(SEED_KEY, '1');
}

/** Local demo API so every changed screen can be reviewed without a hub connection. */
export function createPreviewApi(): HubApi {
  let nextSupplierId = 10;
  let nextInvoiceId = 950;
  let nextProductId = 500;
  const suppliers: DemoSupplier[] = [...DEMO_SUPPLIERS];
  const invoices = new Map<number, SupplierInvoiceDetailDto>();

  const clone = <T,>(value: T): T => JSON.parse(JSON.stringify(value)) as T;

  const previewToday = venezuelaDate(BASE_TIME);
  const previewYesterday = venezuelaDate(new Date(BASE_TIME.getTime() - 86_400_000));
  const previewDemoHubSales: HubSaleHistoryDto[] = [
    {
      id: 9001,
      invoiceNumber: 2041,
      date: nowIso(),
      businessDay: previewToday,
      syncId: id(9501),
      totalUSD: 12.5,
      appliedRate: Number(RATE),
      totalBsS: 456.25,
      effectiveTotalUSD: 12.5,
      status: 'Completed',
      finalPaidAmountBsS: 456.25,
      cashierName: 'Ana Pérez',
      customerName: 'Cliente Demo',
      customerCedula: 'V-12345678',
      items: [
        { id: 1, productName: 'Harina PAN 1kg', quantity: 2, unitPrice: 1.42, unitPriceBsS: 51.83, subtotalBsS: 103.66 },
        { id: 2, productName: 'Azúcar 1kg', quantity: 1, unitPrice: 2.47, unitPriceBsS: 90.16, subtotalBsS: 90.16 },
        { id: 3, productName: 'Café molido 250g', quantity: 2, unitPrice: 3.6, unitPriceBsS: 131.4, subtotalBsS: 262.8 },
      ],
      payments: [{ methodName: 'Efectivo USD', amountBsS: 456.25 }],
    },
    {
      id: 9002,
      invoiceNumber: 2040,
      date: daysAgoIso(0, 2),
      businessDay: previewToday,
      syncId: id(9502),
      totalUSD: 6.2,
      appliedRate: Number(RATE),
      totalBsS: 226.3,
      effectiveTotalUSD: 6.2,
      status: 'Completed',
      finalPaidAmountBsS: 226.3,
      cashierName: 'Carlos Díaz',
      customerName: 'María López',
      customerCedula: 'V-20111222',
      items: [
        { id: 1, productName: 'Leche en polvo 900g', quantity: 1, unitPrice: 4.2, unitPriceBsS: 153.3, subtotalBsS: 153.3 },
        { id: 2, productName: 'Pan canilla', quantity: 1, unitPrice: 2.0, unitPriceBsS: 73.0, subtotalBsS: 73.0 },
      ],
      payments: [{ methodName: 'Pago Móvil', amountBsS: 226.3, reference: 'PM-9182' }],
    },
    {
      id: 9003,
      invoiceNumber: 2038,
      date: daysAgoIso(1, 1),
      businessDay: previewYesterday,
      syncId: id(9503),
      totalUSD: 4.3,
      appliedRate: Number(RATE),
      totalBsS: 156.95,
      effectiveTotalUSD: 4.3,
      status: 'Completed',
      finalPaidAmountBsS: 156.95,
      cashierName: 'Ana Pérez',
      customerName: 'Pedro Pérez',
      customerCedula: 'V-99887766',
      items: [
        { id: 1, productName: 'Harina PAN 1kg', quantity: 1, unitPrice: 1.42, unitPriceBsS: 51.83, subtotalBsS: 51.83 },
        { id: 2, productName: 'Arroz 1kg', quantity: 1, unitPrice: 1.15, unitPriceBsS: 41.98, subtotalBsS: 41.98 },
        { id: 3, productName: 'Aceite 1L', quantity: 1, unitPrice: 1.73, unitPriceBsS: 63.14, subtotalBsS: 63.14 },
      ],
      payments: [{ methodName: 'Efectivo Bs.S', amountBsS: 156.95 }],
    },
  ];

  const findCatalogProduct = (value: string | null | undefined): DemoHubProduct | undefined => {
    const normalized = (value ?? '').trim().toUpperCase();
    if (!normalized) return undefined;
    return DEMO_PRODUCTS.find(
      (product) =>
        product.sku.toUpperCase() === normalized
        || product.name.toUpperCase().includes(normalized)
        || normalized.includes(product.sku.toUpperCase()),
    );
  };

  const toLine = (
    invoiceId: number,
    index: number,
    line: {
      supplierCode?: string | null;
      barcode?: string | null;
      name?: string | null;
      quantity?: number | string | null;
      unitCostDocument?: number | string | null;
      linkedProductId?: number | string | null;
      createNewProduct?: boolean;
      conversionFactor?: number | string | null;
      ocrNameConfidence?: number | string | null;
      ocrQuantityConfidence?: number | string | null;
      ocrUnitCostConfidence?: number | string | null;
    },
  ): SupplierInvoiceLineDto => {
    const product = line.createNewProduct
      ? undefined
      : line.linkedProductId != null
        ? DEMO_PRODUCTS.find((candidate) => candidate.id === Number(line.linkedProductId))
        : findCatalogProduct(line.barcode) ?? findCatalogProduct(line.supplierCode) ?? findCatalogProduct(line.name);
    const factor = Number(line.conversionFactor ?? 1) || 1;
    const unitCost = Number(line.unitCostDocument ?? 0);
    return {
      id: invoiceId * 100 + index,
      supplierCode: line.supplierCode ?? null,
      barcode: line.barcode ?? null,
      name: line.name ?? null,
      quantity: Number(line.quantity ?? 0),
      unitCostDocument: unitCost,
      unitCostUSD: unitCost / factor,
      status: product ? 'Update' : 'New',
      resolvedProductId: product?.id ?? null,
      oldCostPriceUSD: product?.costPriceUSD ?? null,
      oldProfitMarginRetail: product?.profitMarginRetail ?? null,
      oldProfitMarginWholesale: product?.profitMarginWholesale ?? null,
      oldStockQuantity: product?.stock ?? null,
      marginRetailOverride: product?.profitMarginRetail ?? 30,
      marginWholesaleOverride: product?.profitMarginWholesale ?? 30,
      suggestedRetailPriceUSD: null,
      suggestedWholesalePriceUSD: null,
      isApproved: true,
      matchMethod: product ? 'BySku' : 'None',
      ocrNameConfidence: line.ocrNameConfidence ?? null,
      ocrQuantityConfidence: line.ocrQuantityConfidence ?? null,
      ocrUnitCostConfidence: line.ocrUnitCostConfidence ?? null,
      conversionFactor: factor,
      roundingRule: null,
    };
  };

  const api = {
    getSuppliers: async (): Promise<SupplierSummaryDto[]> => clone(suppliers),
    createSupplier: async (request: { commercialName: string; rifOrNit?: string | null }): Promise<SupplierSummaryDto> => {
      const created = {
        id: nextSupplierId++,
        rifOrNit: request.rifOrNit ?? null,
        commercialName: request.commercialName.trim(),
        invoiceCurrency: 'USD',
        columnMapping: null,
      } as unknown as DemoSupplier;
      suppliers.push(created);
      return clone(created);
    },
    getSupplierLastUploads: async (): Promise<SupplierLastUploadDto[]> => clone(demoLastUploads()),
    getSupplierPrices: async (productId: number): Promise<SupplierProductPriceDto[]> =>
      clone(DEMO_SUPPLIER_PRICES[productId] ?? []),
    findHubProductBySku: async (sku: string) => {
      const product = DEMO_PRODUCTS.find((candidate) => candidate.sku.toUpperCase() === sku.trim().toUpperCase());
      if (!product) return null;
      return {
        id: product.id,
        sku: product.sku,
        name: product.name,
        costPriceUSD: product.costPriceUSD,
        profitMarginRetail: product.profitMarginRetail,
        profitMarginWholesale: product.profitMarginWholesale,
        hasWholesale: product.hasWholesale,
        unitsPerPackage: product.unitsPerPackage,
      };
    },
    getPricingPolicies: async () => ({
      usdRoundingRule: 0,
      cashBsRoundingRule: 0,
      enforceMinimumMarginFloor: true,
      defaultProfitMarginPercent: 30,
    }),
    getCurrentBusinessDay: async () => ({ businessDay: venezuelaDate(new Date()) }),
    getSalesHistory: async (params: {
      page: number;
      pageSize: number;
      startDate?: string | null;
      endDate?: string | null;
      search?: string | null;
    }) => {
      const start = (params.startDate ?? '').trim();
      const end = (params.endDate ?? '').trim();
      const term = (params.search ?? '').trim().toLowerCase();
      const rows = previewDemoHubSales.filter((sale) => {
        const day = String(sale.businessDay ?? '');
        if (start && day < start) return false;
        if (end && day > end) return false;
        if (!term) return true;
        const haystack = [
          sale.invoiceNumber ?? '',
          sale.customerName ?? '',
          sale.customerCedula ?? '',
          sale.cashierName ?? '',
          ...(sale.items ?? []).map((item) => item.productName ?? ''),
        ]
          .join(' ')
          .toLowerCase();
        return haystack.includes(term);
      });
      const page = Math.max(1, Number(params.page) || 1);
      const pageSize = Math.max(1, Number(params.pageSize) || 10);
      const offset = (page - 1) * pageSize;
      const items = rows.slice(offset, offset + pageSize);
      return { items, totalCount: rows.length, hasMore: offset + items.length < rows.length };
    },
    getSaleHistoryDetail: async (saleId: number) => {
      const found = previewDemoHubSales.find((sale) => Number(sale.id) === Number(saleId));
      if (!found) throw new Error('La venta solicitada no existe.');
      return clone(found);
    },
    getSalesAudit: async (closureId: number | null = null): Promise<SalesAuditResponseDto> => {
      const closures = [
        { id: 2, businessDay: previewToday, closedAtUtc: nowIso(), cashierName: 'Ana Pérez' },
        { id: 1, businessDay: previewYesterday, closedAtUtc: daysAgoIso(1), cashierName: 'Carlos Díaz' },
      ];
      const selected = closureId === 1 ? closures[1] : closures[0];
      const groups: SalesAuditGroupDto[] = selected.id === 1
        ? [
            { key: 'punto', label: 'Punto', items: [] },
            { key: 'biopago', label: 'Biopago', items: [] },
            {
              key: 'transferencia-pago-movil',
              label: 'Transferencia / Pago Móvil',
              totalAmountUsd: 4,
              totalAmountBsS: 146,
              items: [{
                saleId: 9003,
                invoiceNumber: 2038,
                paymentDateUtc: daysAgoIso(1, 1),
                customerName: 'Pedro Pérez',
                paymentMethodName: 'Transferencia / Pago Móvil',
                referenceNumber: 'PM-2038',
                amountUsd: 4,
                amountBsS: 146,
                currencyCode: 'Bs.S',
                isCashAdvance: false,
              }],
            },
          ]
        : [
            {
              key: 'punto',
              label: 'Punto',
              totalAmountUsd: 12.5,
              totalAmountBsS: 456.25,
              items: [{
                saleId: 9001,
                invoiceNumber: 2041,
                paymentDateUtc: nowIso(),
                customerName: 'Cliente Demo',
                paymentMethodName: 'Tarjeta (Punto de Venta)',
                referenceNumber: 'PDV-2041',
                amountUsd: 12.5,
                amountBsS: 456.25,
                currencyCode: 'Bs.S',
                isCashAdvance: false,
              }],
            },
            {
              key: 'biopago',
              label: 'Biopago',
              totalAmountUsd: 3.2,
              totalAmountBsS: 116.8,
              items: [{
                saleId: 9004,
                invoiceNumber: 2042,
                paymentDateUtc: nowIso(),
                customerName: 'María López',
                paymentMethodName: 'BIOpago',
                referenceNumber: 'BIO-2042',
                amountUsd: 3.2,
                amountBsS: 116.8,
                currencyCode: 'Bs.S',
                isCashAdvance: false,
              }],
            },
            {
              key: 'transferencia-pago-movil',
              label: 'Transferencia / Pago Móvil',
              totalAmountUsd: 6.2,
              totalAmountBsS: 226.3,
              items: [{
                saleId: 9002,
                invoiceNumber: 2040,
                paymentDateUtc: daysAgoIso(0, 2),
                customerName: 'María López',
                paymentMethodName: 'Transferencia / Pago Móvil',
                referenceNumber: 'PM-9182',
                amountUsd: 6.2,
                amountBsS: 226.3,
                currencyCode: 'Bs.S',
                isCashAdvance: false,
              }],
            },
          ];
      return clone({ closures, selectedClosure: selected, groups });
    },
    getActivePaymentMethods: async () => [
      { id: 1, name: 'Efectivo USD', isCash: true, isActive: true, requiresReference: false, currency: 'USD', displayOrder: 1 },
      { id: 2, name: 'Efectivo Bs.S', isCash: true, isActive: true, requiresReference: false, currency: 'VES', displayOrder: 2 },
      { id: 3, name: 'Pago Móvil', isCash: false, isActive: true, requiresReference: true, currency: 'VES', displayOrder: 3 },
    ],
    ocrExtract: async () => clone(demoOcr()),
    previewInvoiceMatches: async (request: {
      supplierId?: number | null;
      lines?: Array<{ barcode?: string | null; supplierCode?: string | null; name?: string | null }>;
    }) =>
      (request.lines ?? []).map((line, index) => {
        const product =
          findCatalogProduct(line.barcode) ?? findCatalogProduct(line.supplierCode) ?? findCatalogProduct(line.name);
        return {
          lineIndex: index,
          productId: product?.id ?? null,
          productName: product?.name ?? null,
          productSku: product?.sku ?? null,
          oldCostPriceUSD: product?.costPriceUSD ?? null,
          oldStockQuantity: product?.stock ?? null,
          matchMethod: product ? 'BySku' : 'None',
          oldProfitMarginRetail: product?.profitMarginRetail ?? null,
          oldProfitMarginWholesale: product?.profitMarginWholesale ?? null,
          conversionFactor: product?.unitsPerPackage ?? null,
        };
      }),
    priceListPreview: async (file?: { name?: string }, _supplierId?: number, autoCreateMissing = false) =>
      demoPriceListPreview(file?.name ?? 'Lista_Precios_Demo.xlsx', autoCreateMissing),
    applyPriceList: async (request: PriceListApplyRequestDto): Promise<PriceListApplyResultDto> => {
      const createdCount = (request.items ?? []).filter((item) => item.createIfMissing).length;
      return {
        batchId: request.batchId,
        replayed: false,
        appliedCount: (request.items ?? []).length,
        skippedCount: 0,
        createdCount,
        rows: [],
      };
    },
    stageSupplierInvoice: async (request: {
      supplierId?: number | string | null;
      currency?: string;
      appliedRate?: number | string;
      lines?: Array<Record<string, unknown>>;
    }): Promise<SupplierInvoiceDetailDto> => {
      const invoiceId = nextInvoiceId++;
      const detail: SupplierInvoiceDetailDto = {
        id: invoiceId,
        supplierId: Number(request.supplierId ?? 1),
        status: 'PendingSync',
        currency: request.currency ?? 'USD',
        appliedRate: Number(request.appliedRate ?? 1),
        lines: (request.lines ?? []).map((line, index) =>
          toLine(invoiceId, index, line as Parameters<typeof toLine>[2]),
        ),
      };
      invoices.set(invoiceId, detail);
      return clone(detail);
    },
    confirmSupplierInvoice: async (
      invoiceId: number,
      request: { lines?: Array<{ lineId: number | string; marginRetailOverride?: number | string | null; marginWholesaleOverride?: number | string | null }> },
    ): Promise<SupplierInvoiceDetailDto> => {
      const detail = invoices.get(invoiceId) ?? demoStagedInvoice();
      for (const confirmation of request.lines ?? []) {
        const line = detail.lines.find((candidate) => Number(candidate.id) === Number(confirmation.lineId));
        if (!line) continue;
        if (confirmation.marginRetailOverride != null) line.marginRetailOverride = Number(confirmation.marginRetailOverride);
        if (confirmation.marginWholesaleOverride != null) line.marginWholesaleOverride = Number(confirmation.marginWholesaleOverride);
      }
      const confirmed: SupplierInvoiceDetailDto = { ...detail, status: 'Confirmed' };
      invoices.set(invoiceId, confirmed);
      return clone(confirmed);
    },
    linkSupplierInvoiceLine: async (
      invoiceId: number,
      lineId: number,
      request: { productId: number | string },
    ): Promise<SupplierInvoiceDetailDto> => {
      const detail = invoices.get(invoiceId) ?? demoStagedInvoice();
      const line = detail.lines.find((candidate) => Number(candidate.id) === Number(lineId));
      const product = DEMO_PRODUCTS.find((candidate) => candidate.id === Number(request.productId));
      if (line && product) {
        line.resolvedProductId = product.id;
        line.name = product.name;
        line.status = 'Update';
        line.matchMethod = 'Manual';
        line.oldProfitMarginRetail = product.profitMarginRetail;
        line.oldProfitMarginWholesale = product.profitMarginWholesale;
      }
      invoices.set(invoiceId, detail);
      return clone(detail);
    },
    createProductFromInvoiceLine: async (
      invoiceId: number,
      lineId: number,
      request: { barcode?: string | null; name: string; profitMarginRetail?: number | null; profitMarginWholesale?: number | null },
    ): Promise<SupplierInvoiceDetailDto> => {
      const detail = invoices.get(invoiceId) ?? demoStagedInvoice();
      const line = detail.lines.find((candidate) => Number(candidate.id) === Number(lineId));
      if (line) {
        line.resolvedProductId = nextProductId++;
        line.name = request.name;
        line.status = 'New';
        line.matchMethod = 'Create';
        if (request.profitMarginRetail != null) line.marginRetailOverride = request.profitMarginRetail;
        if (request.profitMarginWholesale != null) line.marginWholesaleOverride = request.profitMarginWholesale;
      }
      invoices.set(invoiceId, detail);
      return clone(detail);
    },
    // 8.254: preview sin cartera CxC (la sección muestra estado vacío en modo demo).
    getCreditReceivables: async () => ({
      items: [],
      totalOpenUSD: 0,
      totalOverdueUSD: 0,
      openCount: 0,
      todayRate: Number(RATE),
      totalCount: 0,
      page: 1,
      pageSize: 50,
      hasMore: false,
      frequentDebtors: [],
    }),
    createCreditDebt: async () => ({
      receivableId: 1,
      saleId: 1,
      customerId: 1,
      customerName: 'Cliente Demo',
      origin: 'ManualDebt',
      originalUSD: 0,
      balanceUSD: 0,
      originalBsS: 0,
      historicalRate: Number(RATE),
      status: 'Vigente',
    }),
    registerCreditPayment: async () => ({ paymentId: 1, amountUSD: 0, amountBsS: 0, paymentRate: Number(RATE) }),
    getCreditStatement: async (customerId: number) => ({
      profile: { customerId, customerName: 'Cliente Demo', creditLimitUSD: 0, currentDebtUSD: 0, availableCreditUSD: 0, utilizationPercent: 0, paymentTermDays: 30, creditGraceDays: 0, overdueUSD: 0, overdueCount: 0 },
      todayRate: Number(RATE),
      currentDebtTodayBsS: 0,
      receivables: [],
      payments: [],
    }),
    getCustomers: async () => [],
    startOnlineSale: async () => ({ id: 1, status: 'Pending' }),
    addOnlineSaleItem: async () => undefined,
    updateOnlineSaleCustomer: async () => undefined,
    addOnlineReceivableLine: async () => undefined,
    completeOnlineSale: async () => 1,
  };

  return api as unknown as HubApi;
}
