import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import {
  buildReturnLinePayload,
  buildReturnLinePayloadParts,
  buildReturnRows,
  clampQty,
  formatQtyDisplay,
  isQtyDecimalAllowed,
  parseQtyInput,
  partitionReturnableItems,
  sanitizeQtyInput,
  shouldExpandExhaustedByDefault,
  stepForQty,
} from './returnQtyRules.js';

const INTEGER_ONLY_MESSAGE = 'Este producto se vende por unidad; ingrese solo cantidades enteras.';

function unitItem(overrides = {}) {
  return {
    originalOrderItemId: 11,
    productName: 'Producto por unidad',
    isFractional: false,
    availableDeliveredQuantity: 3,
    availableCustodyQuantity: 0,
    totalAvailableToReturnQuantity: 3,
    ...overrides,
  };
}

function fractionalItem(overrides = {}) {
  return {
    originalOrderItemId: 22,
    productName: 'Producto por peso',
    isFractional: true,
    availableDeliveredQuantity: 1.5,
    availableCustodyQuantity: 0,
    totalAvailableToReturnQuantity: 1.5,
    ...overrides,
  };
}

const custodyItem = {
  originalOrderItemId: 33,
  productName: 'Producto en custodia',
  isFractional: false,
  availableCustodyQuantity: 1,
  availableDeliveredQuantity: 0,
  totalAvailableToReturnQuantity: 1,
};

describe('returnQtyRules — modo entero para productos por unidad (S3/S11)', () => {
  it('solo habilita decimales cuando el producto es fraccional', () => {
    assert.equal(isQtyDecimalAllowed(unitItem()), false);
    assert.equal(isQtyDecimalAllowed(fractionalItem()), true);
    assert.equal(isQtyDecimalAllowed({ isFractional: false }), false);
    assert.equal(isQtyDecimalAllowed(null), false);
  });

  it('usa paso ±1 y nunca conserva un decimal al pegar 0.5 o 1.25', () => {
    assert.equal(stepForQty(false), 1);
    assert.equal(sanitizeQtyInput('0.5', false), '0');
    assert.equal(sanitizeQtyInput('0,5', false), '0');
    assert.equal(sanitizeQtyInput('1.25', false), '1');
    assert.equal(sanitizeQtyInput('1,25', false), '1');
    assert.equal(sanitizeQtyInput('0.5', false).includes('.'), false);
    assert.equal(sanitizeQtyInput('1.25', false).includes('.'), false);
    assert.equal(parseQtyInput('0.5', false), 0);
    assert.equal(parseQtyInput('1.25', false), 1);
  });

  it('rechaza decimales antes de enviar y devuelve el mensaje exacto sin payload', () => {
    for (const [reingreso, merma] of [['0.5', '0'], ['1.25', '0'], ['0', '0.5']]) {
      const line = buildReturnLinePayload(unitItem(), reingreso, merma);
      assert.equal(line.error, INTEGER_ONLY_MESSAGE);
      assert.equal(line.payload, null);
      assert.equal(line.total, 0);
    }
  });

  it('acepta 1 con stepper ±1 y payload entero', () => {
    const line = buildReturnLinePayload(unitItem(), '1', '0');
    assert.equal(line.error, null);
    assert.deepEqual(line.payload, {
      originalOrderItemId: 11,
      goodConditionQty: 1,
      damagedMermaQty: 0,
      custodyReleasedQty: 0,
    });
    assert.equal(line.total, 1);

    assert.equal(clampQty(parseQtyInput('0', false) + stepForQty(false), 3, false), 1);
    assert.equal(clampQty(parseQtyInput('1', false) - stepForQty(false), 3, false), 0);
    assert.equal(clampQty(parseQtyInput('3', false) + stepForQty(false), 3, false), 3);
    assert.equal(formatQtyDisplay(1, false), '1');
  });
});

describe('returnQtyRules — modo decimal para productos fraccionales/por peso (S4/S11)', () => {
  it('acepta 0.5 y 1.25, normaliza coma y respeta la escala de 3 decimales', () => {
    assert.equal(stepForQty(true), 0.5);
    assert.equal(sanitizeQtyInput('0,5', true), '0.5');
    assert.equal(sanitizeQtyInput('1.25', true), '1.25');
    assert.equal(sanitizeQtyInput('1,25', true), '1.25');
    assert.equal(sanitizeQtyInput('1.23456', true), '1.234');
    assert.equal(parseQtyInput('0.5', true), 0.5);
    assert.equal(parseQtyInput('1.25', true), 1.25);
  });

  it('rechaza pegado negativo y notación científica (S4)', () => {
    assert.equal(sanitizeQtyInput('-1.5', true), '');
    assert.equal(sanitizeQtyInput('1e-3', true), '');
    assert.equal(sanitizeQtyInput('1e5', true), '');
    assert.equal(parseQtyInput('-1.5', true), 0);
  });

  it('recorta exactamente al máximo fraccional y conserva el decimal en el payload', () => {
    assert.equal(clampQty(parseQtyInput('2', true), 1.5, true), 1.5);
    assert.equal(clampQty(parseQtyInput('1.25', true), 1.5, true), 1.25);
    assert.equal(formatQtyDisplay(1.5, true), '1,5');

    const half = buildReturnLinePayload(fractionalItem(), '0.5', '0');
    assert.equal(half.error, null);
    assert.equal(half.payload.goodConditionQty, 0.5);

    const line = buildReturnLinePayload(fractionalItem(), '1.25', '0');
    assert.equal(line.error, null);
    assert.equal(line.total, 1.25);
    assert.deepEqual(line.payload, {
      originalOrderItemId: 22,
      goodConditionQty: 1.25,
      damagedMermaQty: 0,
      custodyReleasedQty: 0,
    });
  });
});

describe('returnQtyRules — mapeo transparente de custodia (S6/S11)', () => {
  it('libera custodia primero y deja en buen estado solo el excedente', () => {
    const line = buildReturnLinePayload(custodyItem, '1', '0');
    assert.equal(line.error, null);
    assert.equal(line.custodyReleased, 1);
    assert.equal(line.good, 0);
    assert.equal(line.total, 1);
    assert.deepEqual(line.payload, {
      originalOrderItemId: 33,
      goodConditionQty: 0,
      damagedMermaQty: 0,
      custodyReleasedQty: 1,
    });
  });

  it('rechaza merma por encima de lo entregado disponible', () => {
    const line = buildReturnLinePayload(custodyItem, '0', '1');
    assert.equal(line.error, 'La merma excede las unidades entregadas disponibles (0).');
    assert.equal(line.payload, null);
  });

  it('rechaza reingreso + merma por encima del total disponible', () => {
    const line = buildReturnLinePayload(custodyItem, '1', '1');
    assert.equal(line.error, 'Reingreso + merma excede lo disponible para devolver (1).');
    assert.equal(line.payload, null);
  });
});

describe('returnQtyRules — partición de artículos agotados (S7/S11)', () => {
  it('envía a exhaustados los totales <= 0 y deja editables los positivos', () => {
    const items = [
      { id: 'editable', totalAvailableToReturnQuantity: 1.5 },
      { id: 'cero', totalAvailableToReturnQuantity: 0 },
      { id: 'negativo', totalAvailableToReturnQuantity: -0.5 },
    ];

    const { editable, exhausted } = partitionReturnableItems(items);
    assert.deepEqual(editable.map((item) => item.id), ['editable']);
    assert.deepEqual(exhausted.map((item) => item.id), ['cero', 'negativo']);

    const empty = partitionReturnableItems([]);
    assert.deepEqual(empty.editable, []);
    assert.deepEqual(empty.exhausted, []);
  });
});

describe('returnQtyRules — auto-expand de agotados (S7/S10)', () => {
  it('expande solo cuando hay agotados y no queda ningún artículo elegible', () => {
    const exhausted = [{ id: 'cero' }, { id: 'negativo' }];
    const editable = [{ id: 'editable' }];

    assert.equal(shouldExpandExhaustedByDefault([], exhausted), true);
    assert.equal(shouldExpandExhaustedByDefault(editable, exhausted), false);
    assert.equal(shouldExpandExhaustedByDefault(editable, []), false);
    assert.equal(shouldExpandExhaustedByDefault([], []), false);
  });

  it('tolera entradas no-array sin expandir el acordeón', () => {
    assert.equal(shouldExpandExhaustedByDefault(null, undefined), false);
    assert.equal(shouldExpandExhaustedByDefault(undefined, [{ id: 'cero' }]), true);
    assert.equal(shouldExpandExhaustedByDefault([{ id: 'editable' }], undefined), false);
  });
});

describe('returnQtyRules — filas por origen y payload consolidado (custodia sin +stock)', () => {
  it('parte un ítem mixto en dos filas y mantiene las filas puras', () => {
    const rows = buildReturnRows([
      { originalOrderItemId: 1, availableDeliveredQuantity: 2, availableCustodyQuantity: 0, isFractional: false },
      { originalOrderItemId: 2, availableDeliveredQuantity: 0, availableCustodyQuantity: 3, isFractional: false },
      { originalOrderItemId: 3, availableDeliveredQuantity: 2, availableCustodyQuantity: 3, isFractional: false },
    ]);

    assert.equal(rows.length, 4);
    assert.deepEqual(rows.map((row) => row.key), ['1-delivered', '2-custody', '3-delivered', '3-custody']);
    assert.equal(rows.find((row) => row.key === '2-custody').availableQuantity, 3);
    assert.equal(rows.filter((row) => row.item.originalOrderItemId === 3).length, 2);
  });

  it('arma el payload de una devolución 100% en custodia sin merma', () => {
    const line = buildReturnLinePayloadParts(
      { originalOrderItemId: 2, availableDeliveredQuantity: 0, availableCustodyQuantity: 3, isFractional: false },
      { reingreso: '0', merma: '0', custody: '3' }
    );

    assert.equal(line.error, null);
    assert.deepEqual(line.payload, {
      originalOrderItemId: 2,
      goodConditionQty: 0,
      damagedMermaQty: 0,
      custodyReleasedQty: 3,
    });
    assert.equal(line.total, 3);
  });

  it('arma un payload mixto consolidado por SaleItemId', () => {
    const line = buildReturnLinePayloadParts(
      { originalOrderItemId: 3, availableDeliveredQuantity: 2, availableCustodyQuantity: 3, isFractional: false },
      { reingreso: '1', merma: '1', custody: '2' }
    );

    assert.equal(line.error, null);
    assert.deepEqual(line.payload, {
      originalOrderItemId: 3,
      goodConditionQty: 1,
      damagedMermaQty: 1,
      custodyReleasedQty: 2,
    });
    assert.equal(line.total, 4);
  });

  it('prohíbe merma sobre custodia pura', () => {
    const line = buildReturnLinePayloadParts(
      { originalOrderItemId: 2, availableDeliveredQuantity: 0, availableCustodyQuantity: 3, isFractional: false },
      { reingreso: '0', merma: '1', custody: '0' }
    );

    assert.equal(line.error, 'No aplica merma a mercancía en custodia.');
    assert.equal(line.payload, null);
  });

  it('rechaza liberar más custodia que la pendiente', () => {
    const line = buildReturnLinePayloadParts(
      { originalOrderItemId: 2, availableDeliveredQuantity: 0, availableCustodyQuantity: 1, isFractional: false },
      { reingreso: '0', merma: '0', custody: '2' }
    );

    assert.match(line.error, /excede lo pendiente/);
    assert.equal(line.payload, null);
  });
});