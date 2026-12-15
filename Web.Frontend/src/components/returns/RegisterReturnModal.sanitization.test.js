import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { sanitizeQtyInput } from './returnQtyRules.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const jsx = fs.readFileSync(path.resolve(__dirname, 'RegisterReturnModal.jsx'), 'utf-8');

describe('RegisterReturnModal — quantity sanitization regression (§8)', () => {
  it('1. main qty and merma qty reject letters/e/+/- on typing and paste', () => {
    assert.equal(sanitizeQtyInput('1e5', true), '');
    assert.equal(sanitizeQtyInput('-5', true), '');
    assert.equal(sanitizeQtyInput('+5', false), '');
    assert.equal(sanitizeQtyInput('abc12.3456xyz', true), '12.345');
    assert.equal(sanitizeQtyInput('abc12', false), '12');
  });

  it('2. both quantity inputs declare inputMode and maxLength (12 fractional / 9 integer)', () => {
    const qtyInputs = jsx.match(/<input[^>]*className=\{`rr-qty-input/g) || [];
    assert.ok(qtyInputs.length >= 2, 'main and merma inputs both render');
    assert.match(jsx, /inputMode=\{allowsDecimals \? 'decimal' : 'numeric'\}/);
    assert.match(jsx, /maxLength=\{allowsDecimals \? 12 : 9\}/);
  });

  it('3. both quantity inputs wire onChange and onPaste through the sanitizer', () => {
    assert.match(jsx, /onChange=\{\(e\) => handleQtyInputChange\(item, mainField, e\.target\.value\)\}/);
    assert.match(jsx, /onPaste=\{\(e\) => handleQtyPaste\(item, mainField, e\)\}/);
    assert.match(jsx, /onChange=\{\(e\) => handleQtyInputChange\(item, 'merma', e\.target\.value\)\}/);
    assert.match(jsx, /onPaste=\{\(e\) => handleQtyPaste\(item, 'merma', e\)\}/);
  });

  it('4. observations textarea is capped at the backend ceiling (500)', () => {
    assert.match(jsx, /rr-textarea[\s\S]*?maxLength=\{500\}/);
    assert.match(jsx, /id=\{`\$\{fieldId\}-notes`\}/);
  });
});
