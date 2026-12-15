import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const jsx = fs.readFileSync(path.resolve(__dirname, 'StockCountPage.jsx'), 'utf-8');

describe('StockCountPage — counted quantity sanitization regression (§11)', () => {
  it('1. counted quantity is no longer a raw number input', () => {
    assert.doesNotMatch(jsx, /type="number"/);
    assert.match(jsx, /className="sc-qty-input ent-input"/);
  });

  it('2. counted quantity sanitizes typing and paste, capped at 12 chars', () => {
    assert.match(jsx, /sanitizeQuantityInput\(e\.target\.value, \{ allowDecimal: true \}\)/);
    assert.match(jsx, /onPaste=/);
    assert.match(jsx, /sanitizeQuantityInput\(e\.clipboardData\?\.getData\('text'\) \?\? '', \{ allowDecimal: true \}\)/);
    assert.match(jsx, /maxLength=\{QUANTITY_FRACTIONAL_MAX_LENGTH\}/);
  });

  it('3. create-session Nombre is 80 and Notas is 300 (backend ceilings)', () => {
    assert.match(jsx, /id="sc-create-name"[\s\S]*?maxLength=\{80\}/);
    assert.match(jsx, /id="sc-create-notes"[\s\S]*?maxLength=\{300\}/);
  });

  it('4. session search box is capped at 120', () => {
    assert.match(jsx, /maxLength=\{120\}[\s\S]*?value=\{sessionSearch\}/);
  });
});
