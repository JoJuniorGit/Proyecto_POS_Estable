// Model A (S3): AuthContext whitelist must preserve the per-user close flags and
// default both to Admin-only when the server payload omits them.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { normalizeUserProfile } from './AuthContext.jsx';

describe('AuthContext normalizeUserProfile — close permission flags [Model A S3]', () => {
  it('preserves canCloseCashDrawer/canCloseDailySales from the server profile', () => {
    assert.deepStrictEqual(
      normalizeUserProfile({
        id: 7, name: 'Ana', cedula: 'V-1', role: 'Cashier',
        canCloseCashDrawer: true, canCloseDailySales: false,
        token: 'must-not-survive', isAdmin: true,
      }),
      {
        id: 7, name: 'Ana', cedula: 'V-1', role: 'Cashier',
        canCloseCashDrawer: true, canCloseDailySales: false,
      }
    );
  });

  it('defaults both flags to true only for Admin when absent', () => {
    assert.strictEqual(normalizeUserProfile({ id: 1, role: 'Admin' }).canCloseCashDrawer, true);
    assert.strictEqual(normalizeUserProfile({ id: 1, role: 'Admin' }).canCloseDailySales, true);
    assert.strictEqual(normalizeUserProfile({ id: 1, role: 3 }).canCloseCashDrawer, true);
    assert.strictEqual(normalizeUserProfile({ id: 2, role: 'Manager' }).canCloseCashDrawer, false);
    assert.strictEqual(normalizeUserProfile({ id: 2, role: 'Manager' }).canCloseDailySales, false);
    assert.strictEqual(normalizeUserProfile({ id: 3, role: 'Cashier' }).canCloseCashDrawer, false);
    assert.strictEqual(normalizeUserProfile({ id: 4, role: 'Driver', canCloseCashDrawer: null }).canCloseDailySales, false);
  });

  it('returns null for non-object profiles', () => {
    assert.strictEqual(normalizeUserProfile(null), null);
    assert.strictEqual(normalizeUserProfile('Admin'), null);
  });
});
