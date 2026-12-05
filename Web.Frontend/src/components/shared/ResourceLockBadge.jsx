import { Lock } from 'lucide-react';
import { formatLockBadgeText, formatLockTooltip } from '../../utils/resourceLock';
import './ResourceLock.css';

export default function ResourceLockBadge({ activeClaim }) {
  if (!activeClaim?.isActive) return null;

  const isMine = Boolean(activeClaim.isOwnedByCurrentSession);
  const label = formatLockBadgeText(activeClaim);
  const tooltip = formatLockTooltip(activeClaim);

  return (
    <span
      className={`rsc-lock-badge ${isMine ? 'rsc-lock-badge--mine' : 'rsc-lock-badge--other'}`}
      title={tooltip}
      data-testid={isMine ? 'lock-badge-mine' : 'lock-badge-other'}
    >
      <Lock size={11} aria-hidden="true" />
      <span>{label}</span>
    </span>
  );
}
