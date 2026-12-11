// S8 (Bloque 3 — 06 cuentas por cobrar / anticipos): contrato de presentación de Lotes y Estado,
// plural del paginador, ausencia del `Actualizar` duplicado y vista monetaria Single/Dual.
// Complementa la cobertura de helpers que ya vive en CreditReceivablesPage.mount.test.js.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import EnterprisePagination from '../ui/enterprise/EnterprisePagination';
import {
  formatActiveLotCount,
  resolveActiveLotCount,
  resolveAdvanceCurrencyView,
  resolveAdvanceStatus,
} from './CreditReceivablesAdvancesSection';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const read = (relativePath) => fs.readFileSync(path.resolve(__dirname, relativePath), 'utf-8');
const sectionSource = read('./CreditReceivablesAdvancesSection.jsx');
const pageSource = read('../../pages/CreditReceivablesPage.jsx');
const fixtureSource = read('../../dev/modalGalleryMocks.js');

// Item tal como lo devuelve el fixture dev (modalGalleryMocks.js → /api/customer-credit).
const FIXTURE_ITEM = {
  customerId: 1,
  customerName: 'María Rodríguez',
  cedulaOrRif: 'V-12.345.678',
  phone: '0414-1234567',
  balanceLocal: 1250,
  balanceUsd: 25,
  activeLotCount: 1,
  statusLabel: 'Con saldo',
  hasExpiringSoon: false,
  nextExpirationAtUtc: null,
};

const renderPagination = (totalCount) => renderToString(
  <EnterprisePagination
    currentPage={1}
    totalPages={1}
    totalCount={totalCount}
    pageSize={25}
    itemLabel="registros"
    itemLabelSingular="registro"
  />
);

describe('Bloque 3 — 06 anticipos: Lotes activos nunca vacíos', () => {
  it('resolveActiveLotCount respeta la prioridad del DTO y tolera nulos', () => {
    assert.strictEqual(
      resolveActiveLotCount({ activeLotsCount: 2, activeLots: [{}, {}, {}], lotCount: 4, activeLotCount: 5 }),
      2,
    );
    assert.strictEqual(resolveActiveLotCount({ activeLots: [{}, {}, {}], lotCount: 4, activeLotCount: 5 }), 3);
    assert.strictEqual(resolveActiveLotCount({ lotCount: 4, activeLotCount: 5 }), 4);
    assert.strictEqual(resolveActiveLotCount({ activeLotCount: 1 }), 1);
    assert.strictEqual(resolveActiveLotCount({ activeLotsCount: 0, activeLotCount: 1 }), 0);
    assert.strictEqual(resolveActiveLotCount({ activeLotsCount: null, activeLots: null, lotCount: null, activeLotCount: null }), 0);
    assert.strictEqual(resolveActiveLotCount({}), 0);
    assert.strictEqual(resolveActiveLotCount(null), 0);
  });

  it('formatActiveLotCount pluraliza y usa — solo para 0 o nulo', () => {
    assert.strictEqual(formatActiveLotCount(1), '1 lote');
    assert.strictEqual(formatActiveLotCount(2), '2 lotes');
    assert.strictEqual(formatActiveLotCount(0), '—');
    assert.strictEqual(formatActiveLotCount(null), '—');
  });
});

describe('Bloque 3 — 06 anticipos: pill de Estado', () => {
  it('resuelve Activo emerald, Por vencer amber y Sin saldo slate', () => {
    assert.deepStrictEqual(
      resolveAdvanceStatus({ balanceLocal: 1250, balanceUsd: 25 }),
      { label: 'Activo', tone: 'emerald' },
    );
    assert.deepStrictEqual(
      resolveAdvanceStatus({ hasExpiringSoon: true }),
      { label: 'Por vencer', tone: 'amber' },
    );
    assert.deepStrictEqual(
      resolveAdvanceStatus({ hasActiveBalance: false, balanceLocal: 0, balanceUsd: 0 }),
      { label: 'Sin saldo', tone: 'slate' },
    );
    assert.deepStrictEqual(
      resolveAdvanceStatus({ hasActiveBalance: true, hasExpiringSoon: false, balanceLocal: 0, balanceUsd: 0 }),
      { label: 'Activo', tone: 'emerald' },
      'hasActiveBalance explícito manda sobre los aliases',
    );
  });

  it('el item del fixture renderiza Lotes/Estado sin celdas vacías', () => {
    assert.match(fixtureSource, /activeLotCount:\s*1/, 'el fixture dev debe exponer activeLotCount');
    assert.match(fixtureSource, /statusLabel:\s*'Con saldo'/, 'el fixture dev debe exponer statusLabel');

    assert.strictEqual(formatActiveLotCount(resolveActiveLotCount(FIXTURE_ITEM)), '1 lote');
    assert.strictEqual(resolveAdvanceStatus(FIXTURE_ITEM).label, 'Activo');

    assert.ok(
      sectionSource.includes('formatActiveLotCount(activeLotCount)'),
      'la sección debe pintar el conteo resuelto, no item.activeLotCount crudo',
    );
    assert.ok(
      sectionSource.includes('statusPill.label'),
      'la sección debe pintar el label resuelto del pill',
    );
  });
});

describe('Bloque 3 — 06 anticipos: pie y acciones', () => {
  it('el paginador usa singular "1 registro" y plural "{n} registros"', () => {
    assert.match(renderPagination(1), /Mostrando 1-1 de 1 registro/);
    assert.match(renderPagination(2), /Mostrando 1-2 de 2 registros/);
  });

  it('la barra no duplica Actualizar; el Topbar conserva el único CTA', () => {
    assert.ok(!sectionSource.includes('>Actualizar</button>'));
    assert.ok(!sectionSource.includes('onClick={loadAdvances}'));
    assert.match(pageSource, /useTopbarConfig/);
    assert.match(pageSource, /Actualizar\s*<\/button>/);
  });
});

describe('Bloque 3 — 06 anticipos: vista monetaria Single/Dual', () => {
  it('oculta la columna USD y el filtro de monedas en Single no-USD', () => {
    const localView = resolveAdvanceCurrencyView({ mode: 'Single', primaryCurrencyCode: 'VES' });
    assert.strictEqual(localView.showUsdColumn, false);
    assert.strictEqual(localView.showCurrencyFilter, false);
    assert.strictEqual(localView.showLocalColumn, true);
  });

  it('en Single USD muestra solo USD; en Dual muestra ambas columnas', () => {
    const usdView = resolveAdvanceCurrencyView({ mode: 'Single', primaryCurrencyCode: 'USD' });
    assert.strictEqual(usdView.showUsdColumn, true);
    assert.strictEqual(usdView.showLocalColumn, false);
    assert.strictEqual(usdView.showCurrencyFilter, false);

    const dualView = resolveAdvanceCurrencyView({
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      secondaryCurrencyCode: 'VES',
    });
    assert.strictEqual(dualView.showUsdColumn, true);
    assert.strictEqual(dualView.showLocalColumn, true);
    assert.strictEqual(dualView.showCurrencyFilter, true);
  });
});
