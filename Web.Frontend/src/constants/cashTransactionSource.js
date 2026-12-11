export const CashTransactionSource = Object.freeze({
  Opening: 0,
  SalePayment: 1,
  CashAdvance: 2,
  ManualAdjustment: 3,
  Closing: 4,
  CashIn: 5,
  CashOut: 6,
  CreditPayment: 7,
  CreditRefund: 8,
  // Paso 13 / 8.188-T1 (S6): egreso de caja chica y su reversa compensatoria.
  PettyCashExpense: 9,
  PettyCashReversal: 10,
  // Fase 1 (Anticipos): ingreso por anticipo, egreso por anulación y retiro Admin.
  CustomerAdvance: 11,
  CustomerAdvanceVoid: 12,
  CustomerAdvanceRefund: 13,
});

export const SOURCE_DEFINITIONS = Object.freeze([
  Object.freeze({ id: CashTransactionSource.Opening, key: 'opening', label: 'Apertura' }),
  Object.freeze({ id: CashTransactionSource.SalePayment, key: 'sale', label: 'Venta POS' }),
  Object.freeze({ id: CashTransactionSource.CashAdvance, key: 'advance', label: 'Adelanto de efectivo' }),
  Object.freeze({ id: CashTransactionSource.ManualAdjustment, key: 'adjustment', label: 'Ajuste Manual' }),
  Object.freeze({ id: CashTransactionSource.Closing, key: 'closing', label: 'Cierre Caja' }),
  Object.freeze({ id: CashTransactionSource.CashIn, key: 'cashin', label: 'Ingreso de caja' }),
  Object.freeze({ id: CashTransactionSource.CashOut, key: 'cashout', label: 'Retiro de caja' }),
  Object.freeze({ id: CashTransactionSource.CreditPayment, key: 'creditpayment', label: 'Abono Crédito' }),
  Object.freeze({ id: CashTransactionSource.CreditRefund, key: 'creditrefund', label: 'Devolución Crédito' }),
  // Paso 13 / 8.188-T1 (S6): mismas etiquetas que el SourceDisplay del cliente WPF.
  Object.freeze({ id: CashTransactionSource.PettyCashExpense, key: 'pettycashexpense', label: 'Caja Chica' }),
  Object.freeze({ id: CashTransactionSource.PettyCashReversal, key: 'pettycashreversal', label: 'Reversa Caja Chica' }),
  // Fase 1 (Anticipos): mismas etiquetas que el SourceDisplay del cliente WPF.
  Object.freeze({ id: CashTransactionSource.CustomerAdvance, key: 'customeradvance', label: 'Anticipo Cliente' }),
  Object.freeze({ id: CashTransactionSource.CustomerAdvanceVoid, key: 'customeradvancevoid', label: 'Anulación Anticipo' }),
  Object.freeze({ id: CashTransactionSource.CustomerAdvanceRefund, key: 'customeradvancerefund', label: 'Devolución Anticipo' }),
]);

const SOURCE_NAME_ALIASES = Object.freeze({ Sale: 'SalePayment' });

function resolveSourceId(source) {
  if (typeof source === 'number') {
    return Number.isInteger(source) ? source : undefined;
  }

  if (typeof source !== 'string') {
    return undefined;
  }

  const id = CashTransactionSource[SOURCE_NAME_ALIASES[source] || source];
  return typeof id === 'number' ? id : undefined;
}

export function getSourceDefinition(source) {
  const id = resolveSourceId(source);
  return SOURCE_DEFINITIONS.find((definition) => definition.id === id);
}

export function getSourceLabel(source) {
  const definition = getSourceDefinition(source);
  if (definition) return definition.label;
  return typeof source === 'string' ? source : 'Movimiento';
}

export function getSourceIdByFilterKey(key) {
  const definition = SOURCE_DEFINITIONS.find((entry) => entry.key === key);
  return definition ? definition.id : undefined;
}

export function matchesSourceFilter(filterKey, source) {
  if (filterKey === 'all') return true;

  const sourceId = getSourceIdByFilterKey(filterKey);
  return sourceId !== undefined && resolveSourceId(source) === sourceId;
}
