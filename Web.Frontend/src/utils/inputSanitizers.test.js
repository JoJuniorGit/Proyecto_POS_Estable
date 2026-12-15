import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import {
  sanitizeIntegerInput,
  sanitizeQuantityInput,
  sanitizeDecimalInput,
  sanitizeCedulaRifInput,
  sanitizePhoneInput,
} from './inputSanitizers.js';
import { parseAmount } from './formatters.js';

describe('inputSanitizers.js sanitizeIntegerInput', () => {
  it('1. keeps digits only and preserves "" so the field can be cleared', () => {
    assert.equal(sanitizeIntegerInput('123'), '123');
    assert.equal(sanitizeIntegerInput(''), '');
    assert.equal(sanitizeIntegerInput(null), '');
    assert.equal(sanitizeIntegerInput(undefined), '');
  });

  it('2. strips letters, e/E, + and - from typing and paste', () => {
    assert.equal(sanitizeIntegerInput('abc123'), '123');
    assert.equal(sanitizeIntegerInput('1e5'), '15');
    assert.equal(sanitizeIntegerInput('-5'), '5');
    assert.equal(sanitizeIntegerInput('+42'), '42');
    assert.equal(sanitizeIntegerInput('12 34'), '1234');
  });

  it('3. slices to maxLength AFTER stripping invalid characters', () => {
    assert.equal(sanitizeIntegerInput('1234567', { maxLength: 6 }), '123456');
    assert.equal(sanitizeIntegerInput('ab1234567cd', { maxLength: 6 }), '123456');
    assert.equal(sanitizeIntegerInput('abc', { maxLength: 6 }), '');
  });

  it('4. clamps to min/max only when bounds are provided', () => {
    assert.equal(sanitizeIntegerInput('999999', { maxLength: 6, max: 100 }), '100');
    assert.equal(sanitizeIntegerInput('0', { min: 1 }), '1');
    assert.equal(sanitizeIntegerInput('007'), '007');
  });
});

describe('inputSanitizers.js sanitizeQuantityInput', () => {
  it('5. integer mode keeps digits only (separators removed)', () => {
    assert.equal(sanitizeQuantityInput('12', { allowDecimal: false }), '12');
    assert.equal(sanitizeQuantityInput('12.5', { allowDecimal: false }), '125');
    assert.equal(sanitizeQuantityInput('1,5', { allowDecimal: false }), '15');
    assert.equal(sanitizeQuantityInput('abc12xyz', { allowDecimal: false }), '12');
    assert.equal(sanitizeQuantityInput('', { allowDecimal: false }), '');
  });

  it('6. fractional mode allows a single separator and at most 3 decimals', () => {
    assert.equal(sanitizeQuantityInput('1,5', { allowDecimal: true }), '1,5');
    assert.equal(sanitizeQuantityInput('1.500', { allowDecimal: true }), '1.500');
    assert.equal(sanitizeQuantityInput('1.2345', { allowDecimal: true }), '1.234');
    assert.equal(sanitizeQuantityInput('abc12.3456xyz', { allowDecimal: true }), '12.345');
    assert.equal(sanitizeQuantityInput('1e5', { allowDecimal: true }), '15');
    assert.equal(sanitizeQuantityInput('-5', { allowDecimal: true }), '5');
    assert.equal(sanitizeQuantityInput('1.2.3', { allowDecimal: true }), '1.23');
  });

  it('7. caps oversized paste per §6 (integer <= 9 chars, fractional <= 12)', () => {
    assert.equal(sanitizeQuantityInput('1234567890123', { allowDecimal: false }).length, 9);
    const fractional = sanitizeQuantityInput('12345678.12345', { allowDecimal: true });
    assert.equal(fractional, '12345678.123');
    assert.equal(fractional.length, 12);
  });
});

describe('inputSanitizers.js sanitizeDecimalInput (strict USD/decimal)', () => {
  it('8. single separator, decimals capped at 2 by default, zero letters/symbols', () => {
    assert.equal(sanitizeDecimalInput('12.345'), '12.34');
    assert.equal(sanitizeDecimalInput('1.500'), '1.50');
    assert.equal(sanitizeDecimalInput('1,50'), '1,50');
    assert.equal(sanitizeDecimalInput('abc12.3456xyz'), '12.34');
    assert.equal(sanitizeDecimalInput('1e5'), '15');
    assert.equal(sanitizeDecimalInput('-5'), '5');
    assert.equal(sanitizeDecimalInput(''), '');
    assert.equal(sanitizeDecimalInput('12 34'), '1234');
  });

  it('9. honours maxDecimals for rates (4-6dp) and caps money at 15 chars', () => {
    assert.equal(sanitizeDecimalInput('0.123456', { maxDecimals: 4 }), '0.1234');
    assert.equal(sanitizeDecimalInput('0.1234567', { maxDecimals: 6 }), '0.123456');
    assert.equal(sanitizeDecimalInput('12345678901234567890.99').length, 15);
  });
});

describe('inputSanitizers.js sanitizeDecimalInput (local thousands)', () => {
  it('10. preserves VE grouping so local "1.500" keeps meaning 1500 for parseAmount', () => {
    assert.equal(sanitizeDecimalInput('1.500', { allowLocalThousands: true }), '1.500');
    assert.equal(sanitizeDecimalInput('12.345,67', { allowLocalThousands: true }), '12.345,67');
    assert.equal(sanitizeDecimalInput('1.234.567,89', { allowLocalThousands: true }), '1.234.567,89');
    assert.equal(parseAmount('1.500', { mode: 'local' }), 1500);
    assert.equal(parseAmount('1.500', { mode: 'decimal' }), 1.5);
  });

  it('11. caps decimals after the decimal comma and total length at 18', () => {
    assert.equal(sanitizeDecimalInput('1.234,567', { allowLocalThousands: true }), '1.234,56');
    assert.equal(sanitizeDecimalInput('123456789012345678901234,56789', { allowLocalThousands: true }).length, 18);
  });
});

describe('inputSanitizers.js sanitizeCedulaRifInput / sanitizePhoneInput', () => {
  it('12. cedula/RIF: uppercase [VEJGP0-9-] only, capped at 20', () => {
    assert.equal(sanitizeCedulaRifInput('v-12345678'), 'V-12345678');
    assert.equal(sanitizeCedulaRifInput('e-9876543'), 'E-9876543');
    assert.equal(sanitizeCedulaRifInput('abc123'), '123');
    assert.equal(sanitizeCedulaRifInput('J-301234567890123456789'), 'J-301234567890123456');
    assert.equal(sanitizeCedulaRifInput(''), '');
  });

  it('13. phone: [0-9+\\-\\s()] only, capped at 20', () => {
    assert.equal(sanitizePhoneInput('+58 (212) 555-1234'), '+58 (212) 555-1234');
    assert.equal(sanitizePhoneInput('abc0414xyz123'), '0414123');
    assert.equal(sanitizePhoneInput('04145551234567890123456789').length, 20);
    assert.equal(sanitizePhoneInput(''), '');
  });
});
