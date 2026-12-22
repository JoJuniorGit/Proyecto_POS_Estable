import assert from 'node:assert/strict';
import { beforeEach, test } from 'node:test';
import type { HubApi } from '../api/client';
import { HubUnavailableError } from '../api/client';
import type {
  OcrExtractionResultDto,
  PriceListPreviewDto,
  SupplierInvoiceDetailDto,
} from '../api/types';
import { openNodeSqliteDriver } from '../db/nodeDriver';
import { LocalStore } from '../db/store';
import { deterministicRandom } from '../test/fixtures';
import {
  INVOICE_MAX_BYTES,
  PRICE_LIST_MAX_BYTES,
  buildConfirmLines,
  buildPriceListApplyItems,
  buildStageLines,
  buildStageLinesFromDraft,
  emptyDraftLine,
  hasReadableIdentifier,
  isValidEanUpc,
  matchDetectedSupplier,
  normalizeSupplierName,
  normalizeSupplierRif,
  ocrLinesToDraft,
  processPendingDocuments,
  validateDocumentFile,
} from './documents';

const NOW = '2026-12-12T12:00:00.000Z';
let store: LocalStore;

beforeEach(async () => {
  store = new LocalStore(openNodeSqliteDriver(), deterministicRandom(9), () => new Date(NOW));
  await store.initialize();
});

test('validateDocumentFile enforces kind, extension and size', () => {
  assert.equal(validateDocumentFile('invoice', 'factura.jpg', 1024), null);
  assert.equal(validateDocumentFile('invoice', 'factura.pdf', 1024), null);
  assert.match(validateDocumentFile('invoice', 'lista.xlsx', 1024) ?? '', /Formato no soportado/);
  assert.match(validateDocumentFile('invoice', 'foto.jpg', INVOICE_MAX_BYTES + 1) ?? '', /20 MB/);

  assert.equal(validateDocumentFile('price_list', 'lista.xlsx', 1024), null);
  assert.equal(validateDocumentFile('price_list', 'lista.csv', 1024), null);
  assert.match(validateDocumentFile('price_list', 'lista.xls', 1024) ?? '', /\.xls/);
  assert.match(validateDocumentFile('price_list', 'lista.csv', PRICE_LIST_MAX_BYTES + 1) ?? '', /10 MB/);
  assert.match(validateDocumentFile('price_list', 'lista.csv', 0) ?? '', /vacío/);
});

test('document queue persists status, preview, supplier and batch', async () => {
  const document = await store.enqueueDocument({
    kind: 'price_list',
    fileName: 'lista.xlsx',
    mimeType: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
    sizeBytes: 2048,
    localUri: 'file:///uploads/lista.xlsx',
  });

  assert.equal(document.status, 'pending');
  assert.deepEqual((await store.getPendingDocuments()).map((item) => item.id), [document.id]);

  await store.setDocumentSupplier(document.id, 4, 'Proveedor');
  await store.markDocumentUploading(document.id);
  assert.equal((await store.getPendingDocuments()).length, 0);

  await store.markDocumentPreview(document.id, '{"rows":[]}');
  let saved = await store.getDocument(document.id);
  assert.equal(saved?.status, 'preview');
  assert.equal(saved?.previewJson, '{"rows":[]}');
  assert.equal(saved?.supplierName, 'Proveedor');

  await store.setDocumentBatchId(document.id, '0196f7b7-0000-7000-8000-000000000000');
  await store.markDocumentStatus(document.id, 'applied', '{"appliedCount":1}');
  saved = await store.getDocument(document.id);
  assert.equal(saved?.status, 'applied');
  assert.equal(saved?.hubRef, '{"appliedCount":1}');
  assert.equal(saved?.batchId, '0196f7b7-0000-7000-8000-000000000000');

  await store.markDocumentError(document.id, 'Sin red');
  assert.equal((await store.getDocument(document.id))?.status, 'error');
  await store.retryDocument(document.id);
  saved = await store.getDocument(document.id);
  assert.equal(saved?.status, 'pending');
  assert.equal(saved?.error, null);

  await store.markDocumentUploading(document.id);
  await store.initialize();
  assert.equal((await store.getDocument(document.id))?.status, 'pending');

  await store.discardDocument(document.id);
  assert.equal(await store.getDocument(document.id), null);
});

test('processPendingDocuments uploads and stores previews without applying anything', async () => {
  const invoice = await store.enqueueDocument({
    kind: 'invoice',
    fileName: 'factura.jpg',
    mimeType: 'image/jpeg',
    sizeBytes: 1024,
    localUri: 'file:///uploads/factura.jpg',
  });
  const priceList = await store.enqueueDocument({
    kind: 'price_list',
    fileName: 'lista.csv',
    mimeType: 'text/csv',
    sizeBytes: 1024,
    localUri: 'file:///uploads/lista.csv',
  });
  let applyCalls = 0;
  const api = {
    ocrExtract: async () => ({ lines: [], detectedRif: null, detectedSupplierName: null, detectedInvoiceNumber: null }),
    priceListPreview: async () => {
      throw new Error('sin conexión');
    },
    applyPriceList: async () => {
      applyCalls += 1;
      return {};
    },
  } as unknown as HubApi;

  const result = await processPendingDocuments(api, store);

  assert.equal(result.processed, 1);
  assert.equal(result.failed, 1);
  assert.equal(applyCalls, 0);
  assert.equal((await store.getDocument(invoice.id))?.status, 'preview');
  const failed = await store.getDocument(priceList.id);
  assert.equal(failed?.status, 'error');
  assert.equal(failed?.error, 'sin conexión');
});

test('processPendingDocuments keeps network failures pending for the next sync', async () => {
  const document = await store.enqueueDocument({
    kind: 'price_list',
    fileName: 'lista.xlsx',
    mimeType: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
    sizeBytes: 1024,
    localUri: 'file:///uploads/lista.xlsx',
  });
  const api = {
    priceListPreview: async () => {
      throw new HubUnavailableError('sin red');
    },
  } as unknown as HubApi;

  const result = await processPendingDocuments(api, store);

  assert.equal(result.failed, 1);
  const saved = await store.getDocument(document.id);
  assert.equal(saved?.status, 'pending');
  assert.equal(saved?.error, 'sin red');
  assert.deepEqual((await store.getPendingDocuments()).map((item) => item.id), [document.id]);
});

test('payload builders map apply, staging and confirmation contracts', () => {
  const preview = {
    rows: [
      { productId: 1, priceUsd: '12', currentPriceUsd: '10', skipReason: null },
      { productId: 2, priceUsd: '10', currentPriceUsd: '10', skipReason: null },
      { productId: 3, priceUsd: '20', currentPriceUsd: '10', skipReason: 'Sin producto' },
      { productId: null, priceUsd: '30', currentPriceUsd: '10', skipReason: null },
    ],
  } as unknown as PriceListPreviewDto;
  assert.deepEqual(buildPriceListApplyItems(preview), [{ productId: 1, priceUsd: 12 }]);

  const ocr = {
    lines: [
      {
        supplierCode: 'S1',
        barcode: 'B1',
        name: 'Producto',
        quantity: '2',
        unitCost: '5.5',
        nameConfidence: 90,
        quantityConfidence: 80,
        unitCostConfidence: 70,
        extractedConversionFactor: null,
      },
    ],
  } as unknown as OcrExtractionResultDto;
  assert.deepEqual(buildStageLines(ocr), [
    {
      supplierCode: 'S1',
      barcode: 'B1',
      name: 'Producto',
      quantity: 2,
      unitCostDocument: 5.5,
      ocrNameConfidence: 90,
      ocrQuantityConfidence: 80,
      ocrUnitCostConfidence: 70,
      conversionFactor: null,
    },
  ]);

  const invoice = {
    lines: [
      { id: 11, resolvedProductId: 7 },
      { id: 12, resolvedProductId: null },
    ],
  } as unknown as SupplierInvoiceDetailDto;
  assert.deepEqual(buildConfirmLines(invoice), [
    { lineId: 11, isApproved: true, marginRetailOverride: null, marginWholesaleOverride: null },
  ]);
});

test('matchDetectedSupplier prefers normalized RIF then normalized name', () => {
  const suppliers = [
    { id: 1, rifOrNit: 'J-12345678-9', commercialName: 'Proveedor Uno' },
    { id: 2, rifOrNit: 'J-00000000-0', commercialName: 'Distribuidora Polar, C.A.' },
  ] as unknown as Parameters<typeof matchDetectedSupplier>[0];

  assert.equal(matchDetectedSupplier(suppliers, 'j-12345678-9', 'Otro Nombre')?.id, 1);
  assert.equal(matchDetectedSupplier(suppliers, 'J-999', 'DISTRIBUIDORA POLAR C A')?.id, 2);
  assert.equal(matchDetectedSupplier(suppliers, null, 'Proveedor Uno')?.id, 1);
  assert.equal(matchDetectedSupplier(suppliers, 'J-404', 'Inexistente'), null);
  assert.equal(matchDetectedSupplier(suppliers, null, null), null);
  assert.equal(normalizeSupplierRif('j-12.345.678-9'), 'J123456789');
  assert.equal(normalizeSupplierName('  Distribuidora   Polar, C.A. '), 'DISTRIBUIDORA POLAR C A');
});

test('editable OCR draft lines map to the staging contract and keep only readable rows', () => {
  const ocr = {
    lines: [
      {
        supplierCode: 'S1',
        barcode: '7591234567890',
        name: 'Producto',
        quantity: '2',
        unitCost: '5.5',
        nameConfidence: 90,
        quantityConfidence: 80,
        unitCostConfidence: 70,
        extractedConversionFactor: null,
      },
    ],
  } as unknown as OcrExtractionResultDto;

  const draft = ocrLinesToDraft(ocr);
  assert.deepEqual(draft, [
    {
      supplierCode: 'S1',
      barcode: '7591234567890',
      name: 'Producto',
      quantity: '2',
      unitCost: '5.5',
      ocrNameConfidence: 90,
      ocrQuantityConfidence: 80,
      ocrUnitCostConfidence: 70,
      conversionFactor: null,
    },
  ]);

  draft[0] = { ...draft[0], name: 'Producto editado', quantity: '3,5', unitCost: '10,25', barcode: '' };
  const blank = emptyDraftLine();
  assert.equal(hasReadableIdentifier(blank), false);
  assert.deepEqual(buildStageLinesFromDraft([draft[0], blank]), [
    {
      supplierCode: 'S1',
      barcode: null,
      name: 'Producto editado',
      quantity: 3.5,
      unitCostDocument: 10.25,
      ocrNameConfidence: 90,
      ocrQuantityConfidence: 80,
      ocrUnitCostConfidence: 70,
      conversionFactor: null,
    },
  ]);

  assert.deepEqual(buildStageLinesFromDraft([blank]), []);
  assert.equal(hasReadableIdentifier({ supplierCode: '', barcode: '', name: 'Solo nombre' }), true);
  assert.equal(hasReadableIdentifier({ supplierCode: 'S1', barcode: '', name: '' }), true);
  assert.equal(hasReadableIdentifier({ supplierCode: '', barcode: '7591234567890', name: '' }), true);
});

test('isValidEanUpc accepts only 8 to 14 digits when a barcode is provided', () => {
  assert.equal(isValidEanUpc(''), false);
  assert.equal(isValidEanUpc('   '), false);
  assert.equal(isValidEanUpc('1234567'), false);
  assert.equal(isValidEanUpc('12345678'), true);
  assert.equal(isValidEanUpc(' 7591234567890 '), true);
  assert.equal(isValidEanUpc('12345678901234'), true);
  assert.equal(isValidEanUpc('123456789012345'), false);
  assert.equal(isValidEanUpc('12A45678'), false);
});
