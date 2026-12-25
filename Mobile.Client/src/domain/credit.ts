import type { CreditReceivableItemDto } from '../api/types';

/** 8.254: CxC helpers compartidos por la sección y la línea cobrable en venta. */
export function isOpenReceivable(row: CreditReceivableItemDto | null | undefined): boolean {
  const status = String(row?.status ?? '').toLowerCase();
  const open = status === 'vigente' || status === 'parcial' || status === 'vencida';
  return open && Number(row?.balanceUSD ?? 0) > 0.005;
}

export function isCxCOnlyDebt(row: CreditReceivableItemDto | null | undefined): boolean {
  const origin = String(row?.origin ?? '').trim();
  return origin.length > 0 && origin !== 'CreditSale';
}

export function debtDocumentLabel(row: CreditReceivableItemDto | null | undefined): string {
  if (row?.invoiceNumber !== null && row?.invoiceNumber !== undefined && String(row.invoiceNumber).length > 0) {
    return `F${String(row.invoiceNumber).padStart(5, '0')}`;
  }
  if (isCxCOnlyDebt(row)) return `Deuda #${row?.receivableId ?? row?.saleId ?? ''}`;
  return `V${row?.saleId ?? ''}`;
}

export function debtConceptLabel(row: CreditReceivableItemDto | null | undefined): string {
  const concept = String(row?.concept ?? '').trim();
  if (concept) return concept;
  return isCxCOnlyDebt(row) ? 'Deuda de crédito' : 'Venta a crédito';
}

export function formatShortDate(value: string | null | undefined): string {
  if (!value) return '—';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleDateString('es-VE');
}
