import assert from 'node:assert/strict';
import { test } from 'node:test';
import { AuthService, canManageCatalog, canSell, canViewCredit, type SecureStorage } from './session';
import { deterministicRandom, fixedClock } from '../test/fixtures';

function memoryStorage(): SecureStorage & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return {
    data,
    getItem: async (key) => data.get(key) ?? null,
    setItem: async (key, value) => {
      data.set(key, value);
    },
    deleteItem: async (key) => {
      data.delete(key);
    },
  };
}

async function pairedService(clock = fixedClock('2026-12-09T12:00:00Z')) {
  const storage = memoryStorage();
  const auth = new AuthService(storage, deterministicRandom(5), clock.now, 1000);
  await auth.savePairing({
    hubUrl: 'https://hub.example.com/',
    deviceId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2a001',
    token: 'jwt-token',
    cedula: 'V-12345678',
    user: { id: 7, cedula: 'V-12345678', name: 'Ana', role: 3, isActive: true },
  });
  await auth.setPin('1234');
  return { storage, auth, clock };
}

test('pairing + PIN unlocks offline and keeps the frozen role', async () => {
  const { auth } = await pairedService();
  const snapshot = await auth.load();
  assert.equal(snapshot.paired, true);
  assert.equal(snapshot.hasPin, true);
  assert.equal(snapshot.windowExpired, false);
  assert.equal(canManageCatalog(snapshot.user), true);
  assert.equal(canSell(snapshot.user), true);

  const result = await auth.unlock('1234');
  assert.equal(result.ok, true);
});

test('wrong PIN locks after five failures and unlocks after the window', async () => {
  const { auth, clock } = await pairedService();
  for (let attempt = 1; attempt <= 5; attempt += 1) {
    const result = await auth.unlock('9999');
    assert.equal(result.ok, false);
    if (attempt < 5) assert.equal(result.reason, 'wrong-pin');
  }
  const locked = await auth.load();
  assert.equal(locked.locked, true);
  assert.equal(locked.failedAttempts, 5);

  const blocked = await auth.unlock('1234');
  assert.equal(blocked.ok, false);
  assert.equal(blocked.reason, 'locked');

  clock.set('2026-12-09T12:06:00Z');
  const unlocked = await auth.unlock('1234');
  assert.equal(unlocked.ok, true);
  assert.equal((await auth.load()).failedAttempts, 0);
});

test('offline window expires and requires an online login', async () => {
  const clock = fixedClock('2026-12-09T12:00:00Z');
  const { auth } = await pairedService(clock);
  clock.set('2026-12-12T13:00:00Z'); // 73 h later
  const result = await auth.unlock('1234');
  assert.equal(result.ok, false);
  assert.equal(result.reason, 'window-expired');

  await auth.updateOnlineLogin({
    token: 'new-token',
    cedula: 'V-12345678',
    user: { id: 7, cedula: 'V-12345678', name: 'Ana', role: 2, isActive: true },
  });
  const refreshed = await auth.load();
  assert.equal(refreshed.windowExpired, false);
  assert.equal(refreshed.user?.role, 2);
  assert.equal((await auth.unlock('1234')).ok, true);
});

test('window is configurable and revocation is sticky', async () => {
  const clock = fixedClock('2026-12-09T12:00:00Z');
  const { auth } = await pairedService(clock);
  await auth.setWindowHours(1);
  clock.set('2026-12-09T13:30:00Z');
  assert.equal((await auth.unlock('1234')).ok, false);

  await auth.markRevoked();
  const revoked = await auth.load();
  assert.equal(revoked.revoked, true);
});

test('cashier cannot manage catalog but can sell', async () => {
  const storage = memoryStorage();
  const auth = new AuthService(storage, deterministicRandom(6), () => new Date('2026-12-09T12:00:00Z'), 1000);
  await auth.savePairing({
    hubUrl: 'https://hub.example.com',
    deviceId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2a002',
    token: 'jwt',
    cedula: 'V-1',
    user: { id: 8, cedula: 'V-1', name: 'Luis', role: 1, isActive: true },
  });
  const snapshot = await auth.load();
  assert.equal(canManageCatalog(snapshot.user), false);
  assert.equal(canSell(snapshot.user), true);
});

test('Cuentas por Cobrar visible para Admin, Gerente y Cajero; Driver bloqueado', async () => {
  const roles = [3, 2, 1].map((role) => ({ id: 1, cedula: 'V-1', name: 'U', role, isActive: true }));
  for (const user of roles) assert.equal(canViewCredit(user), true);
  assert.equal(canViewCredit({ id: 2, cedula: 'V-2', name: 'Driver', role: 4, isActive: true }), false);
  assert.equal(canViewCredit(null), false);
});

