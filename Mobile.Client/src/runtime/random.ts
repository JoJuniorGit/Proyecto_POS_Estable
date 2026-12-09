import * as Crypto from 'expo-crypto';
import type { RandomBytes } from '../domain/uuid';

/** CSPRNG from the OS; UUIDv7/salt/movement ids all come from here. */
export const expoRandomBytes: RandomBytes = (length) => Crypto.getRandomBytes(length);
