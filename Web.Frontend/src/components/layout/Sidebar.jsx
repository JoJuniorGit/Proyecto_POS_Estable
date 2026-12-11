import { useEffect, useState } from 'react';
import {
  ShoppingCart,
  Package,
  History,
  Clock,
  PackageCheck,
  HandCoins,
  Landmark,
  ClipboardCheck,
  ClipboardList,
  Settings,
  DollarSign,
  TrendingUp,
  BarChart3,
  User,
  LogOut,
} from 'lucide-react';
import { useAuth } from '../../context/AuthContext';
import { getAllowedViews, normalizeRole } from '../../navigation/roleViews';
import { getCompanyName } from '../../services/settingsApi';

const FALLBACK_BUSINESS_NAME = 'CommandCenter';

/**
 * Pie del sidebar: no repite la identidad cuando el nombre ya es el rol
 * ("Administrador (Administrador)" -> "Administrador").
 * @param {{ name?: string } | null} user
 * @param {string} roleLabel
 * @returns {string}
 */
export function resolveSidebarIdentity(user, roleLabel) {
  if (!user) return 'Sin sesión';
  const name = String(user.name || '').trim();
  if (!name) return roleLabel;
  return name.toLowerCase() === String(roleLabel).toLowerCase()
    ? roleLabel
    : `${name} (${roleLabel})`;
}

const NAV_SECTIONS = [
  {
    label: 'PRINCIPAL',
    items: [
      { id: 'pos', label: 'Punto de Venta', icon: ShoppingCart },
      { id: 'pending', label: 'Pedidos Guardados', icon: Clock },
      { id: 'pickups', label: 'Retiros Pendientes', icon: PackageCheck },
      { id: 'credit', label: 'Cuentas por Cobrar', icon: HandCoins },
    ],
  },
  {
    label: 'INVENTARIO',
    items: [
      { id: 'catalog', label: 'Catálogo', icon: Package },
      { id: 'stock-count', label: 'Conteo Físico', icon: ClipboardList },
      { id: 'history', label: 'Historial de Ventas', icon: History },
      { id: 'register', label: 'Caja', icon: Landmark },
      { id: 'closing', label: 'Cierre Diario', icon: ClipboardCheck },
    ],
  },
  {
    label: 'ANÁLISIS',
    items: [
      { id: 'profitability', label: 'Rentabilidad', icon: TrendingUp },
      { id: 'inventory-health', label: 'Salud de Inventario', icon: BarChart3 },
    ],
  },
  {
    label: 'SISTEMA',
    items: [
      { id: 'settings', label: 'Configuración', icon: Settings },
      { id: 'exchange', label: 'Tasa de Cambio', icon: DollarSign },
    ],
  },
];

export default function Sidebar({ currentView, onNavigate, isOpen, onClose }) {
  const { user, logout } = useAuth();
  const allowedViews = getAllowedViews(user?.role);
  const [businessName, setBusinessName] = useState(FALLBACK_BUSINESS_NAME);

  const normalizedRole = normalizeRole(user?.role);
  const canReadCompanyName = Boolean(user) && (normalizedRole === 'Admin' || normalizedRole === 'Manager');

  useEffect(() => {
    if (!canReadCompanyName) return undefined;

    const controller = new AbortController();
    getCompanyName(controller.signal)
      .then((name) => {
        if (!controller.signal.aborted) setBusinessName(name);
      })
      .catch(() => {
        // El fallback local ya está aplicado; el nombre comercial es cosmético.
      });

    return () => controller.abort();
  }, [canReadCompanyName]);

  const handleNav = (viewId) => {
    onNavigate(viewId);
    onClose();
  };

  const roleLabel = normalizedRole === 'Admin' ? 'Administrador' : 'Cajero';
  const identityLabel = resolveSidebarIdentity(user, roleLabel);

  return (
    <>
      {/* Overlay para móvil */}
      <div
        className={`sidebar-overlay ${isOpen ? 'visible' : ''}`}
        onClick={onClose}
      />

      <aside className={`sidebar ${isOpen ? 'open' : ''}`}>
        {/* Header */}
        <div className="sidebar-header">
          <div className="sidebar-brand">
            <ShoppingCart size={22} />
            <div className="sidebar-brand-text">
              <span className="sidebar-brand-name">{businessName}</span>
              <div className="sidebar-brand-sub">Sistema POS</div>
            </div>
          </div>
        </div>

        {/* Navegación */}
        <nav className="sidebar-nav">
          {NAV_SECTIONS.map((section) => {
            const visibleItems = section.items.filter(item => allowedViews.includes(item.id));
            if (visibleItems.length === 0) return null;
            return (
              <div key={section.label}>
                <div className="sidebar-section">{section.label}</div>
                {visibleItems.map((item) => (
                  <button
                    key={item.id}
                    className={`sidebar-link ${currentView === item.id ? 'active' : ''}`}
                    onClick={() => handleNav(item.id)}
                  >
                    <item.icon size={18} />
                    {item.label}
                  </button>
                ))}
              </div>
            );
          })}
        </nav>

        {/* Footer */}
        <div className="sidebar-footer">
          <div className="d-flex flex-align-center justify-between gap-2">
            <div className="sidebar-user">
              <User size={14} />
              <span>{identityLabel}</span>
            </div>
            <button
              type="button"
              onClick={logout}
              title="Cerrar Sesión"
              className="sidebar-logout"
            >
              <LogOut size={16} /> Salir
            </button>
          </div>
        </div>
      </aside>
    </>
  );
}
