// 14B/S1: la ruta de captura del abono CxC parsea "1.500"/"12.345,67" como miles y convierte
// al USD del contrato con el mismo helper puro que usa el modal.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { resolveSinglePaymentUsd } from './CreditPaymentModal.jsx';

describe('CreditPaymentModal amount path [14B/S1]', () => {
  it('1. parses thousands formats in USD input', () => {
    assert.strictEqual(resolveSinglePaymentUsd('1.500', 'USD', 0), 1500);
    assert.strictEqual(resolveSinglePaymentUsd('12.345,67', 'USD', 0), 12345.67);
    assert.strictEqual(resolveSinglePaymentUsd('1,50', 'USD', 0), 1.5);
  });

  it('2. converts the parsed local amount with the day rate', () => {
    assert.strictEqual(resolveSinglePaymentUsd('1.500', 'VES', 2), 750);
    assert.strictEqual(resolveSinglePaymentUsd('12.345,67', 'VES', 10), 1234.57);
  });

  it('3. returns 0 for blank/invalid input', () => {
    assert.strictEqual(resolveSinglePaymentUsd('', 'USD', 0), 0);
    assert.strictEqual(resolveSinglePaymentUsd('abc', 'USD', 0), 0);
  });
});
