import { describe, test } from 'node:test';
import assert from 'node:assert';
import {
  canForceReleaseRole,
  formatLockBadgeText,
  formatLockTooltip,
  isClaimConflictError,
  isLockedByMe,
  isLockedByOther,
} from './resourceLock.js';

describe('resourceLock helpers [Retiros y CxC]', () => {
  test('identifies foreign and own active claims accurately', () => {
    const foreignItem = {
      activeClaim: {
        isActive: true,
        isOwnedByCurrentSession: false,
        claimedByUser: 'María',
        claimedByTerminal: 'CAJA-02',
        expiresAt: new Date(Date.now() + 60000).toISOString(),
      },
    };
    assert.strictEqual(isLockedByOther(foreignItem), true);
    assert.strictEqual(isLockedByMe(foreignItem), false);
    assert.strictEqual(formatLockBadgeText(foreignItem.activeClaim), 'En gestión · María / CAJA-02');
    assert.match(formatLockTooltip(foreignItem.activeClaim), /Gestionado actualmente por María en CAJA-02/);

    const ownItem = {
      activeClaim: {
        isActive: true,
        isOwnedByCurrentSession: true,
        claimedByUser: 'Tú',
        claimedByTerminal: 'Caja Web',
      },
    };
    assert.strictEqual(isLockedByOther(ownItem), false);
    assert.strictEqual(isLockedByMe(ownItem), true);
    assert.strictEqual(formatLockBadgeText(ownItem.activeClaim), 'En gestión (tú)');
  });

  test('detects 409 ResourceLocked and ClaimLost ProblemDetails payloads', () => {
    assert.strictEqual(
      isClaimConflictError({ status: 409, body: { error: 'ResourceLocked', claimedByUser: 'Carlos' } }),
      true
    );
    assert.strictEqual(
      isClaimConflictError({ status: 409, body: { error: 'ClaimLost', isLostClaim: true } }),
      true
    );
    assert.strictEqual(
      isClaimConflictError({ status: 409, body: { error: 'ConcurrencyConflict' } }),
      false
    );
    assert.strictEqual(isClaimConflictError({ status: 400, body: { isLostClaim: true } }), false);
  });

  test('authorizes Admin and Manager for force-release while rejecting Cashier and Driver', () => {
    assert.strictEqual(canForceReleaseRole('Admin'), true);
    assert.strictEqual(canForceReleaseRole('Manager'), true);
    assert.strictEqual(canForceReleaseRole('Cashier'), false);
    assert.strictEqual(canForceReleaseRole('Driver'), false);
  });
});
