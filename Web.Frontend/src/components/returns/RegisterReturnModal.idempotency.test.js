import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'RegisterReturnModal.jsx'), 'utf-8');

describe('RegisterReturnModal — authorization bridge and attempt key (13A / S12)', () => {
  it('1. wires startWait from AuthorizationProvider instead of the removed requestAuthorizationAndWait', () => {
    assert.match(source, /const startWait = authCtx\?\.startWait;/);
    assert.match(source, /startWait,/);
    assert.doesNotMatch(source, /requestAuthorizationAndWait/);
  });

  it('2. freezes the key before the first attempt and reuses it on the authorized retry', () => {
    assert.match(source, /createIdempotentAttemptHolder\(\)/);
    assert.match(source, /attemptHolderRef\.current\.getKey\(attemptSignature\)/);
    assert.match(source, /requestOptions: \{[\s\S]{0,120}idempotencyKey,/);
    assert.match(source, /startWait,/);
  });

  it('3. clears the key only after 2xx or explicit modal close/discard', () => {
    assert.match(source, /attemptHolderRef\.current\.reset\(\);\s*\n\s*onCompleted\?\.\(outcome\.result\)/);
    assert.match(source, /const handleClose = \(\) => \{\s*attemptHolderRef\.current\.reset\(\);/);
    assert.match(source, /if \(!isOpen\) \{\s*attemptHolderRef\.current\.reset\(\);/);
  });

  it('4. blocks synchronous double clicks and reconciles uncertain outcomes', () => {
    assert.match(source, /const submitLockRef = useRef\(false\)/);
    assert.match(source, /if \(submitLockRef\.current\) return;\s*submitLockRef\.current = true;/);
    assert.match(source, /isUncertainRequestError\(outcome\.error\)/);
    assert.match(source, /getReturnsForSale\(saleData\.saleId\)/);
    assert.match(source, /findReturnConfirmedAfterAttempt\(returns, attemptStartedAt\)/);
  });
});
