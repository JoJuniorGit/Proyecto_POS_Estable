import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { sanitizeIntegerInput } from '../../utils/inputSanitizers.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const pagination = fs.readFileSync(path.resolve(__dirname, 'Pagination.jsx'), 'utf-8');
const enterprise = fs.readFileSync(path.resolve(__dirname, 'enterprise', 'EnterprisePagination.jsx'), 'utf-8');

describe('Pagination / EnterprisePagination — go-to-page sanitization regression (§12)', () => {
  it('1. go-to inputs are text + numeric inputMode + maxLength 6 (no raw number input)', () => {
    for (const source of [pagination, enterprise]) {
      assert.doesNotMatch(source, /type="number"/);
      assert.match(source, /type="text"/);
      assert.match(source, /inputMode="numeric"/);
      assert.match(source, /maxLength=\{6\}/);
    }
  });

  it('2. go-to inputs sanitize typing and paste through sanitizeIntegerInput', () => {
    assert.match(pagination, /sanitizeIntegerInput\(e\.target\.value, \{ maxLength: 6 \}\)/);
    assert.match(pagination, /sanitizeIntegerInput\(e\.clipboardData\?\.getData\('text'\) \?\? '', \{ maxLength: 6 \}\)/);
    assert.match(enterprise, /sanitizeIntegerInput\(event\.target\.value, \{ maxLength: 6 \}\)/);
    assert.match(enterprise, /sanitizeIntegerInput\(event\.clipboardData\?\.getData\('text'\) \?\? '', \{ maxLength: 6 \}\)/);
  });

  it('3. letters/e/+/- never survive the go-to sanitizer', () => {
    assert.equal(sanitizeIntegerInput('abc12e5', { maxLength: 6 }), '125');
    assert.equal(sanitizeIntegerInput('-3', { maxLength: 6 }), '3');
    assert.equal(sanitizeIntegerInput('1234567', { maxLength: 6 }), '123456');
  });
});
