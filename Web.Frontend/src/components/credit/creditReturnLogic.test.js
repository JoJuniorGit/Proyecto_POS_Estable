// Rediseño 17: reglas puras de la devolución a crédito (cantidad, resumen y payload).
import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  buildCreditReturnItems,
  clampCreditReturnQty,
  computeCreditReturnSummary,
  formatCreditReturnInputValue,
  formatCreditReturnQty,
  formatCreditReturnUnits,
  parseCreditReturnQty,
  sanitizeCreditReturnQty,
  stepCreditReturnQty,
} from './creditReturnLogic.js';

const mixedLines = [
  { id: 1, quantity: 2, unitPrice: 1.5, isFractional: false },
  { id: 2, quantity: 3, unitPrice: 2, isFractional: true },
];

describe('creditReturnLogic — cantidades enteras (17)', () => {
  it('1. descarta decimales al sanitizar y parsear', () => {
    assert.equal(sanitizeCreditReturnQty('1,5', false), '1');
    assert.equal(parseCreditReturnQty('1,5', false), 1);
    assert.equal(sanitizeCreditReturnQty('12.34', false), '12');
  });

  it('2. limita contra lo vendido y usa paso ±1', () => {
    assert.equal(clampCreditReturnQty(99, 2, false), 2);
    assert.equal(clampCreditReturnQty(-3, 2, false), 0);
    assert.equal(clampCreditReturnQty(2.9, 2, false), 2);
    assert.equal(stepCreditReturnQty(false), 1);
  });
});

describe('creditReturnLogic — cantidades fraccionarias (17)', () => {
  it('3. normaliza a punto y conserva hasta 3 decimales', () => {
    assert.equal(sanitizeCreditReturnQty('1,2345', true), '1.234');
    assert.equal(parseCreditReturnQty('1,2345', true), 1.234);
    assert.equal(sanitizeCreditReturnQty('1.2.3', true), '1.23');
  });

  it('4. limita contra lo vendido y usa paso ±0,5', () => {
    assert.equal(clampCreditReturnQty(3.5, 2, true), 2);
    assert.equal(clampCreditReturnQty(1.2345, 2, true), 1.234);
    assert.equal(stepCreditReturnQty(true), 0.5);
  });

  it('5. muestra coma decimal en display e input', () => {
    assert.equal(formatCreditReturnQty(1.5, true), '1,5');
    assert.equal(formatCreditReturnInputValue('1.5', true), '1,5');
  });
});

describe('creditReturnLogic — resumen y payload (17)', () => {
  it('6. totaliza la selección en vivo y bloquea el envío vacío', () => {
    assert.deepStrictEqual(computeCreditReturnSummary(mixedLines, { 1: '2', 2: '1,5' }), {
      totalQuantity: 3.5,
      estimatedPrimary: 6,
      selectedCount: 2,
      canSubmit: true,
    });
    assert.deepStrictEqual(computeCreditReturnSummary(mixedLines, {}), {
      totalQuantity: 0,
      estimatedPrimary: 0,
      selectedCount: 0,
      canSubmit: false,
    });
  });

  it('7. arma el payload exacto y filtra líneas en cero', () => {
    assert.deepStrictEqual(buildCreditReturnItems(mixedLines, { 1: '2', 2: '1,5' }), [
      { saleItemId: 1, quantity: 2 },
      { saleItemId: 2, quantity: 1.5 },
    ]);
    assert.deepStrictEqual(buildCreditReturnItems(mixedLines, { 1: '0', 2: '' }), []);
    assert.deepStrictEqual(buildCreditReturnItems(mixedLines, {}), []);
  });

  it('8. etiqueta unidades en singular y plural', () => {
    assert.equal(formatCreditReturnUnits(2), '2 unidades');
    assert.equal(formatCreditReturnUnits(1), '1 unidad');
    assert.equal(formatCreditReturnUnits(1.5), '1,5 unidades');
  });
});
