import { Lock } from 'lucide-react';

export default function PendingOrderLockBadge({ lockInfo }) {
  if (!lockInfo?.isLocked) return null;

  return (
    <span className={`ent-chip ppo-lock-badge${lockInfo.isMine ? ' ppo-lock-badge--mine' : ' is-warning'}`}>
      <Lock size={11} aria-hidden="true" /> {lockInfo.label}
    </span>
  );
}
