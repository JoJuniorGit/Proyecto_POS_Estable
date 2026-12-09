import Decimal from 'decimal.js';

// Money and rates are decimal in the hub (18,4). Decimal.js keeps the arithmetic exact and
// rounds with the same AwayFromZero policy as Core.Helpers.PricingCalculator.
Decimal.set({ precision: 28, rounding: Decimal.ROUND_HALF_UP });

export type Numeric = Decimal.Value;

export const D = (value: Numeric): Decimal => new Decimal(value ?? 0);

export const roundDigital = (value: Numeric): Decimal =>
  D(value).toDecimalPlaces(2, Decimal.ROUND_HALF_UP);

export const round4 = (value: Numeric): Decimal =>
  D(value).toDecimalPlaces(4, Decimal.ROUND_HALF_UP);

export const roundPriceUp = (value: Numeric): Decimal =>
  D(value).mul(100).ceil().div(100);

export const toBsS = (amountUsd: Numeric, rate: Numeric): Decimal =>
  D(rate).lte(0) ? D(0) : roundDigital(D(amountUsd).mul(rate));

export const toBsSCeiling = (amountUsd: Numeric, rate: Numeric): Decimal =>
  D(rate).lte(0) ? D(0) : roundPriceUp(D(amountUsd).mul(rate));

export const toUsd = (amountBsS: Numeric, rate: Numeric, decimals = 2): Decimal =>
  D(rate).lte(0) ? D(0) : D(amountBsS).div(rate).toDecimalPlaces(decimals, Decimal.ROUND_HALF_UP);

/** RoundingRuleType mirror: backend enum is numeric (ExactMath=0 .. Step10=4). */
export const CashRoundingRule = {
  ExactMath: 0,
  UsdPsychological: 1,
  VesCashFriendlyInteger: 2,
  VesCashFriendlyStep5: 3,
  VesCashFriendlyStep10: 4,
} as const;

export type CashRoundingRuleValue = (typeof CashRoundingRule)[keyof typeof CashRoundingRule];

/** Sale sync payload expects the enum NAME (SaleSyncPayload.TryReadItems reads a string). */
export function cashRuleName(rule: number | null): string | null {
  switch (rule) {
    case CashRoundingRule.ExactMath:
      return 'ExactMath';
    case CashRoundingRule.UsdPsychological:
      return 'UsdPsychological';
    case CashRoundingRule.VesCashFriendlyInteger:
      return 'VesCashFriendlyInteger';
    case CashRoundingRule.VesCashFriendlyStep5:
      return 'VesCashFriendlyStep5';
    case CashRoundingRule.VesCashFriendlyStep10:
      return 'VesCashFriendlyStep10';
    default:
      return null;
  }
}

export function parseRoundingRule(value: unknown): number | null {
  if (value === null || value === undefined || value === '') return null;
  if (typeof value === 'number' && Number.isInteger(value)) return value;
  if (typeof value === 'string') {
    const parsed = Number(value);
    if (Number.isInteger(parsed)) return parsed;
  }
  return null;
}

function stepOf(rule: number): Decimal {
  switch (rule) {
    case CashRoundingRule.VesCashFriendlyInteger:
      return D(1);
    case CashRoundingRule.VesCashFriendlyStep5:
      return D(5);
    case CashRoundingRule.VesCashFriendlyStep10:
      return D(10);
    default:
      return D(1);
  }
}

function roundToStep(amount: Decimal, step: Decimal, upOnly: boolean): Decimal {
  if (upOnly) return amount.div(step).ceil().mul(step);
  const lower = amount.div(step).floor().mul(step);
  if (lower.lte(0)) return step;
  const upper = lower.plus(step);
  return amount.minus(lower).lte(upper.minus(amount)) ? lower : upper;
}

/**
 * Desktop EffectivePriceVesHelper: a cash rule projects the USD price into a cash-friendly Bs.S
 * step; null/ExactMath/UsdPsychological keep the canonical 8.104 ceiling. neverRoundDown is the
 * Pricing.DefaultEnforceMinimumMarginFloor setting (default true).
 */
export function effectivePriceBsS(
  priceUsd: Numeric,
  rate: Numeric,
  cashRule: number | null,
  neverRoundDown: boolean,
): Decimal {
  if (D(rate).lte(0) || D(priceUsd).lt(0)) return D(0);
  const canonical = toBsSCeiling(priceUsd, rate);
  if (cashRule === null || cashRule === CashRoundingRule.ExactMath || cashRule === CashRoundingRule.UsdPsychological) {
    return canonical;
  }
  if (
    cashRule !== CashRoundingRule.VesCashFriendlyInteger &&
    cashRule !== CashRoundingRule.VesCashFriendlyStep5 &&
    cashRule !== CashRoundingRule.VesCashFriendlyStep10
  ) {
    return canonical;
  }
  return roundToStep(D(priceUsd).mul(rate), stepOf(cashRule), neverRoundDown);
}

export const decimalText = (value: Numeric): string => D(value).toFixed();

export function formatUsd(value: Numeric): string {
  return `$${roundDigital(value).toFixed(2)}`;
}

export function formatBs(value: Numeric): string {
  return `Bs.S ${roundDigital(value).toFixed(2)}`;
}

export function formatQty(value: Numeric): string {
  const decimal = D(value);
  return decimal.eq(decimal.trunc()) ? decimal.toFixed(0) : decimal.toFixed(3).replace(/0+$/, '').replace(/\.$/, '');
}
