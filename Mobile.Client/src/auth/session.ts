import type { UserDto } from '../api/types';
import type { RandomBytes } from '../domain/uuid';
import { uuidV7 } from '../domain/uuid';
import { hashPin, PIN_ITERATIONS, validPin, verifyPin } from './pin';

export interface SecureStorage {
  getItem(key: string): Promise<string | null>;
  setItem(key: string, value: string): Promise<void>;
  deleteItem(key: string): Promise<void>;
}

export interface StoredUser {
  id: number;
  cedula: string;
  name: string;
  role: number;
  isActive: boolean;
}

export interface AuthSnapshot {
  paired: boolean;
  hubUrl: string | null;
  deviceId: string | null;
  token: string | null;
  user: StoredUser | null;
  cedula: string | null;
  hasPin: boolean;
  lastOnlineLoginAtUtc: string | null;
  windowHours: number;
  windowExpired: boolean;
  failedAttempts: number;
  lockedUntilUtc: string | null;
  locked: boolean;
  revoked: boolean;
}

export type UnlockResult =
  | { ok: true; snapshot: AuthSnapshot }
  | { ok: false; reason: 'no-pin' | 'wrong-pin' | 'locked' | 'window-expired'; snapshot: AuthSnapshot };

export const OFFLINE_AUTH_WINDOW_HOURS = 72;
const MAX_FAILED_BEFORE_LOCK = 5;

const KEYS = {
  hubUrl: 'cc.hubUrl',
  deviceId: 'cc.deviceId',
  token: 'cc.token',
  user: 'cc.user',
  cedula: 'cc.cedula',
  pinHash: 'cc.pinHash',
  pinSalt: 'cc.pinSalt',
  pinAt: 'cc.pinAt',
  lastOnlineLogin: 'cc.lastOnlineLoginAt',
  windowHours: 'cc.windowHours',
  failedAttempts: 'cc.failedAttempts',
  lockedUntil: 'cc.lockedUntil',
  revoked: 'cc.revoked',
} as const;

export class AuthService {
  constructor(
    private readonly storage: SecureStorage,
    private readonly random: RandomBytes,
    private readonly clock: () => Date = () => new Date(),
    private readonly pinIterations = PIN_ITERATIONS,
  ) {}

  async load(): Promise<AuthSnapshot> {
    const [
      hubUrl,
      deviceId,
      token,
      userJson,
      cedula,
      pinHash,
      lastOnlineLogin,
      windowHours,
      failedAttempts,
      lockedUntil,
      revoked,
    ] = await Promise.all([
      this.storage.getItem(KEYS.hubUrl),
      this.storage.getItem(KEYS.deviceId),
      this.storage.getItem(KEYS.token),
      this.storage.getItem(KEYS.user),
      this.storage.getItem(KEYS.cedula),
      this.storage.getItem(KEYS.pinHash),
      this.storage.getItem(KEYS.lastOnlineLogin),
      this.storage.getItem(KEYS.windowHours),
      this.storage.getItem(KEYS.failedAttempts),
      this.storage.getItem(KEYS.lockedUntil),
      this.storage.getItem(KEYS.revoked),
    ]);

    return this.buildSnapshot({
      hubUrl,
      deviceId,
      token,
      userJson,
      cedula,
      pinHash,
      lastOnlineLogin,
      windowHours,
      failedAttempts,
      lockedUntil,
      revoked,
    });
  }

  async savePairing(input: {
    hubUrl: string;
    deviceId: string;
    token: string;
    user: UserDto;
    cedula: string;
  }): Promise<AuthSnapshot> {
    const now = this.clock().toISOString();
    await this.storage.setItem(KEYS.hubUrl, input.hubUrl.replace(/\/+$/, ''));
    await this.storage.setItem(KEYS.deviceId, input.deviceId);
    await this.storage.setItem(KEYS.token, input.token);
    await this.storage.setItem(KEYS.user, JSON.stringify(toStoredUser(input.user)));
    await this.storage.setItem(KEYS.cedula, input.cedula);
    await this.storage.setItem(KEYS.lastOnlineLogin, now);
    await this.storage.setItem(KEYS.failedAttempts, '0');
    await this.storage.deleteItem(KEYS.lockedUntil);
    await this.storage.deleteItem(KEYS.revoked);
    // A new pairing invalidates the previous PIN: the old device/user binding is gone.
    await this.storage.deleteItem(KEYS.pinHash);
    await this.storage.deleteItem(KEYS.pinSalt);
    await this.storage.deleteItem(KEYS.pinAt);
    return this.load();
  }

  async updateOnlineLogin(input: { token: string; user: UserDto; cedula: string }): Promise<AuthSnapshot> {
    await this.storage.setItem(KEYS.token, input.token);
    await this.storage.setItem(KEYS.user, JSON.stringify(toStoredUser(input.user)));
    await this.storage.setItem(KEYS.cedula, input.cedula);
    await this.storage.setItem(KEYS.lastOnlineLogin, this.clock().toISOString());
    await this.storage.setItem(KEYS.failedAttempts, '0');
    await this.storage.deleteItem(KEYS.lockedUntil);
    await this.storage.deleteItem(KEYS.revoked);
    return this.load();
  }

  async setPin(pin: string): Promise<void> {
    if (!validPin(pin)) throw new Error('El PIN debe tener entre 4 y 6 dígitos.');
    const salt = uuidV7(this.random, this.clock().getTime()).replace(/-/g, '');
    const hash = await hashPin(pin, salt, this.pinIterations);
    await this.storage.setItem(KEYS.pinSalt, salt);
    await this.storage.setItem(KEYS.pinHash, hash);
    await this.storage.setItem(KEYS.pinAt, this.clock().toISOString());
  }

  async unlock(pin: string): Promise<UnlockResult> {
    let snapshot = await this.load();
    const lockedUntil = snapshot.lockedUntilUtc ? Date.parse(snapshot.lockedUntilUtc) : 0;
    if (lockedUntil > this.clock().getTime()) return { ok: false, reason: 'locked', snapshot };
    if (!snapshot.hasPin) return { ok: false, reason: 'no-pin', snapshot };
    if (snapshot.windowExpired) return { ok: false, reason: 'window-expired', snapshot };

    const salt = await this.storage.getItem(KEYS.pinSalt);
    const hash = await this.storage.getItem(KEYS.pinHash);
    if (!salt || !hash) return { ok: false, reason: 'no-pin', snapshot };

    const matches = await verifyPin(pin, salt, hash, this.pinIterations);
    if (!matches) {
      const failures = snapshot.failedAttempts + 1;
      const lockMinutes = lockMinutesForFailures(failures);
      if (lockMinutes > 0) {
        await this.storage.setItem(
          KEYS.lockedUntil,
          new Date(this.clock().getTime() + lockMinutes * 60_000).toISOString(),
        );
      }
      await this.storage.setItem(KEYS.failedAttempts, String(failures));
      snapshot = await this.load();
      return { ok: false, reason: 'wrong-pin', snapshot };
    }

    await this.storage.setItem(KEYS.failedAttempts, '0');
    await this.storage.deleteItem(KEYS.lockedUntil);
    return { ok: true, snapshot: await this.load() };
  }

  async setWindowHours(hours: number): Promise<void> {
    if (!Number.isFinite(hours) || hours < 1 || hours > 24 * 30) {
      throw new Error('La ventana offline debe estar entre 1 y 720 horas.');
    }
    await this.storage.setItem(KEYS.windowHours, String(Math.floor(hours)));
  }

  async markRevoked(): Promise<void> {
    await this.storage.setItem(KEYS.revoked, '1');
  }

  async clearCredentials(): Promise<void> {
    await Promise.all(Object.values(KEYS).map((key) => this.storage.deleteItem(key)));
  }

  private buildSnapshot(input: {
    hubUrl: string | null;
    deviceId: string | null;
    token: string | null;
    userJson: string | null;
    cedula: string | null;
    pinHash: string | null;
    lastOnlineLogin: string | null;
    windowHours: string | null;
    failedAttempts: string | null;
    lockedUntil: string | null;
    revoked: string | null;
  }): AuthSnapshot {
    const windowHours = Number(input.windowHours ?? OFFLINE_AUTH_WINDOW_HOURS);
    const lastOnline = input.lastOnlineLogin ? Date.parse(input.lastOnlineLogin) : NaN;
    const windowExpired = !Number.isFinite(lastOnline)
      ? true
      : this.clock().getTime() - lastOnline > windowHours * 60 * 60 * 1000;
    const lockedUntilUtc = input.lockedUntil;
    return {
      paired: Boolean(input.hubUrl && input.deviceId && input.token && input.userJson),
      hubUrl: input.hubUrl,
      deviceId: input.deviceId,
      token: input.token,
      user: parseUser(input.userJson),
      cedula: input.cedula,
      hasPin: Boolean(input.pinHash),
      lastOnlineLoginAtUtc: input.lastOnlineLogin,
      windowHours: Number.isFinite(windowHours) ? windowHours : OFFLINE_AUTH_WINDOW_HOURS,
      windowExpired,
      failedAttempts: Number(input.failedAttempts ?? 0),
      lockedUntilUtc,
      locked: lockedUntilUtc ? Date.parse(lockedUntilUtc) > this.clock().getTime() : false,
      revoked: input.revoked === '1',
    };
  }
}

function lockMinutesForFailures(failures: number): number {
  if (failures < MAX_FAILED_BEFORE_LOCK) return 0;
  const blocks = Math.floor(failures / MAX_FAILED_BEFORE_LOCK);
  return Math.min(5 * 2 ** (blocks - 1), 60);
}

function parseUser(json: string | null): StoredUser | null {
  if (!json) return null;
  try {
    const parsed = JSON.parse(json) as StoredUser;
    return typeof parsed?.id === 'number' ? parsed : null;
  } catch {
    return null;
  }
}

function toStoredUser(user: UserDto): StoredUser {
  return {
    id: Number(user.id),
    cedula: user.cedula ?? '',
    name: user.name ?? '',
    role: Number(user.role ?? 1),
    isActive: user.isActive ?? true,
  };
}

export function canManageCatalog(user: StoredUser | null): boolean {
  return user?.role === 3 || user?.role === 2;
}

export function canSell(user: StoredUser | null): boolean {
  return user?.role === 3 || user?.role === 2 || user?.role === 1;
}

/** 8.253: Auditoría de ventas por medio de pago (Admin/Manager). */
export function canViewAudit(user: StoredUser | null): boolean {
  return user?.role === 3 || user?.role === 2;
}

/** 8.254: Cuentas por Cobrar visible para Admin/Gerente/Cajero (Driver bloqueado). */
export function canViewCredit(user: StoredUser | null): boolean {
  return user?.role === 3 || user?.role === 2 || user?.role === 1;
}
