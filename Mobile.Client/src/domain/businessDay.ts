/**
 * Venezuela has used a fixed UTC-4 offset since 2016. The hub assigns BusinessDay with the same
 * TimeZoneHelper.GetVenezuelaDate used by the desktop client; the mobile app mirrors it without
 * depending on Intl/Hermes timezone data.
 */
export function venezuelaDate(utc: Date): string {
  const shifted = new Date(utc.getTime() - 4 * 60 * 60 * 1000);
  return shifted.toISOString().slice(0, 10);
}

export function isBusinessDay(value: unknown): value is string {
  return typeof value === 'string' && /^\d{4}-\d{2}-\d{2}$/.test(value);
}

export function businessDayToDate(value: string): Date {
  return new Date(`${value}T00:00:00.000Z`);
}
