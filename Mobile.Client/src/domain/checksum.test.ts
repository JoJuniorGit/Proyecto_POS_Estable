import assert from 'node:assert/strict';
import { test } from 'node:test';
import { rawSnapshotArrays, snapshotChecksumFromRaw, snapshotChecksumFromText } from './checksum';

// Expected value generated with Core.Common.SyncSnapshotChecksum.Compute on 2026-12-09
// (products/categories of src/test/fixtures.ts, C# decimals with scale 2).
const EXPECTED = '90b0abf8f349df73a7287f9b187c01b48a04436b1c518eb28a85119c66522f06';

const JSON_FIXTURE = `{
  "products": [
    {
      "syncId": "01932d8e-7a10-7cc4-9d2f-1c1a44f2b002",
      "sku": "B-002",
      "priceRetailUsd": 2.50,
      "priceWholesaleUsd": 2.50,
      "priceBsS": 91.25,
      "activePriceVersion": {
        "syncId": "01932d8e-7a10-7cc4-9d2f-1c1a44f2b102",
        "versionNumber": 2,
        "priceRetailUsd": 2.50,
        "priceWholesaleUsd": 2.50
      }
    },
    {
      "syncId": "01932d8e-7a10-7cc4-9d2f-1c1a44f2b001",
      "sku": "A-001",
      "priceRetailUsd": 10.00,
      "priceWholesaleUsd": 8.50,
      "priceBsS": 365.00,
      "activePriceVersion": {
        "syncId": "01932d8e-7a10-7cc4-9d2f-1c1a44f2b101",
        "versionNumber": 1,
        "priceRetailUsd": 10.00,
        "priceWholesaleUsd": 8.50
      }
    },
    {
      "syncId": "00000000-0000-7000-8000-000000000003",
      "sku": "C-003",
      "priceRetailUsd": 0.00,
      "priceWholesaleUsd": 0.00,
      "priceBsS": 0.00,
      "activePriceVersion": null
    }
  ],
  "categories": [
    {
      "syncId": "01932d8e-7a10-7cc4-9d2f-1c1a44f2c002",
      "name": "Jugos",
      "normalizedName": "JUGOS",
      "parentCategorySyncId": "01932d8e-7a10-7cc4-9d2f-1c1a44f2c001"
    },
    {
      "syncId": "01932d8e-7a10-7cc4-9d2f-1c1a44f2c001",
      "name": "Bebidas",
      "normalizedName": "BEBIDAS",
      "parentCategorySyncId": null
    }
  ]
}`;

test('snapshot checksum matches .NET SyncSnapshotChecksum (sort by Guid, decimal scale)', () => {
  assert.equal(snapshotChecksumFromText(JSON_FIXTURE), EXPECTED);
});

test('raw decimal scale is part of the checksum', () => {
  const withScale =
    '{"products":[{"syncId":"01932d8e-7a10-7cc4-9d2f-1c1a44f2b001","sku":"A","priceRetailUsd":10.00,"priceWholesaleUsd":10.00,"activePriceVersion":null}],"categories":[]}';
  const withoutScale = withScale.replace('10.00', '10');
  assert.notEqual(snapshotChecksumFromText(withScale), snapshotChecksumFromText(withoutScale));
});

test('rawSnapshotArrays exposes page arrays', () => {
  const page = rawSnapshotArrays('{"products":[{"syncId":"a"}],"categories":[]}');
  assert.equal(page.products.length, 1);
  assert.equal(page.categories.length, 0);
  const checksum = snapshotChecksumFromRaw(
    [{ syncId: '01932d8e-7a10-7cc4-9d2f-1c1a44f2b001', sku: 'A', priceRetailUsd: 1, priceWholesaleUsd: 1, activePriceVersion: null }],
    [],
  );
  assert.match(checksum, /^[0-9a-f]{64}$/);
});
