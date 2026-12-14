import { useEffect, useState } from 'react';
import {
  ShoppingCart,
  Clock,
  PackageCheck,
  HandCoins,
  Package,
  History,
  TrendingUp,
  BarChart3,
  ClipboardList,
  Landmark,
  ClipboardCheck,
  Settings,
  DollarSign,
} from 'lucide-react';
import Sidebar from './Sidebar';
import TopBar from './TopBar';
import { TopbarProvider, useTopbarState } from '../../context/TopbarContext';
import { useMediaQuery } from '../../utils/useMediaQuery';

const DESKTOP_SIDEBAR_QUERY = '(min-width: 1024px)';

export const SIDEBAR_STORAGE_KEY = 'shell.sidebar.open';

function getStorage() {
  try {
    return typeof window !== 'undefined' ? window.localStorage : null;
  } catch {
    return null;
  }
}

/**
 * Preferencia del menú en escritorio: cerrado/abierto persistido, abierto por defecto.
 * En móvil/tablet el drawer siempre arranca cerrado.
 */
export function readSidebarPreference(storage, isDesktopViewport) {
  if (!isDesktopViewport) return false;
  try {
    const stored = storage?.getItem?.(SIDEBAR_STORAGE_KEY);
    if (stored === 'true') return true;
    if (stored === 'false') return false;
  } catch {
    // Storage bloqueado (modo privado): se usa el default sin romper el shell.
  }
  return true;
}

export function persistSidebarPreference(storage, open) {
  try {
    storage?.setItem?.(SIDEBAR_STORAGE_KEY, open ? 'true' : 'false');
  } catch {
    // La preferencia visual es cosmética; nunca debe bloquear el toggle.
  }
}

/** Alterna el menú y persiste solo la preferencia de escritorio. */
export function toggleSidebarPreference(storage, current, isDesktopViewport) {
  const next = !current;
  if (isDesktopViewport) persistSidebarPreference(storage, next);
  return next;
}

const VIEW_TITLES = {
  pos: 'Punto de Venta',
  pending: 'Pedidos Guardados',
  pickups: 'Retiros Pendientes',
  credit: 'Cuentas por Cobrar',
  catalog: 'Catálogo de Productos',
  history: 'Historial de Ventas',
  profitability: 'Rentabilidad',
  'inventory-health': 'Salud de Inventario',
  'stock-count': 'Conteo Físico',
  register: 'Caja Registradora',
  closing: 'Cierre Diario',
  settings: 'Configuración',
  exchange: 'Tasa de Cambio',
};

const VIEW_ICONS = {
  pos: ShoppingCart,
  pending: Clock,
  pickups: PackageCheck,
  credit: HandCoins,
  catalog: Package,
  history: History,
  profitability: TrendingUp,
  'inventory-health': BarChart3,
  'stock-count': ClipboardList,
  register: Landmark,
  closing: ClipboardCheck,
  settings: Settings,
  exchange: DollarSign,
};

function LayoutShell({ children, currentView, onNavigate, exchangeRate, isRateOutdated }) {
  const isDesktop = useMediaQuery(DESKTOP_SIDEBAR_QUERY);
  const [sidebarOpen, setSidebarOpen] = useState(() => readSidebarPreference(getStorage(), isDesktop));
  const topbarConfig = useTopbarState();

  useEffect(() => {
    setSidebarOpen(readSidebarPreference(getStorage(), isDesktop));
  }, [isDesktop]);

  useEffect(() => {
    if (!sidebarOpen || isDesktop) return undefined;
    const handleKeyDown = (event) => {
      if (event.key === 'Escape') setSidebarOpen(false);
    };
    // Capture: usePosHotkeys intercepta Escape en capture y corta la propagación al bubble.
    window.addEventListener('keydown', handleKeyDown, true);
    return () => window.removeEventListener('keydown', handleKeyDown, true);
  }, [sidebarOpen, isDesktop]);

  const toggleSidebar = () => {
    setSidebarOpen((current) => toggleSidebarPreference(getStorage(), current, isDesktop));
  };

  const closeDrawer = () => {
    if (!isDesktop) setSidebarOpen(false);
  };

  const resolvedTitle = topbarConfig?.title || VIEW_TITLES[currentView] || 'POS';
  const resolvedIcon = topbarConfig?.icon || VIEW_ICONS[currentView] || null;

  return (
    <div className={`app-layout${sidebarOpen ? '' : ' sidebar-collapsed'}`}>
      <Sidebar
        currentView={currentView}
        onNavigate={onNavigate}
        isOpen={sidebarOpen}
        onClose={closeDrawer}
      />

      <div className="app-main">
        <TopBar
          title={resolvedTitle}
          subtitle={topbarConfig?.subtitle || ''}
          icon={resolvedIcon}
          tabs={topbarConfig?.tabs || null}
          actions={topbarConfig?.actions || null}
          exchangeRate={exchangeRate}
          isRateOutdated={isRateOutdated}
          sidebarOpen={sidebarOpen}
          onMenuClick={toggleSidebar}
        />

        <main className="app-content">
          {children}
        </main>
      </div>
    </div>
  );
}

export default function Layout(props) {
  return (
    <TopbarProvider>
      <LayoutShell {...props} />
    </TopbarProvider>
  );
}
