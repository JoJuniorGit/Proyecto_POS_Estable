import { describe, it } from 'node:test';
import assert from 'node:assert';
import { resolveUnitOfMeasureLabel } from './unitOfMeasure.js';

describe('resolveUnitOfMeasureLabel', () => {
  it('traduce el enum numérico del backend a la etiqueta legible', () => {
    assert.strictEqual(resolveUnitOfMeasureLabel(1), 'Kg');
    assert.strictEqual(resolveUnitOfMeasureLabel(2), 'Grs');
    assert.strictEqual(resolveUnitOfMeasureLabel(3), 'Lb');
    assert.strictEqual(resolveUnitOfMeasureLabel(6), 'Ml');
    assert.strictEqual(resolveUnitOfMeasureLabel(0), 'Und');
  });

  it('tolera strings numéricos y nombres del enum', () => {
    assert.strictEqual(resolveUnitOfMeasureLabel('1'), 'Kg');
    assert.strictEqual(resolveUnitOfMeasureLabel('Kg'), 'Kg');
    assert.strictEqual(resolveUnitOfMeasureLabel('grs'), 'Grs');
  });

  it('cae a Und para valores vacíos o desconocidos', () => {
    assert.strictEqual(resolveUnitOfMeasureLabel(null), 'Und');
    assert.strictEqual(resolveUnitOfMeasureLabel(undefined), 'Und');
    assert.strictEqual(resolveUnitOfMeasureLabel(''), 'Und');
    assert.strictEqual(resolveUnitOfMeasureLabel(99), 'Und');
  });
});
