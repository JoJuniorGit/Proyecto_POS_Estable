import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  CashTransactionSource,
  SOURCE_DEFINITIONS,
  getSourceLabel,
  getSourceIdByFilterKey,
  matchesSourceFilter,
} from './cashTransactionSource.js';

describe('cashTransactionSource — REQ-ADB-05 contract-aligned mapping', () => {
  it('exposes the server contract ordinals', () => {
    assert.equal(CashTransactionSource.Opening, 0);
    assert.equal(CashTransactionSource.SalePayment, 1);
    assert.equal(CashTransactionSource.CashAdvance, 2);
    assert.equal(CashTransactionSource.ManualAdjustment, 3);
    assert.equal(CashTransactionSource.Closing, 4);
    assert.equal(CashTransactionSource.CashIn, 5);
    assert.equal(CashTransactionSource.CashOut, 6);
    // Paso 11/12 (S5): abonos CxC y devoluciones de crédito.
    assert.equal(CashTransactionSource.CreditPayment, 7);
    assert.equal(CashTransactionSource.CreditRefund, 8);
    // Paso 13 / 8.188-T1 (S6): egreso de caja chica y su reversa compensatoria.
    assert.equal(CashTransactionSource.PettyCashExpense, 9);
    assert.equal(CashTransactionSource.PettyCashReversal, 10);
    // Fase 1 (Anticipos): ingreso por anticipo, egreso por anulación y retiro Admin.
    assert.equal(CashTransactionSource.CustomerAdvance, 11);
    assert.equal(CashTransactionSource.CustomerAdvanceVoid, 12);
    assert.equal(CashTransactionSource.CustomerAdvanceRefund, 13);
  });

  it('defines one {id, key, label} table covering every contract value', () => {
    const ids = SOURCE_DEFINITIONS.map((definition) => definition.id);

    assert.deepEqual([...ids].sort((a, b) => a - b), [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13]);
    for (const definition of SOURCE_DEFINITIONS) {
      assert.equal(typeof definition.id, 'number');
      assert.ok(definition.key.length > 0);
      assert.ok(definition.label.length > 0);
    }
  });

  it('labels 2 as Adelanto de efectivo, 3 as Ajuste Manual and 4 as Cierre Caja', () => {
    assert.equal(getSourceLabel(2), 'Adelanto de efectivo');
    assert.equal(getSourceLabel(3), 'Ajuste Manual');
    assert.equal(getSourceLabel(4), 'Cierre Caja');
    assert.equal(getSourceLabel(CashTransactionSource.CashAdvance), 'Adelanto de efectivo');
    assert.equal(getSourceLabel('CashAdvance'), 'Adelanto de efectivo');
    assert.equal(getSourceLabel('SalePayment'), 'Venta POS');
    assert.equal(getSourceLabel('Sale'), 'Venta POS');
    // Bloque 4 (S4): los movimientos manuales también van en sentence case.
    assert.equal(getSourceLabel(CashTransactionSource.CashIn), 'Ingreso de caja');
    assert.equal(getSourceLabel(CashTransactionSource.CashOut), 'Retiro de caja');
    // Paso 11/12 (S5): mismas etiquetas que el cliente WPF.
    assert.equal(getSourceLabel(7), 'Abono Crédito');
    assert.equal(getSourceLabel(8), 'Devolución Crédito');
    // Paso 13 / 8.188-T1 (S6): mismas etiquetas que el SourceDisplay del cliente WPF.
    assert.equal(getSourceLabel(9), 'Caja Chica');
    assert.equal(getSourceLabel(10), 'Reversa Caja Chica');
    assert.equal(getSourceLabel('PettyCashExpense'), 'Caja Chica');
    assert.equal(getSourceLabel('PettyCashReversal'), 'Reversa Caja Chica');
    // Fase 1 (Anticipos): mismas etiquetas que el SourceDisplay del cliente WPF.
    assert.equal(getSourceLabel(11), 'Anticipo Cliente');
    assert.equal(getSourceLabel(12), 'Anulación Anticipo');
    assert.equal(getSourceLabel(13), 'Devolución Anticipo');
    assert.equal(getSourceLabel('CustomerAdvance'), 'Anticipo Cliente');
  });

  it('resolves the advance filter to CashAdvance (2) and never to Closing (4)', () => {
    assert.equal(getSourceIdByFilterKey('advance'), 2);
    assert.equal(matchesSourceFilter('advance', 2), true);
    assert.equal(matchesSourceFilter('advance', 4), false);
    assert.equal(matchesSourceFilter('advance', 3), false);
  });

  it('resolves every filter key from the same table', () => {
    assert.equal(matchesSourceFilter('opening', 0), true);
    assert.equal(matchesSourceFilter('sale', 1), true);
    assert.equal(matchesSourceFilter('cashin', 5), true);
    assert.equal(matchesSourceFilter('cashout', 6), true);
    assert.equal(matchesSourceFilter('all', 4), true);
    assert.equal(matchesSourceFilter('unknown', 2), false);
  });

  it('never labels a non-advance value as an advance', () => {
    for (const source of [0, 1, 3, 4, 5, 6, 7, 8, 9, 10]) {
      assert.notEqual(getSourceLabel(source), 'Adelanto de efectivo');
    }
  });
});
