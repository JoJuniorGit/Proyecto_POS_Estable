import type {
  SalesAuditClosureDto,
  SalesAuditGroupDto,
  SalesAuditPaymentRowDto,
  SalesAuditResponseDto,
} from '../api/types';

export const AUDIT_GROUP_DEFS = [
  { key: 'punto', label: 'Punto' },
  { key: 'biopago', label: 'Biopago' },
  { key: 'transferencia-pago-movil', label: 'Transferencia / Pago Móvil' },
] as const;

export interface AuditClosure {
  id: number;
  businessDay: string;
  closedAtUtc: string;
  cashierName: string;
}

export interface AuditPaymentRow {
  key: string;
  saleId: number;
  invoiceNumber: number | null;
  paymentDateUtc: string;
  customerName: string;
  paymentMethodName: string;
  referenceNumber: string | null;
  amountUsd: number;
  amountBsS: number;
  isCashAdvance: boolean;
}

export interface AuditGroup {
  key: string;
  label: string;
  count: number;
  totalAmountUsd: number;
  totalAmountBsS: number;
  items: AuditPaymentRow[];
}

export interface SalesAuditView {
  closures: AuditClosure[];
  selectedClosure: AuditClosure | null;
  groups: AuditGroup[];
}

function toNumber(value: unknown, fallback = 0): number {
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : fallback;
}

function toIntOrNull(value: unknown): number | null {
  const parsed = Number(value);
  return Number.isFinite(parsed) && parsed !== 0 ? Math.trunc(parsed) : null;
}

function text(value: unknown): string {
  return typeof value === 'string' ? value.trim() : '';
}

export function normalizeAuditClosure(dto: SalesAuditClosureDto | null | undefined): AuditClosure | null {
  const id = toIntOrNull(dto?.id);
  if (id === null) return null;
  return {
    id,
    businessDay: text(dto?.businessDay).slice(0, 10),
    closedAtUtc: text(dto?.closedAtUtc),
    cashierName: text(dto?.cashierName) || 'Cajero Activo',
  };
}

function normalizePaymentRow(
  dto: SalesAuditPaymentRowDto,
  groupKey: string,
  index: number,
): AuditPaymentRow {
  const saleId = Math.trunc(toNumber(dto.saleId));
  const referenceNumber = text(dto.referenceNumber) || null;
  return {
    key: `${groupKey}-${saleId}-${referenceNumber ?? 'noref'}-${index}`,
    saleId,
    invoiceNumber: toIntOrNull(dto.invoiceNumber),
    paymentDateUtc: text(dto.paymentDateUtc),
    customerName: text(dto.customerName) || 'Consumidor Final',
    paymentMethodName: text(dto.paymentMethodName),
    referenceNumber,
    amountUsd: toNumber(dto.amountUsd),
    amountBsS: toNumber(dto.amountBsS),
    isCashAdvance: dto.isCashAdvance === true,
  };
}

function normalizeGroup(rawGroups: SalesAuditGroupDto[], definition: { key: string; label: string }): AuditGroup {
  const found = rawGroups.find((group) => text(group?.key).toLowerCase() === definition.key);
  const items = (Array.isArray(found?.items) ? found!.items : []).map((item, index) =>
    normalizePaymentRow(item, definition.key, index),
  );
  const totalAmountUsd = found?.totalAmountUsd !== undefined && found?.totalAmountUsd !== null
    ? toNumber(found.totalAmountUsd)
    : items.reduce((sum, item) => sum + item.amountUsd, 0);
  const totalAmountBsS = found?.totalAmountBsS !== undefined && found?.totalAmountBsS !== null
    ? toNumber(found.totalAmountBsS)
    : items.reduce((sum, item) => sum + item.amountBsS, 0);
  return {
    key: definition.key,
    label: text(found?.label) || definition.label,
    count: items.length,
    totalAmountUsd,
    totalAmountBsS,
    items,
  };
}

/** Normaliza el payload del hub a las tres listas fijas (Punto, Biopago, Transferencia / Pago Móvil). */
export function normalizeSalesAudit(dto: SalesAuditResponseDto | null | undefined): SalesAuditView {
  const rawClosures = Array.isArray(dto?.closures) ? dto!.closures : [];
  const closures = rawClosures
    .map((closure) => normalizeAuditClosure(closure))
    .filter((closure): closure is AuditClosure => closure !== null);
  const requestedSelected = normalizeAuditClosure(dto?.selectedClosure);
  const selectedClosure = requestedSelected
    ? closures.find((closure) => closure.id === requestedSelected.id) ?? requestedSelected
    : null;
  const rawGroups = Array.isArray(dto?.groups) ? dto!.groups : [];
  return {
    closures,
    selectedClosure,
    groups: AUDIT_GROUP_DEFS.map((definition) => normalizeGroup(rawGroups, definition)),
  };
}

/** Día de negocio `yyyy-MM-dd` como `dd/MM/yyyy`. */
export function formatAuditBusinessDay(value: string | null | undefined): string {
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(String(value ?? ''));
  return match ? `${match[3]}/${match[2]}/${match[1]}` : '—';
}

/** Fecha/hora local de Venezuela `dd/MM/yyyy HH:mm` para un instante UTC. */
export function formatAuditDate(value: string | null | undefined): string {
  if (!value) return '—';
  const parsed = new Date(value);
  if (Number.isNaN(parsed.getTime())) return '—';
  try {
    const parts = new Intl.DateTimeFormat('es-VE', {
      timeZone: 'America/Caracas',
      day: '2-digit',
      month: '2-digit',
      year: 'numeric',
      hour: '2-digit',
      minute: '2-digit',
      hourCycle: 'h23',
    }).formatToParts(parsed);
    const pick = (type: string) => parts.find((part) => part.type === type)?.value ?? '';
    const day = pick('day');
    const month = pick('month');
    const year = pick('year');
    const hour = pick('hour');
    const minute = pick('minute');
    if (!day || !month || !year || !hour || !minute) return '—';
    return `${day}/${month}/${year} ${hour}:${minute}`;
  } catch {
    return parsed.toLocaleString('es-VE');
  }
}

export function auditClosureLabel(closure: AuditClosure): string {
  return `Caja ${formatAuditBusinessDay(closure.businessDay)} · Cerrada ${formatAuditDate(closure.closedAtUtc)} · ${closure.cashierName}`;
}

export function auditClosureSummary(closure: AuditClosure): string {
  return `Caja del ${formatAuditBusinessDay(closure.businessDay)} · Cerrada ${formatAuditDate(closure.closedAtUtc)} · ${closure.cashierName}`;
}

export function auditPaymentDisplay(row: Pick<AuditPaymentRow, 'saleId' | 'invoiceNumber'>): string {
  return row.invoiceNumber !== null && row.invoiceNumber !== undefined
    ? `Factura N° ${row.invoiceNumber}`
    : `Venta #${row.saleId}`;
}
