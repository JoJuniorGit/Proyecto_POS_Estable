export const VIEW_ORDER = Object.freeze([
  'pos',
  'pending',
  'pickups',
  'credit',
  'catalog',
  'history',
  'profitability',
  'inventory-health',
  'register',
  'closing',
  'stock-count',
  'settings',
  'exchange',
]);

export const ROLE_VIEWS = Object.freeze({
  Admin: Object.freeze(['pos', 'pending', 'pickups', 'credit', 'catalog', 'history', 'profitability', 'inventory-health', 'register', 'closing', 'stock-count', 'settings', 'exchange']),
  Manager: Object.freeze(['pos', 'pending', 'pickups', 'credit', 'catalog', 'history', 'profitability', 'inventory-health', 'register', 'closing', 'stock-count', 'settings', 'exchange']),
  Cashier: Object.freeze(['pos', 'pending', 'pickups', 'credit', 'catalog', 'history', 'register', 'closing', 'stock-count']),
  Driver: Object.freeze(['pickups', 'history']),
});

const ROLE_ALIASES = Object.freeze({
  '1': 'Cashier',
  '2': 'Manager',
  '3': 'Admin',
  '4': 'Driver',
  cashier: 'Cashier',
  manager: 'Manager',
  admin: 'Admin',
  driver: 'Driver',
});

const EMPTY_VIEWS = Object.freeze([]);

export function normalizeRole(role) {
  if (role === null || role === undefined) return null;
  const key = String(role).trim().toLowerCase();
  return ROLE_ALIASES[key] ?? null;
}

export function getAllowedViews(role) {
  const canonical = normalizeRole(role);
  return canonical ? ROLE_VIEWS[canonical] : EMPTY_VIEWS;
}

export function isValidView(view) {
  return VIEW_ORDER.includes(view);
}

export function canAccessView(role, view) {
  return getAllowedViews(role).includes(view);
}

function resolveUserRole(userOrRole) {
  if (!userOrRole) return null;
  if (typeof userOrRole === 'object') return normalizeRole(userOrRole.role);
  return normalizeRole(userOrRole);
}

/**
 * Model A (S3): daily-sales close permissions. Admin always closes, Driver never;
 * Manager/Cashier close only when the server profile grants the specific flag.
 * Accepts a user profile object or a bare role string (no flags => non-Admin denied).
 */
function canCloseWithFlag(userOrRole, flagKey) {
  const role = resolveUserRole(userOrRole);
  if (role === 'Admin') return true;
  if (!role || role === 'Driver') return false;
  return typeof userOrRole === 'object' && Boolean(userOrRole[flagKey]);
}

/**
 * S1: manual cash drawer session close is Admin/Manager only. Cashier uses the unified blind
 * Daily Closure flow and is denied even when the profile carries canCloseCashDrawer.
 */
export function canCloseCashDrawerSession(userOrRole) {
  const role = resolveUserRole(userOrRole);
  return role === 'Admin' || role === 'Manager';
}

export function canCloseDailySales(userOrRole) {
  return canCloseWithFlag(userOrRole, 'canCloseDailySales');
}

/** Model A (S1): available cash, opening funds and movements are Admin-only. */
export function canViewAdminCashVisibility(userOrRole) {
  return resolveUserRole(userOrRole) === 'Admin';
}

export function getFallbackView(role) {
  const allowed = getAllowedViews(role);
  return allowed.length > 0 ? allowed[0] : null;
}

export function resolveAccessibleView(role, requestedView) {
  if (canAccessView(role, requestedView)) {
    return { allowed: true, view: requestedView };
  }
  return { allowed: false, view: getFallbackView(role) };
}
