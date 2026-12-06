import { useState } from 'react';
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
import BackupAlertBanner from './BackupAlertBanner';
import { TopbarProvider, useTopbarState } from '../../context/TopbarContext';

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
  const [sidebarOpen, setSidebarOpen] = useState(false);
  const topbarConfig = useTopbarState();

  const resolvedTitle = topbarConfig?.title || VIEW_TITLES[currentView] || 'POS';
  const resolvedIcon = topbarConfig?.icon || VIEW_ICONS[currentView] || null;

  return (
    <div className="app-layout">
      <Sidebar
        currentView={currentView}
        onNavigate={onNavigate}
        isOpen={sidebarOpen}
        onClose={() => setSidebarOpen(false)}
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
          onMenuClick={() => setSidebarOpen(true)}
        />

        <BackupAlertBanner onNavigate={onNavigate} />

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
