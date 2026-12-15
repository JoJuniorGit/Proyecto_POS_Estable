import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { sanitizeQuantityInput } from '../../utils/inputSanitizers.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const jsx = fs.readFileSync(path.resolve(__dirname, 'PartialDeliveryModal.jsx'), 'utf-8');

describe('PartialDeliveryModal — quantity sanitization regression (§7)', () => {
  it('1. Cantidad a retirar hoy is no longer a raw number input accepting e/+/-', () => {
    assert.doesNotMatch(jsx, /type="number"/);
    assert.match(jsx, /type="text"/);
    assert.match(jsx, /inputMode=\{row\.allowsDecimals \? 'decimal' : 'numeric'\}/);
  });

  it('2. quantity is sanitized on change and paste with the fractional flag', () => {
    assert.match(jsx, /sanitizeQuantityInput\(event\.target\.value, \{ allowDecimal: row\.allowsDecimals \}\)/);
    assert.match(jsx, /onPaste=/);
    assert.match(jsx, /sanitizeQuantityInput\(event\.clipboardData\?\.getData\('text'\) \?\? '', \{ allowDecimal: row\.allowsDecimals \}\)/);
  });

  it('3. pasted/typed letters never survive the shared sanitizer', () => {
    assert.equal(sanitizeQuantityInput('abc12.3456xyz', { allowDecimal: true }), '12.345');
    assert.equal(sanitizeQuantityInput('1e5', { allowDecimal: true }), '15');
    assert.equal(sanitizeQuantityInput('-5', { allowDecimal: false }), '5');
  });

  it('4. notes stay capped at 300', () => {
    assert.match(jsx, /maxLength=\{NOTES_MAX_LENGTH\}/);
  });
});
