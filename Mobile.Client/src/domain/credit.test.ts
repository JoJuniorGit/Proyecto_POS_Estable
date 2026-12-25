import assert from 'node:assert/strict';
import { test } from 'node:test';
import { debtConceptLabel, debtDocumentLabel, isCxCOnlyDebt, isOpenReceivable } from './credit';

test('debtDocumentLabel distingue factura, deuda CxC sin factura y venta legacy', () => {
  assert.equal(debtDocumentLabel({ receivableId: 14, saleId: 9, invoiceNumber: 2040 }), 'F02040');
  assert.equal(debtDocumentLabel({ receivableId: 14, saleId: 9, invoiceNumber: null, origin: 'ManualDebt', concept: 'Préstamo' }), 'Deuda #14');
  assert.equal(debtDocumentLabel({ receivableId: 15, saleId: 88, invoiceNumber: null, origin: 'CreditSale' }), 'V88');
  assert.equal(isCxCOnlyDebt({ receivableId: 14, saleId: 9, origin: 'ProductDebt' }), true);
  assert.equal(isCxCOnlyDebt({ receivableId: 15, saleId: 88, origin: 'CreditSale' }), false);
  assert.equal(debtConceptLabel({ receivableId: 14, saleId: 9, origin: 'ManualDebt', concept: 'Préstamo' }), 'Préstamo');
  assert.equal(debtConceptLabel({ receivableId: 14, saleId: 9, origin: 'ManualDebt' }), 'Deuda de crédito');
});

test('isOpenReceivable exige estado abierto y saldo mayor a la tolerancia', () => {
  assert.equal(isOpenReceivable({ receivableId: 1, status: 'Vigente', balanceUSD: 10 }), true);
  assert.equal(isOpenReceivable({ receivableId: 1, status: 'Parcial', balanceUSD: 0.01 }), true);
  assert.equal(isOpenReceivable({ receivableId: 1, status: 'Vencida', balanceUSD: 5 }), true);
  assert.equal(isOpenReceivable({ receivableId: 1, status: 'Vigente', balanceUSD: 0.005 }), false);
  assert.equal(isOpenReceivable({ receivableId: 1, status: 'Pagada', balanceUSD: 10 }), false);
  assert.equal(isOpenReceivable({ receivableId: 1, status: 'Anulada', balanceUSD: 10 }), false);
  assert.equal(isOpenReceivable(null), false);
});
