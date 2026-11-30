import { ShieldAlert, Unlock } from 'lucide-react';
import { formatLockTooltip } from '../../utils/resourceLock';
import './ResourceLock.css';

export default function ResourceLockBanner({
  activeClaim,
  message = null,
  title = 'Modo solo lectura · En gestión por otra caja',
  canForceRelease = false,
  onForceRelease = null,
  busy = false,
}) {
  if (!activeClaim?.isActive && !message) return null;
  if (activeClaim?.isOwnedByCurrentSession && !message) return null;

  const bodyText = message || formatLockTooltip(activeClaim);

  return (
    <div className="rsc-lock-banner" role="alert" data-testid="resource-lock-banner">
      <div className="rsc-lock-banner-main">
        <ShieldAlert size={18} className="rsc-lock-banner-icon" aria-hidden="true" />
        <div>
          <p className="rsc-lock-banner-title">{title}</p>
          <p className="rsc-lock-banner-text">{bodyText}</p>
        </div>
      </div>

      {canForceRelease && onForceRelease && (
        <button
          type="button"
          className="ent-btn ent-btn-secondary ent-btn-sm rsc-lock-force-btn"
          onClick={onForceRelease}
          disabled={busy}
        >
          <Unlock size={13} aria-hidden="true" />
          Forzar liberación
        </button>
      )}
    </div>
  );
}
