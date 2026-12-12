import { Menu, AlertTriangle, Info } from 'lucide-react';
import ThemeToggle from '../ui/ThemeToggle';
import { formatNumberEs } from '../../utils/formatters';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode, MONETARY_MODE_DUAL } from '../../utils/monetaryProfile';

export default function TopBar({
  title,
  subtitle = '',
  icon: Icon = null,
  tabs = null,
  actions = null,
  exchangeRate,
  isRateOutdated,
  sidebarOpen = false,
  onMenuClick,
}) {
  // 8.211-T4b2b1 (S9): la tasa del día es USD -> moneda local. En Dual se rotula con la
  // secundaria del perfil; en Single no existe una tasa de conversión que mostrar.
  const { mode, primaryCurrencyCode, secondaryCurrencySymbol } = useMonetaryProfile();
  const isDual = mode === MONETARY_MODE_DUAL;
  const primaryCode = displayCurrencyCode(primaryCurrencyCode) || 'USD';
  const rateEquivalence = exchangeRate > 0
    ? `1 ${primaryCode} = ${formatNumberEs(exchangeRate)} ${secondaryCurrencySymbol}`
    : '';
  const rateTitle = isRateOutdated
    ? `${rateEquivalence ? `${rateEquivalence} · ` : ''}Tasa no actualizada en más de 24 horas. Se recomienda sincronizar o ingresar la tasa oficial.`
    : rateEquivalence;

  return (
    <header className="topbar">
      <div className="topbar-left">
        <button
          type="button"
          className="menu-btn"
          onClick={onMenuClick}
          aria-label={sidebarOpen ? 'Ocultar menú' : 'Mostrar menú'}
          aria-expanded={sidebarOpen}
          title={sidebarOpen ? 'Ocultar menú' : 'Mostrar menú'}
          data-testid="shell-menu-toggle"
        >
          <Menu size={18} aria-hidden="true" />
        </button>

        {Icon && (
          <span className="topbar-icon-badge" aria-hidden="true">
            <Icon size={16} />
          </span>
        )}

        <h1 className="topbar-title">{title}</h1>

        {subtitle && (
          <span className="topbar-help-wrap">
            <button
              type="button"
              className="topbar-help-btn"
              title={subtitle}
              aria-label={subtitle}
            >
              <Info size={14} aria-hidden="true" />
            </button>
            <span className="topbar-help-tooltip" role="tooltip">
              {subtitle}
            </span>
          </span>
        )}

        {tabs && (
          <>
            <span className="topbar-divider" aria-hidden="true" />
            <div className="topbar-tabs">{tabs}</div>
          </>
        )}
      </div>

      <div className="topbar-right">
        {actions && (
          <>
            <div className="topbar-actions">{actions}</div>
            <span className="topbar-divider" aria-hidden="true" />
          </>
        )}

        {isDual && exchangeRate > 0 && (
          <div
            className={`topbar-rate ${isRateOutdated ? 'rate-outdated' : ''}`}
            title={rateTitle || undefined}
          >
            {secondaryCurrencySymbol} {formatNumberEs(exchangeRate)} / {primaryCode}
            {isRateOutdated && (
              <span className="rate-outdated-icon" title="Tasa desactualizada (>24h)">
                <AlertTriangle size={13} />
              </span>
            )}
          </div>
        )}
        <ThemeToggle />
      </div>
    </header>
  );
}
