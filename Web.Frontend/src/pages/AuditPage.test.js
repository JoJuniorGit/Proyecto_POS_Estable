import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  AUDIT_GROUP_DEFS,
  closureLabel,
  closureSummary,
  formatAuditBusinessDay,
  formatAuditDateTime,
  normalizeAuditGroups,
  auditPaymentDisplay,
} from './AuditPage.jsx';
import { canAccessView } from '../navigation/roleViews.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'AuditPage.jsx'), 'utf-8');

describe('AuditPage — Auditoría de ventas por medio de pago', () => {
  it('normaliza siempre tres listas en orden aunque el backend omita grupos', () => {
    const groups = normalizeAuditGroups([
      {
        key: 'transferencia-pago-movil',
        label: 'Transferencia / Pago Móvil',
        totalAmountUsd: 4,
        totalAmountBsS: 160,
        items: [{ saleId: 3, amountUsd: 4, amountBsS: 160 }],
      },
    ]);

    assert.deepStrictEqual(
      groups.map((group) => group.key),
      ['punto', 'biopago', 'transferencia-pago-movil'],
    );
    assert.deepStrictEqual(groups.map((group) => group.label), [
      'Punto',
      'Biopago',
      'Transferencia / Pago Móvil',
    ]);
    assert.strictEqual(groups[0].count, 0);
    assert.deepStrictEqual(groups[0].items, []);
    assert.strictEqual(groups[2].count, 1);
    assert.strictEqual(groups[2].totalAmountUsd, 4);
    assert.strictEqual(groups[2].totalAmountBsS, 160);
    assert.strictEqual(AUDIT_GROUP_DEFS.length, 3);
  });

  it('calcula totales desde los items cuando el grupo no los trae', () => {
    const groups = normalizeAuditGroups([
      {
        key: 'punto',
        items: [
          { saleId: 1, amountUsd: 10, amountBsS: 400 },
          { saleId: 2, amountUsd: 3, amountBsS: 120 },
        ],
      },
    ]);

    assert.strictEqual(groups[0].count, 2);
    assert.strictEqual(groups[0].totalAmountUsd, 13);
    assert.strictEqual(groups[0].totalAmountBsS, 520);
  });

  it('formatea día de negocio, fecha/hora de Venezuela y etiquetas de caja', () => {
    assert.strictEqual(formatAuditBusinessDay('2026-12-21'), '21/12/2026');
    assert.strictEqual(formatAuditBusinessDay(''), '—');
    assert.strictEqual(formatAuditDateTime('2026-12-21T12:01:00Z'), '21/12/2026 08:01');

    const closure = {
      id: 12,
      businessDay: '2026-12-21',
      closedAtUtc: '2026-12-21T22:00:00Z',
      cashierName: 'Luis Gómez',
    };
    assert.strictEqual(
      closureLabel(closure),
      'Caja 21/12/2026 · Cerrada 21/12/2026 18:00 · Luis Gómez',
    );
    assert.strictEqual(
      closureSummary(closure),
      'Caja del 21/12/2026 · Cerrada 21/12/2026 18:00 · Luis Gómez',
    );
    assert.strictEqual(auditPaymentDisplay({ saleId: 7, invoiceNumber: 1001 }), 'Factura N° 1001');
    assert.strictEqual(auditPaymentDisplay({ saleId: 7, invoiceNumber: null }), 'Venta #7');
  });

  it('restringe Auditoría a Admin y Manager', () => {
    assert.strictEqual(canAccessView('Admin', 'audit'), true);
    assert.strictEqual(canAccessView('Manager', 'audit'), true);
    assert.strictEqual(canAccessView('Cashier', 'audit'), false);
    assert.strictEqual(canAccessView('Driver', 'audit'), false);
  });

  it('renderiza tres listas con scroll y sin paginación', () => {
    assert.doesNotMatch(source, /EnterprisePagination/);
    assert.doesNotMatch(source, /currentPage|pageSize|handlePageChange/);
    assert.match(source, /getSalesAudit\(/);
    assert.match(source, /audit-groups/);
    assert.match(source, /audit-group-list/);
    assert.match(source, /audit-closure-select/);
    assert.match(source, /Punto, Biopago y Transferencia \/ Pago Móvil/);
    assert.match(source, /Sin pagos en esta caja\./);
  });
});
