import { useEffect, useId, useRef, useState } from 'react';
import { MoreHorizontal } from 'lucide-react';
import './RowActionsMenu.css';

/**
 * Menú contextual compacto ("⋯") alineado con el patrón Enterprise de WPF.
 * Mantiene visible únicamente la acción primaria en la fila y agrupa las
 * acciones secundarias/destructivas dentro de un desplegable accesible.
 */
export default function RowActionsMenu({
  items = [],
  buttonLabel = 'Más opciones',
  buttonClassName = 'ent-btn-icon',
  align = 'right',
}) {
  const [open, setOpen] = useState(false);
  const rootRef = useRef(null);
  const menuId = useId();

  const visibleItems = items.filter((item) => item && !item.hidden);

  useEffect(() => {
    if (!open) return undefined;

    const handlePointerDown = (event) => {
      if (rootRef.current && !rootRef.current.contains(event.target)) {
        setOpen(false);
      }
    };

    const handleKeyDown = (event) => {
      if (event.key === 'Escape') {
        setOpen(false);
      }
    };

    document.addEventListener('mousedown', handlePointerDown);
    document.addEventListener('keydown', handleKeyDown);
    return () => {
      document.removeEventListener('mousedown', handlePointerDown);
      document.removeEventListener('keydown', handleKeyDown);
    };
  }, [open]);

  if (visibleItems.length === 0) {
    return null;
  }

  return (
    <div
      ref={rootRef}
      className="ent-row-menu-wrap"
      onClick={(event) => event.stopPropagation()}
    >
      <button
        type="button"
        className={`${buttonClassName} ent-row-menu-trigger${open ? ' is-open' : ''}`}
        onClick={(event) => {
          event.stopPropagation();
          setOpen((prev) => !prev);
        }}
        title={buttonLabel}
        aria-label={buttonLabel}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-controls={menuId}
      >
        <MoreHorizontal size={16} aria-hidden="true" />
      </button>

      <div
        id={menuId}
        role="menu"
        aria-label={buttonLabel}
        hidden={!open}
        className={`ent-row-menu ent-row-menu--${align}`}
      >
        {visibleItems.map((item) => (
          <div key={item.key}>
            {item.dividerBefore && <div className="ent-row-menu-divider" role="separator" />}
            <button
              type="button"
              role="menuitem"
              className={`ent-row-menu-item${item.danger ? ' is-danger' : ''}`}
              disabled={Boolean(item.disabled)}
              title={item.title}
              onClick={(event) => {
                event.stopPropagation();
                if (item.disabled) return;
                setOpen(false);
                item.onClick?.(event);
              }}
            >
              {item.icon && (
                <span className="ent-row-menu-icon" aria-hidden="true">
                  {item.icon}
                </span>
              )}
              <span>{item.label}</span>
            </button>
          </div>
        ))}
      </div>
    </div>
  );
}
