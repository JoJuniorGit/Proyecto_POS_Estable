import { sha256 } from '@noble/hashes/sha2.js';
import { bytesToHex, utf8ToBytes } from '@noble/hashes/utils.js';
import { isLosslessNumber, parse } from 'lossless-json';

/**
 * Mirrors Core.Common.SyncSnapshotChecksum. It re-parses the raw response text with lossless-json
 * because JavaScript numbers lose the decimal scale (10.00 -> 10) and the .NET checksum is built
 * from decimal.ToString(), which preserves it.
 */
export function snapshotChecksumFromText(text: string): string {
  const root = asObject(parse(text));
  if (!root) throw new Error('El snapshot no es un objeto JSON.');
  return snapshotChecksumFromRaw(asArray(root.products), asArray(root.categories));
}

export function rawSnapshotArrays(text: string): { products: unknown[]; categories: unknown[] } {
  const root = asObject(parse(text));
  if (!root) throw new Error('El snapshot no es un objeto JSON.');
  return { products: asArray(root.products), categories: asArray(root.categories) };
}

export function snapshotChecksumFromRaw(rawProducts: unknown[], rawCategories: unknown[]): string {
  const products = rawProducts.map(asObject).filter(isObject);
  const categories = rawCategories.map(asObject).filter(isObject);

  products.sort((a, b) => compareText(rawText(a.syncId).toLowerCase(), rawText(b.syncId).toLowerCase()));
  categories.sort((a, b) => compareText(rawText(a.syncId).toLowerCase(), rawText(b.syncId).toLowerCase()));

  const lines: string[] = [];
  for (const product of products) {
    const active = asObject(product.activePriceVersion);
    lines.push(
      [
        'p',
        rawText(product.syncId).toLowerCase(),
        rawText(product.sku),
        rawText(product.priceRetailUsd),
        rawText(product.priceWholesaleUsd),
        active ? rawText(active.syncId).toLowerCase() : '-',
        active ? rawText(active.versionNumber) : '-',
      ].join('|'),
    );
  }

  for (const category of categories) {
    lines.push(
      [
        'c',
        rawText(category.syncId).toLowerCase(),
        rawText(category.normalizedName),
        category.parentCategorySyncId === null || category.parentCategorySyncId === undefined
          ? '-'
          : rawText(category.parentCategorySyncId).toLowerCase(),
      ].join('|'),
    );
  }

  return bytesToHex(sha256(utf8ToBytes(lines.join('\n')))).toLowerCase();
}

function asObject(value: unknown): Record<string, unknown> | null {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

function isObject(value: Record<string, unknown> | null): value is Record<string, unknown> {
  return value !== null;
}

function asArray(value: unknown): unknown[] {
  return Array.isArray(value) ? value : [];
}

/** Raw JSON number text, preserving the exact scale the hub serialized. */
function rawText(value: unknown): string {
  if (isLosslessNumber(value)) return value.toString();
  if (typeof value === 'string') return value;
  if (typeof value === 'number' || typeof value === 'bigint') return String(value);
  return '';
}

function compareText(a: string, b: string): number {
  return a < b ? -1 : a > b ? 1 : 0;
}
