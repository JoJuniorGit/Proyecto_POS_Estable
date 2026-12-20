import { api } from './api';

// Paridad con el tab "Inventario y Reglas de Venta" y las políticas de precio de la WPF.
// Los enums viajan por nombre (whitelist del backend) y las comisiones son porcentajes 0 < p <= 100.

export const USD_ROUNDING_OPTIONS = Object.freeze([
  { value: 'ExactMath', label: 'Sin redondeo' },
  { value: 'UsdPsychological', label: 'Psicológico USD (.99/.95/.75/.50/.25)' },
]);

export const CASH_ROUNDING_OPTIONS = Object.freeze([
  { value: 'ExactMath', label: 'Sin redondeo' },
  { value: 'VesCashFriendlyInteger', label: 'Entero' },
  { value: 'VesCashFriendlyStep5', label: 'Múltiplo de 5' },
  { value: 'VesCashFriendlyStep10', label: 'Múltiplo de 10' },
]);

export const DEFAULT_PRICING_POLICIES = Object.freeze({
  usdRoundingRule: 'ExactMath',
  cashBsRoundingRule: 'ExactMath',
  enforceMinimumMarginFloor: true,
});

export function parseCommissionPct(raw) {
  const normalized = String(raw ?? '').trim().replace(',', '.');
  if (!normalized) return null;
  const value = Number(normalized);
  if (!Number.isFinite(value) || value <= 0 || value > 100) return null;
  return value;
}

export async function getCompanyName(signal) {
  const data = await api.get('/api/settings/company-name', signal);
  const name = typeof data?.name === 'string' ? data.name.trim() : '';
  return name || 'CommandCenter';
}

export async function getAllowNegativeStock(signal) {
  const data = await api.get('/api/settings/allow-negative-stock', signal);
  return data?.allowed === true;
}

export async function setAllowNegativeStock(allowed, signal) {
  const data = await api.put('/api/settings/allow-negative-stock', { allowed: Boolean(allowed) }, signal);
  return data?.allowed === true;
}

export async function getAutoBsSChangeEnabled(signal) {
  const data = await api.get('/api/settings/auto-bss-change-enabled', signal);
  return data?.autoBsSChangeEnabled !== false;
}

export async function setAutoBsSChangeEnabled(enabled, signal) {
  const data = await api.put(
    '/api/settings/auto-bss-change-enabled',
    { autoBsSChangeEnabled: Boolean(enabled) },
    signal
  );
  return data?.autoBsSChangeEnabled !== false;
}

export async function getPricingPolicies(signal) {
  const data = await api.get('/api/settings/pricing-policies', signal);
  return {
    usdRoundingRule: data?.usdRoundingRule ?? DEFAULT_PRICING_POLICIES.usdRoundingRule,
    cashBsRoundingRule: data?.cashBsRoundingRule ?? DEFAULT_PRICING_POLICIES.cashBsRoundingRule,
    enforceMinimumMarginFloor: data?.enforceMinimumMarginFloor !== false,
  };
}

export async function setPricingPolicies(policies, signal) {
  const payload = {
    usdRoundingRule: policies?.usdRoundingRule ?? DEFAULT_PRICING_POLICIES.usdRoundingRule,
    cashBsRoundingRule: policies?.cashBsRoundingRule ?? DEFAULT_PRICING_POLICIES.cashBsRoundingRule,
    enforceMinimumMarginFloor: policies?.enforceMinimumMarginFloor !== false,
  };
  const data = await api.put('/api/settings/pricing-policies', payload, signal);
  return {
    usdRoundingRule: data?.usdRoundingRule ?? payload.usdRoundingRule,
    cashBsRoundingRule: data?.cashBsRoundingRule ?? payload.cashBsRoundingRule,
    enforceMinimumMarginFloor: data?.enforceMinimumMarginFloor !== false,
  };
}

export const DEFAULT_CHECKOUT_TOLERANCES = Object.freeze({
  saleUnderpaymentToleranceBsS: 1,
  saleOverpaymentToleranceBsS: 1,
  changeShortfallToleranceBsS: 1,
  changeOverpaymentToleranceBsS: 1,
  applySaleTolerancesToElectronicMethods: false,
});

export function parseToleranceBsS(raw) {
  const normalized = String(raw ?? '').trim().replace(',', '.');
  if (!normalized || !/^\d+(\.\d{1,2})?$/.test(normalized)) return null;
  const value = Number(normalized);
  if (!Number.isFinite(value) || value < 0 || value > 50) return null;
  return Math.round(value * 100) / 100;
}

function normalizeToleranceResponse(data) {
  const toSafe = (value) => {
    const parsed = parseToleranceBsS(value);
    return parsed === null ? 1 : parsed;
  };
  return {
    saleUnderpaymentToleranceBsS: toSafe(data?.saleUnderpaymentToleranceBsS),
    saleOverpaymentToleranceBsS: toSafe(data?.saleOverpaymentToleranceBsS),
    changeShortfallToleranceBsS: toSafe(data?.changeShortfallToleranceBsS),
    changeOverpaymentToleranceBsS: toSafe(data?.changeOverpaymentToleranceBsS),
    applySaleTolerancesToElectronicMethods: data?.applySaleTolerancesToElectronicMethods === true,
  };
}

export async function getCheckoutTolerances(signal) {
  const data = await api.get('/api/settings/checkout-tolerances', signal);
  return normalizeToleranceResponse(data);
}

export async function setCheckoutTolerances(tolerances, signal) {
  const payload = normalizeToleranceResponse(tolerances);
  const data = await api.put('/api/settings/checkout-tolerances', payload, signal);
  return normalizeToleranceResponse(data);
}

export async function getCashAdvanceCommission(signal) {
  const data = await api.get('/api/settings/cash-advance-commission', signal);
  return {
    transferCommissionPct: Number(data?.transferCommissionPct ?? 0),
    cashCommissionPct: Number(data?.cashCommissionPct ?? 0),
  };
}

export async function setCashAdvanceCommission(commission, signal) {
  const data = await api.put('/api/settings/cash-advance-commission', {
    transferCommissionPct: Number(commission?.transferCommissionPct),
    cashCommissionPct: Number(commission?.cashCommissionPct),
  }, signal);
  return {
    transferCommissionPct: Number(data?.transferCommissionPct ?? 0),
    cashCommissionPct: Number(data?.cashCommissionPct ?? 0),
  };
}
