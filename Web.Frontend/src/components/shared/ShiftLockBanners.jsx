import { Lock } from 'lucide-react';
import { SHIFT_LOCK_MESSAGES } from '../../hooks/useShiftOperationalLocks';
import './ShiftLockBanners.css';

/**
 * Page-level operational lock banners (sales and/or cash). Both states are independent and
 * sales is rendered first; each banner carries the exact backend Spanish detail.
 */
export default function ShiftLockBanners({ locks, testIdPrefix = 'shift-lock', className = '' }) {
  const isSalesLocked = locks?.isSalesLocked === true;
  const isCashOperationsLocked = locks?.isCashOperationsLocked === true;
  if (!isSalesLocked && !isCashOperationsLocked) return null;

  return (
    <div className={`shift-lock-banners${className ? ` ${className}` : ''}`} aria-live="polite">
      {isSalesLocked && (
        <div
          className="shift-lock-banner is-sales"
          role="status"
          data-testid={`${testIdPrefix}-sales-lock-banner`}
        >
          <Lock size={18} className="shift-lock-banner-icon" aria-hidden="true" />
          <div className="shift-lock-banner-copy">
            <strong>{SHIFT_LOCK_MESSAGES.salesBanner}</strong>
            <span>{SHIFT_LOCK_MESSAGES.salesLocked}</span>
          </div>
        </div>
      )}
      {isCashOperationsLocked && (
        <div
          className="shift-lock-banner is-cash"
          role="status"
          data-testid={`${testIdPrefix}-cash-lock-banner`}
        >
          <Lock size={18} className="shift-lock-banner-icon" aria-hidden="true" />
          <div className="shift-lock-banner-copy">
            <strong>{SHIFT_LOCK_MESSAGES.cashBanner}</strong>
            <span>{SHIFT_LOCK_MESSAGES.cashLocked}</span>
          </div>
        </div>
      )}
    </div>
  );
}
