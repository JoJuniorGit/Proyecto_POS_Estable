import { describe, test } from 'node:test';
import assert from 'node:assert';
import React from 'react';
import { renderToString } from 'react-dom/server';
import PartialDeliveryModal, {
  NOTES_MAX_LENGTH,
  calculateDispatchSummary,
  calculateRemaining,
  clampNotes,
  clearAllQuantities,
  createDeliveryRows,
  fillAllWithPending,
  fillRowWithPending,
  formatProgressSummary,
  getInvoiceContextLabel,
  partitionDeliveryRows,
} from './PartialDeliveryModal.jsx';
import { clampQuantity, isConfirmEnabled } from '../../utils/deliveryProgress.js';
import { deliverPartialPickup, getDeliveryNoteBlob } from '../../services/pendingPickupApi.js';

async function withFetch(fetchImplementation, action) {
  const originalFetch = globalThis.fetch;
  globalThis.fetch = fetchImplementation;
  try {
    return await action();
  } finally {
    globalThis.fetch = originalFetch;
  }
}

describe('PartialDeliveryModal and delivery API', () => {
  test('server render includes accessible quantity controls and disables an empty dispatch', () => {
    const html = renderToString(React.createElement(PartialDeliveryModal, {
      pickup: {
        saleId: 42,
        invoiceNumber: 123,
        customerName: 'Cliente de prueba',
        items: [{ saleItemId: 7, productName: 'Producto en unidades', totalQuantity: 4, deliveredQuantity: 1, pendingQuantity: 3 }],
      },
      onClose: () => {},
      onConfirm: async () => {},
    }));

    assert.match(html, /role="dialog"/);
    assert.match(html, /aria-modal="true"/);
    assert.match(html, /aria-label="Registrar Retiro"/);
    assert.match(html, /<h2 class="ppd-title">Registrar Retiro<\/h2>/);
    assert.doesNotMatch(html, /Registrar Retiro Parcial/);
    assert.doesNotMatch(html, /Indique las cantidades físicas que se entregan hoy al cliente\./);
    assert.match(html, /Factura N° 000123 · Cliente de prueba/);
    assert.match(html, /class="ppd-header-main"/);
    assert.match(html, /No supere lo pendiente por producto\./);
    assert.match(html, /1 pendiente por entregar/);
    assert.match(html, /class="modal-close-btn ppd-close"/);
    assert.match(html, /Producto en unidades/);
    assert.match(html, /Pendiente: <!-- -->3/);
    assert.match(html, /PRODUCTO/);
    assert.match(html, /PENDIENTE/);
    assert.match(html, /ENTREGAR HOY/);
    assert.match(html, /QUEDARÍA/);
    assert.match(html, /Entregar todo/);
    assert.match(html, /Poner en 0/);
    assert.match(html, /step="1"/);
    assert.doesNotMatch(html, /Fraccionado/);
    assert.match(html, /Cantidad a retirar hoy/);
    assert.match(html, /aria-label="Notas opcionales"/);
    assert.match(html, /rows="1"/);
    assert.match(html, /0 \/ 300/);
    assert.match(html, /maxLength="300"/);
    assert.match(html, /Nota opcional: retira tercero autorizado, entrega parcial en empaque\.\.\./);
    assert.match(html, /Confirmar retiro/);
    assert.match(html, /Indique al menos 1 unidad para confirmar el retiro/);

    const submitButton = html.match(/<button\b[^>]*>/g)?.find((button) => button.includes('type="submit"'));
    assert.ok(submitButton?.includes('disabled'), 'dispatch confirmation starts disabled');
  });

  test('prefillPending starts every fractional quantity at its pending amount and enables confirmation', () => {
    const html = renderToString(React.createElement(PartialDeliveryModal, {
      pickup: {
        saleId: 42,
        invoiceNumber: 123,
        customerName: 'Cliente de prueba',
        items: [
          { saleItemId: 7, productName: 'Producto fraccionable', totalQuantity: 4, deliveredQuantity: 2.5, pendingQuantity: 1.5 },
          { saleItemId: 8, productName: 'Producto en unidades', totalQuantity: 2.5, deliveredQuantity: 1.625, pendingQuantity: 0.875 },
        ],
      },
      prefillPending: true,
      onClose: () => {},
      onConfirm: async () => {},
    }));

    const quantityInputs = html.match(/<input\b[^>]*class="input-field ppd-quantity-input"[^>]*>/g) || [];
    assert.equal(quantityInputs.length, 2);
    assert.match(quantityInputs[0], /value="1\.5"/);
    assert.match(quantityInputs[1], /value="0\.875"/);
    assert.match(quantityInputs[0], /step="any"/);
    assert.match(quantityInputs[0], /aria-invalid="false"/);
    assert.match(html, /Fraccionado/);
    assert.match(html, /Entregando 2\.375 de 2\.375 unidades · Retiro total/);
    assert.match(html, /✓ Completa hoy/);

    const submitButton = html.match(/<button\b[^>]*>/g)?.find((button) => button.includes('type="submit"'));
    assert.ok(submitButton && !submitButton.includes('disabled'), 'prefilled dispatch is ready to confirm');
  });

  test('quick actions fill pending, clear all, and maximize a single row', () => {
    const rows = createDeliveryRows([
      { saleItemId: 7, totalQuantity: 5, deliveredQuantity: 2, pendingQuantity: 3 },
      { saleItemId: 8, totalQuantity: 3, deliveredQuantity: 1, pendingQuantity: 2 },
    ]);

    assert.deepEqual(rows.map((row) => row.quantity), [0, 0]);
    assert.deepEqual(rows.map((row) => row.allowsDecimals), [false, false]);

    const filled = fillAllWithPending(rows);
    assert.deepEqual(filled.map((row) => row.quantity), [3, 2]);
    assert.ok(filled.every((row) => row.isInvalid === false));

    const cleared = clearAllQuantities(filled);
    assert.deepEqual(cleared.map((row) => row.quantity), [0, 0]);

    const singleMax = fillRowWithPending(cleared, 8);
    assert.deepEqual(singleMax.map((row) => row.quantity), [0, 2]);
  });

  test('remaining badge switches between complete, partial and untouched states', () => {
    assert.deepEqual(calculateRemaining({ pendingQuantity: 3, quantity: 0 }), {
      kind: 'pending',
      remaining: 3,
      label: '3 pend.',
    });
    assert.deepEqual(calculateRemaining({ pendingQuantity: 3, quantity: 1 }), {
      kind: 'partial',
      remaining: 2,
      label: '2 pend.',
    });
    assert.deepEqual(calculateRemaining({ pendingQuantity: 3, quantity: 3 }), {
      kind: 'complete',
      remaining: 0,
      label: '✓ Completa hoy',
    });
  });

  test('footer summary distinguishes empty, partial and full dispatch with pluralization', () => {
    const empty = calculateDispatchSummary([
      { pendingQuantity: 3, quantity: 0 },
      { pendingQuantity: 2, quantity: 0 },
    ]);
    assert.equal(empty.kind, 'empty');
    assert.equal(empty.text, 'Indique al menos 1 unidad para confirmar el retiro');

    const partial = calculateDispatchSummary([
      { pendingQuantity: 3, quantity: 1 },
      { pendingQuantity: 2, quantity: 0 },
    ]);
    assert.equal(partial.kind, 'partial');
    assert.equal(partial.text, 'Entregando 1 de 5 unidades · Retiro parcial');

    const full = calculateDispatchSummary([
      { pendingQuantity: 3, quantity: 3 },
      { pendingQuantity: 2, quantity: 2 },
    ]);
    assert.equal(full.kind, 'full');
    assert.equal(full.text, 'Entregando 5 de 5 unidades · Retiro total');

    const single = calculateDispatchSummary([{ pendingQuantity: 1, quantity: 1 }]);
    assert.equal(single.kind, 'full');
    assert.equal(single.text, 'Entregando 1 de 1 unidad · Retiro total');
  });

  test('partitioning separates pending and completed items and controls accordion default state', () => {
    const rows = createDeliveryRows([
      { saleItemId: 1, productName: 'Pendiente A', totalQuantity: 4, deliveredQuantity: 1, pendingQuantity: 3 },
      { saleItemId: 2, productName: 'Completado B', totalQuantity: 2, deliveredQuantity: 2, pendingQuantity: 0 },
    ]);
    const { pendingItems, completedItems } = partitionDeliveryRows(rows);
    assert.equal(pendingItems.length, 1);
    assert.equal(completedItems.length, 1);

    assert.equal(formatProgressSummary(2, 4), '4 de 6 entregados · 2 pendientes');
    assert.equal(formatProgressSummary(1, 1), '1 de 2 entregado · 1 pendiente');
    assert.equal(formatProgressSummary(2, 0), '2 pendientes por entregar');
    assert.equal(formatProgressSummary(1, 0), '1 pendiente por entregar');

    const mixedHtml = renderToString(React.createElement(PartialDeliveryModal, {
      pickup: {
        saleId: 77,
        invoiceNumber: 294,
        customerName: 'DIOni',
        items: [
          { saleItemId: 1, productName: 'Pendiente A', totalQuantity: 4, deliveredQuantity: 1, pendingQuantity: 3 },
          { saleItemId: 2, productName: 'Completado B', totalQuantity: 2, deliveredQuantity: 2, pendingQuantity: 0 },
        ],
      },
      onClose: () => {},
      onConfirm: async () => {},
    }));

    assert.match(mixedHtml, /1 de 2 entregado · 1 pendiente/);
    assert.match(mixedHtml, /Pendientes por entregar \(1\)/);
    assert.match(mixedHtml, /Ya entregados anteriormente \(1\)/);
    assert.match(mixedHtml, /aria-expanded="false"/);
    assert.match(mixedHtml, /Mostrar/);
    assert.doesNotMatch(mixedHtml, /Entregado anteriormente/);

    const onlyCompletedHtml = renderToString(React.createElement(PartialDeliveryModal, {
      pickup: {
        saleId: 78,
        invoiceNumber: 295,
        customerName: 'DIOni',
        items: [
          { saleItemId: 2, productName: 'Completado B', totalQuantity: 2, deliveredQuantity: 2, pendingQuantity: 0 },
        ],
      },
      onClose: () => {},
      onConfirm: async () => {},
    }));

    assert.match(onlyCompletedHtml, /aria-expanded="true"/);
    assert.match(onlyCompletedHtml, /Ocultar/);
    assert.match(onlyCompletedHtml, /Entregado anteriormente/);
    assert.match(onlyCompletedHtml, /2 und\./);
    assert.equal((onlyCompletedHtml.match(/<input\b/g) || []).length, 0);
  });

  test('confirm stays blocked for zero totals or lines above their pending quantity', () => {
    assert.equal(isConfirmEnabled([{ quantity: 0, pendingQuantity: 3 }]), false);
    assert.equal(isConfirmEnabled([{ quantity: 4, pendingQuantity: 3 }]), false);
    assert.equal(isConfirmEnabled([{ quantity: 1, pendingQuantity: 3 }]), true);

    assert.deepEqual(clampQuantity('4', 3), { value: 3, isInvalid: true });
    assert.deepEqual(clampQuantity('3', 3), { value: 3, isInvalid: false });
  });

  test('notes are capped at 300 characters and the invoice context is formatted', () => {
    assert.equal(NOTES_MAX_LENGTH, 300);
    assert.equal(clampNotes('x'.repeat(320)).length, 300);
    assert.equal(
      getInvoiceContextLabel({ invoiceNumber: 290, customerName: 'Maria Rodriguez' }),
      'Factura N° 000290 · Maria Rodriguez'
    );
  });

  test('deliverPartialPickup sends the full line payload and idempotency header', async () => {
    let request;
    const receipt = { deliveryId: 19, saleId: 42, deliveryStatus: 'PartiallyDelivered' };
    const result = await withFetch(async (url, options) => {
      request = { url, options };
      return new Response(JSON.stringify(receipt), {
        status: 201,
        headers: { 'Content-Type': 'application/json' },
      });
    }, () => deliverPartialPickup(
      42,
      [{ saleItemId: 7, quantity: 1.25 }],
      'Retira un familiar',
      'delivery-attempt-42'
    ));

    assert.deepEqual(result, receipt);
    assert.equal(request.url, 'http://localhost:5000/api/sales/42/deliveries');
    assert.equal(request.options.method, 'POST');
    assert.equal(request.options.credentials, 'include');
    assert.equal(request.options.headers['Idempotency-Key'], 'delivery-attempt-42');
    assert.deepEqual(JSON.parse(request.options.body), {
      items: [{ saleItemId: 7, quantity: 1.25 }],
      notes: 'Retira un familiar',
    });
  });

  test('getDeliveryNoteBlob fetches the sale-scoped PDF with the authenticated client', async () => {
    let request;
    const pdfBytes = new Uint8Array([37, 80, 68, 70]);
    const blob = await withFetch(async (url, options) => {
      request = { url, options };
      return new Response(pdfBytes, {
        status: 200,
        headers: { 'Content-Type': 'application/pdf' },
      });
    }, () => getDeliveryNoteBlob(42, 19));

    assert.ok(blob instanceof Blob);
    assert.equal(await blob.text(), '%PDF');
    assert.equal(request.url, 'http://localhost:5000/api/sales/42/deliveries/19/receipt');
    assert.equal(request.options.method, 'GET');
    assert.equal(request.options.credentials, 'include');
    assert.equal(request.options.headers.Accept, 'application/pdf');
  });
});
