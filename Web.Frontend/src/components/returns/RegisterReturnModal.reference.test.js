import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { RETURN_RESOLUTION_TYPES } from '../../services/salesReturnApi.js';
import { validateRefundPayout } from './RegisterReturnModal.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'RegisterReturnModal.jsx'), 'utf-8');
const money = RETURN_RESOLUTION_TYPES.MoneyRefund;

describe('RegisterReturnModal — requiresReference single source for refund payout', () => {
  it('1. requires blank rejection with method name, short rejection and trimmed padded acceptance', () => {
    const method = { id: 9, name: 'Pago Móvil', requiresReference: true };
    assert.match(validateRefundPayout({ resolutionType: money, selectedMethod: method, referenceNumber: '   ' }), /Pago Móvil/);
    assert.match(validateRefundPayout({ resolutionType: money, selectedMethod: method, referenceNumber: '1234' }), /5 dígitos/);
    assert.equal(validateRefundPayout({ resolutionType: money, selectedMethod: method, referenceNumber: '  REF-123  ' }), null);
  });

  it('2. allows blank references on electronic methods without the flag', () => {
    assert.equal(
      validateRefundPayout({
        resolutionType: money,
        selectedMethod: { id: 9, name: 'Pago Móvil', isCash: false, requiresReference: false },
        referenceNumber: '',
      }),
      null
    );
    assert.equal(
      validateRefundPayout({ resolutionType: money, selectedMethod: { name: 'Transferencia' }, referenceNumber: '   ' }),
      null
    );
  });

  it('3. wires Boolean(requiresReference), stale reference cleanup and trimmed preview/submission', () => {
    assert.match(source, /Boolean\(selectedRefundPayoutMethod\?\.requiresReference\)/);
    assert.match(
      source,
      /setRefundPayoutMethodId\(e\.target\.value \? Number\(e\.target\.value\) : null\);\s*\n\s*setRefundReferenceNumber\(''\);\s*\n\s*setError\(null\);/
    );
    assert.match(source, /const trimmedRefundReference = normalizePaymentReference\(refundReferenceNumber\);/);
    assert.match(source, /refundReferenceNumber: normalizePaymentReference\(refundReferenceNumber\) \|\| null/);
  });
});
