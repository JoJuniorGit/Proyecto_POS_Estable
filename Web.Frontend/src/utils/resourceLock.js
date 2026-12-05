export function isLockedByOther(item) {
  return Boolean(item?.activeClaim?.isActive && !item?.activeClaim?.isOwnedByCurrentSession);
}

export function isLockedByMe(item) {
  return Boolean(item?.activeClaim?.isActive && item?.activeClaim?.isOwnedByCurrentSession);
}

export function formatLockBadgeText(activeClaim) {
  if (!activeClaim?.isActive) return '';
  if (activeClaim.isOwnedByCurrentSession) return 'En gestión (tú)';
  const user = (activeClaim.claimedByUser || activeClaim.claimedByUserName || 'Otro cajero').trim();
  const terminal = (activeClaim.claimedByTerminal || 'Otra caja').trim();
  return `En gestión · ${user} / ${terminal}`;
}

export function formatLockTooltip(activeClaim) {
  if (!activeClaim?.isActive) return '';
  const user = (activeClaim.claimedByUser || activeClaim.claimedByUserName || 'Otro cajero').trim();
  const terminal = (activeClaim.claimedByTerminal || 'Otra caja').trim();
  let remainingText = '';
  if (activeClaim.expiresAt) {
    const ms = new Date(activeClaim.expiresAt).getTime() - Date.now();
    if (Number.isFinite(ms)) {
      remainingText = ms <= 0
        ? ' (expira pronto)'
        : ` (~${Math.ceil(ms / 1000)}s restantes)`;
    }
  }

  if (activeClaim.isOwnedByCurrentSession) {
    return `Tienes el control exclusivo en ${terminal}${remainingText}.`;
  }
  return `Gestionado actualmente por ${user} en ${terminal}${remainingText}.`;
}

export function isClaimConflictError(error) {
  if (!error || error.status !== 409) return false;
  const body = error.body && typeof error.body === 'object' ? error.body : null;
  if (!body) return false;
  return Boolean(
    body.isLostClaim
    || body.error === 'ResourceLocked'
    || body.error === 'ClaimLost'
    || body.claimedByUser
    || body.claimedByUserName
    || body.claimedByTerminal
    || body.claimedByUserId != null
  );
}

export function canForceReleaseRole(role) {
  return role === 'Admin' || role === 'Manager' || role === 0 || role === 1;
}
