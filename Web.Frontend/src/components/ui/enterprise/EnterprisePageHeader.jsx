/**
 * View header with the enterprise chrome shared by the WPF views:
 * 40x40 accent badge, 22px title and 13.5px subtitle.
 *
 * @param {{ icon?: import('react').ElementType, title: string, subtitle?: string,
 *   actions?: import('react').ReactNode, badgeSize?: 'sm'|'md'|'lg',
 *   badgeShape?: 'square'|'round', titleSize?: 'sm'|'md'|'lg' }} props
 */
export default function EnterprisePageHeader({
  icon: Icon,
  title,
  subtitle,
  actions,
  titleAdornment,
  badgeSize = 'md',
  badgeShape = 'square',
  titleSize = 'md',
}) {
  const badgeClass = [
    'ent-page-badge',
    badgeSize === 'sm' ? 'is-sm' : '',
    badgeSize === 'lg' ? 'is-lg' : '',
    badgeShape === 'round' ? 'is-round' : '',
  ].filter(Boolean).join(' ');

  const titleClass = [
    'ent-page-title',
    titleSize === 'sm' ? 'is-sm' : '',
    titleSize === 'lg' ? 'is-lg' : '',
  ].filter(Boolean).join(' ');

  return (
    <header className="ent-page-header">
      <div className="ent-page-heading">
        {Icon ? (
          <span className={badgeClass} aria-hidden="true">
            <Icon size={badgeSize === 'sm' ? 17 : badgeSize === 'lg' ? 21 : 20} />
          </span>
        ) : null}
        <div className="ent-page-titles">
          <div className="ent-page-title-row">
            <h1 className={titleClass}>{title}</h1>
            {titleAdornment ? <span className="ent-page-title-adornment">{titleAdornment}</span> : null}
          </div>
          {subtitle ? <p className="ent-page-subtitle">{subtitle}</p> : null}
        </div>
      </div>
      {actions ? <div className="ent-page-actions">{actions}</div> : null}
    </header>
  );
}
