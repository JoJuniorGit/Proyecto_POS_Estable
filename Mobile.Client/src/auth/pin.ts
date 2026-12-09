import { pbkdf2Async } from '@noble/hashes/pbkdf2.js';
import { sha256 } from '@noble/hashes/sha2.js';
import { bytesToHex, hexToBytes, utf8ToBytes } from '@noble/hashes/utils.js';

export const PIN_ITERATIONS = 120_000;

export async function hashPin(pin: string, saltHex: string, iterations = PIN_ITERATIONS): Promise<string> {
  const derived = await pbkdf2Async(sha256, utf8ToBytes(pin), hexToBytes(saltHex), {
    c: iterations,
    dkLen: 32,
  });
  return bytesToHex(derived);
}

export async function verifyPin(
  pin: string,
  saltHex: string,
  expectedHex: string,
  iterations = PIN_ITERATIONS,
): Promise<boolean> {
  const actual = hexToBytes(await hashPin(pin, saltHex, iterations));
  const expected = hexToBytes(expectedHex);
  if (actual.length !== expected.length) return false;
  let diff = 0;
  for (let index = 0; index < actual.length; index += 1) diff |= actual[index] ^ expected[index];
  return diff === 0;
}

export function validPin(pin: string): boolean {
  return /^\d{4,6}$/.test(pin);
}
