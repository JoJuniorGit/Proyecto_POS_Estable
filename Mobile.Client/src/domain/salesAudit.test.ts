import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { HubApi } from '../api/client';
import { canViewAudit, type StoredUser } from '../auth/session';
import {
  AUDIT_GROUP_DEFS,
  auditClosureLabel,
  auditClosureSummary,
  auditPaymentDisplay,
  formatAuditBusinessDay,
  formatAuditDate,
  normalizeSalesAudit,
} from './salesAudit';

const __dirname = path.dirname(fileURLToPath(import.meta.url));

describe('salesAudit domain', () => {
  it('normaliza siempre tres listas en orden con totales, filas y claves', () => {
    const view = normalizeSalesAudit({
      closures: [
        { id: 12, businessDay: '2026-12-21', closedAtUtc: '2026-12-21T22:00:00Z', cashierName: 'Luis Gómez' },
        { id: 11, businessDay: '2026-12-20', closedAtUtc: '2026-12-20T22:00:00Z', cashierName: '' },
      ],
      selectedClosure: { id: 12, businessDay: '2026-12-21', closedAtUtc: '2026-12-21T22:00:00Z', cashierName: 'Luis Gómez' },
      groups: [
        {
          key: 'transferencia-pago-movil',
          label: 'Transferencia / Pago Móvil',
          totalAmountUsd: 4,
          totalAmountBsS: 160,
          items: [{
            saleId: 1003,
            invoiceNumber: null,
            paymentDateUtc: '2026-12-21T13:00:00Z',
            customerName: ' ',
            paymentMethodName: 'Transferencia / Pago Móvil',
            referenceNumber: 'T-001',
            amountUsd: 4,
            amountBsS: 160,
            isCashAdvance: true,
          }],
        },
        {
          key: 'punto',
          items: [
            { saleId: 1001, invoiceNumber: 1001, amountUsd: 10, amountBsS: 400, referenceNumber: 'P-1' },
            { saleId: 1002, invoiceNumber: 1002, amountUsd: 3, amountBsS: 120, referenceNumber: 'P-2' },
          ],
        },
      ],
    });

    assert.deepEqual(view.groups.map((group) => group.key), ['punto', 'biopago', 'transferencia-pago-movil']);
    assert.deepEqual(view.groups.map((group) => group.label), ['Punto', 'Biopago', 'Transferencia / Pago Móvil']);
    assert.equal(AUDIT_GROUP_DEFS.length, 3);
    assert.equal(view.closures.length, 2);
    assert.equal(view.closures[1].cashierName, 'Cajero Activo');
    assert.equal(view.selectedClosure?.id, 12);

    assert.equal(view.groups[0].count, 2);
    assert.equal(view.groups[0].totalAmountUsd, 13);
    assert.equal(view.groups[0].totalAmountBsS, 520);
    assert.equal(view.groups[1].count, 0);
    assert.deepEqual(view.groups[1].items, []);

    const row = view.groups[2].items[0];
    assert.equal(row.key, 'transferencia-pago-movil-1003-T-001-0');
    assert.equal(row.customerName, 'Consumidor Final');
    assert.equal(row.invoiceNumber, null);
    assert.equal(row.referenceNumber, 'T-001');
    assert.equal(row.isCashAdvance, true);
    assert.equal(row.amountBsS, 160);
  });

  it('mantiene el cierre seleccionado aunque no venga en la lista y tolera payload vacío', () => {
    const view = normalizeSalesAudit({
      closures: [],
      selectedClosure: { id: 9, businessDay: '2026-12-19', closedAtUtc: '', cashierName: 'Ana' },
      groups: null,
    });
    assert.equal(view.selectedClosure?.id, 9);
    assert.equal(view.groups.length, 3);
    assert.equal(view.groups[0].count, 0);

    const empty = normalizeSalesAudit(null);
    assert.deepEqual(empty.closures, []);
    assert.equal(empty.selectedClosure, null);
    assert.equal(empty.groups.length, 3);
  });

  it('formatea día de caja, fecha local de Venezuela y textos de pago', () => {
    assert.equal(formatAuditBusinessDay('2026-12-21'), '21/12/2026');
    assert.equal(formatAuditBusinessDay(''), '—');
    assert.equal(formatAuditDate('2026-12-21T12:01:00Z'), '21/12/2026 08:01');
    assert.equal(formatAuditDate('no-es-fecha'), '—');

    const closure = { id: 12, businessDay: '2026-12-21', closedAtUtc: '2026-12-21T22:00:00Z', cashierName: 'Luis Gómez' };
    assert.equal(auditClosureLabel(closure), 'Caja 21/12/2026 · Cerrada 21/12/2026 18:00 · Luis Gómez');
    assert.equal(auditClosureSummary(closure), 'Caja del 21/12/2026 · Cerrada 21/12/2026 18:00 · Luis Gómez');
    assert.equal(auditPaymentDisplay({ saleId: 7, invoiceNumber: 1001 }), 'Factura N° 1001');
    assert.equal(auditPaymentDisplay({ saleId: 7, invoiceNumber: null }), 'Venta #7');
  });

  it('restringe Auditoría a Admin y Manager', () => {
    const user = (role: number): StoredUser => ({ id: 1, cedula: 'V-1', name: 'Test', role, isActive: true });
    assert.equal(canViewAudit(user(3)), true);
    assert.equal(canViewAudit(user(2)), true);
    assert.equal(canViewAudit(user(1)), false);
    assert.equal(canViewAudit(user(4)), false);
    assert.equal(canViewAudit(null), false);
  });

  it('construye el GET de Auditoría con closureId opcional', async () => {
    const originalFetch = global.fetch;
    const calls: string[] = [];
    try {
      global.fetch = (async (url: string | URL | Request) => {
        calls.push(String(url));
        return {
          ok: true,
          status: 200,
          text: async () => JSON.stringify({ closures: [], selectedClosure: null, groups: [] }),
        } as Response;
      }) as typeof fetch;

      const api = new HubApi('https://hub.example.com', 'token');
      await api.getSalesAudit();
      await api.getSalesAudit(11);

      assert.match(calls[0], /\/api\/audit\/sales$/);
      assert.match(calls[1], /\/api\/audit\/sales\?closureId=11$/);
    } finally {
      global.fetch = originalFetch;
    }
  });

  it('la pantalla móvil usa scroll sin paginación y queda en el menú para Admin/Manager', () => {
    const screen = fs.readFileSync(path.resolve(__dirname, '../ui/screens/AuditScreen.tsx'), 'utf-8');
    const app = fs.readFileSync(path.resolve(__dirname, '../../App.tsx'), 'utf-8');

    assert.doesNotMatch(screen, /FlatList/);
    assert.doesNotMatch(screen, /currentPage|pageSize|pagination/i);
    assert.match(screen, /getSalesAudit\(/);
    assert.match(screen, /<Screen>/);
    assert.match(screen, /ModalSheet/);
    assert.match(screen, /auditClosureLabel/);
    assert.match(screen, /Sin pagos en esta caja\./);
    assert.match(app, /label: 'Auditoría'/);
    assert.match(app, /canViewAudit/);
    assert.match(app, /adminOnly: true/);
  });
});
