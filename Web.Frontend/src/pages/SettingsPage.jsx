import { useState, useEffect, useRef } from 'react';
import { api } from '../services/api';
import { getAllPaymentMethods } from '../services/paymentApi';
import { Settings, Power, Loader2, CircleDollarSign, CreditCard, Wifi, Settings2, Package } from 'lucide-react';
import { useAuth } from '../context/AuthContext';
import { normalizeRole } from '../navigation/roleViews';
import { useCurrencyFormat } from '../context/CurrencyFormatContext';
import ConfirmModal from '../components/ui/ConfirmModal';
import EnterprisePageHeader from '../components/ui/enterprise/EnterprisePageHeader';
import SettingsPairing from './SettingsPairing';
import SettingsCurrencyFormat from './SettingsCurrencyFormat';
import SettingsPaymentMethods from './SettingsPaymentMethods';
import PaymentMethodFeeRules from '../components/settings/PaymentMethodFeeRules';
import BackupsSection from '../components/settings/BackupsSection';
import ManualPriceRolesSection from '../components/settings/ManualPriceRolesSection';
import SettingsInventoryRules from '../components/settings/SettingsInventoryRules';
import SettingsPricingPolicies from '../components/settings/SettingsPricingPolicies';
import SettingsCashAdvanceCommission from '../components/settings/SettingsCashAdvanceCommission';
import { SETTINGS_SECTIONS, resolveTabIndex } from './settingsSections';

// Parity with the WPF SettingsView tabs: each section carries its own PackIcon.
const SECTION_ICONS = {
  currency: CircleDollarSign,
  payments: CreditCard,
  inventory: Package,
  network: Wifi,
  system: Settings2,
};
import { useMediaQuery } from '../utils/useMediaQuery';
import RoleGuard from '../navigation/RoleGuard';
import './SettingsPage.css';

export default function SettingsPage() {
  return (
    <RoleGuard view="settings" message="No tienes los permisos necesarios para acceder a la Configuración del Sistema.">
      <SettingsPageContent />
    </RoleGuard>
  );
}

function SettingsPageContent() {
  const { user } = useAuth();
  const isAdmin = normalizeRole(user?.role) === 'Admin';
  const { currencyFormat, setCurrencyFormat, formatBsS, formatUSD } = useCurrencyFormat();
  const [methods, setMethods] = useState([]);
  const [loadingMethods, setLoadingMethods] = useState(false);
  const [message, setMessage] = useState(null);
  const [restarting, setRestarting] = useState(false);
  const [restartModalOpen, setRestartModalOpen] = useState(false);
  const [pairingInfo, setPairingInfo] = useState(null);
  const [activeSection, setActiveSection] = useState(() => {
    try {
      const requested = sessionStorage.getItem('pos_settings_section');
      if (requested && SETTINGS_SECTIONS.some((s) => s.id === requested)) {
        sessionStorage.removeItem('pos_settings_section');
        return requested;
      }
    } catch {
      // ignore
    }
    return SETTINGS_SECTIONS[0].id;
  });
  const tabRefs = useRef([]);
  const compactNav = useMediaQuery('(max-width: 1024px)');

  const handleTabKeyDown = (event, index) => {
    const nextIndex = resolveTabIndex(index, event.key);
    if (nextIndex === null) return;

    event.preventDefault();
    setActiveSection(SETTINGS_SECTIONS[nextIndex].id);
    tabRefs.current[nextIndex]?.focus();
  };

  const handleFormatChange = async (newFmt) => {
    try {
      await setCurrencyFormat(newFmt);
      setMessage({
        type: 'success',
        text: `Formato de moneda actualizado a "${newFmt === 'Venezuelan' ? 'Venezolano Contable (1.234,56)' : 'Internacional (1,234.56)'}".`,
      });
      setTimeout(() => setMessage(null), 3500);
    } catch (err) {
      setMessage({
        type: 'danger',
        text: err?.message || 'Error al actualizar el formato de moneda.',
      });
    }
  };

  const loadMethods = async () => {
    setLoadingMethods(true);
    try {
      const data = await getAllPaymentMethods();
      setMethods(data || []);
    } catch (err) {
      console.error('[SettingsPage] Error cargando métodos de pago:', err);
    } finally {
      setLoadingMethods(false);
    }
  };

  useEffect(() => {
    loadMethods();

    const handleMethodsUpdated = () => {
      loadMethods();
    };
    window.addEventListener('onPaymentMethodsUpdated', handleMethodsUpdated);
    return () => {
      window.removeEventListener('onPaymentMethodsUpdated', handleMethodsUpdated);
    };
  }, []);

  const handleRestartSystem = async () => {
    setRestartModalOpen(false);
    setRestarting(true);
    try {
      await api.post('/api/administration/restart');
      setMessage({
        type: 'success',
        text: 'Reinicio del servicio iniciado. La conexión se restablecerá en unos segundos.',
      });
    } catch (err) {
      console.error('[SettingsPage] Error reiniciando sistema:', err);
      setMessage({
        type: 'danger',
        text: err?.message || 'Error al reiniciar el sistema. El servicio podría ya estar reiniciando.',
      });
    } finally {
      setRestarting(false);
    }
  };

  return (
    <div className="settings-page set-page">
      <EnterprisePageHeader
        icon={Settings}
        badgeSize="lg"
        title="Configuración del Sistema"
        subtitle="Gestione las preferencias globales, conectividad, métodos de pago y mantenimiento del sistema."
      />

      {message && (
        <div
          className={`set-alert set-alert--${message.type}`}
          role={message.type === 'danger' ? 'alert' : 'status'}
        >
          {message.text}
        </div>
      )}

      <div className="set-layout">
        <nav className="set-nav" aria-label="Navegación de configuración">
          <div
            className="set-nav-tabs"
            role="tablist"
            aria-label="Secciones de Configuración"
            aria-orientation={compactNav ? 'horizontal' : 'vertical'}
          >
            {SETTINGS_SECTIONS.map((section, index) => {
              const isActive = activeSection === section.id;
              const Icon = SECTION_ICONS[section.icon];

              return (
                <button
                  key={section.id}
                  ref={(element) => {
                    tabRefs.current[index] = element;
                  }}
                  type="button"
                  role="tab"
                  id={`settings-tab-${section.id}`}
                  aria-selected={isActive}
                  aria-controls={`settings-panel-${section.id}`}
                  aria-label={section.label}
                  aria-describedby={`settings-tab-desc-${section.id}`}
                  tabIndex={isActive ? 0 : -1}
                  className={`set-tab${isActive ? ' is-active' : ''}`}
                  onClick={() => setActiveSection(section.id)}
                  onKeyDown={(event) => handleTabKeyDown(event, index)}
                >
                  <span className="set-tab-icon" aria-hidden="true">
                    <Icon size={16} />
                  </span>
                  <span className="set-tab-label">{section.label}</span>
                  <span
                    id={`settings-tab-desc-${section.id}`}
                    className="set-tab-desc set-visually-hidden"
                  >
                    {section.description}
                  </span>
                </button>
              );
            })}
          </div>
        </nav>

        <div className="set-panels">
          <section
            role="tabpanel"
            id="settings-panel-currency"
            aria-labelledby="settings-tab-currency"
            hidden={activeSection !== 'currency'}
            className="set-panel"
          >
            <h2 className="set-visually-hidden">Moneda, Tasas y Formato</h2>
            <SettingsCurrencyFormat
              currencyFormat={currencyFormat}
              handleFormatChange={handleFormatChange}
              formatBsS={formatBsS}
              formatUSD={formatUSD}
            />
            <SettingsPricingPolicies isAdmin={isAdmin} setMessage={setMessage} />
          </section>

          <section
            role="tabpanel"
            id="settings-panel-payments"
            aria-labelledby="settings-tab-payments"
            hidden={activeSection !== 'payments'}
            className="set-panel"
          >
            <h2 className="set-visually-hidden">Métodos de Pago y Caja</h2>
            <p className="set-section-label">Métodos de Pago</p>
            <SettingsPaymentMethods
              methods={methods}
              setMethods={setMethods}
              setMessage={setMessage}
              loadMethods={loadMethods}
              loadingMethods={loadingMethods}
            />
            <PaymentMethodFeeRules methods={methods} setMessage={setMessage} />

            <p className="set-section-label">Adelantos de Caja</p>
            <SettingsCashAdvanceCommission isAdmin={isAdmin} setMessage={setMessage} />
          </section>

          <section
            role="tabpanel"
            id="settings-panel-inventory"
            aria-labelledby="settings-tab-inventory"
            hidden={activeSection !== 'inventory'}
            className="set-panel"
          >
            <h2 className="set-visually-hidden">Inventario y Reglas de Venta</h2>
            <SettingsInventoryRules isAdmin={isAdmin} setMessage={setMessage} />
          </section>

          <section
            role="tabpanel"
            id="settings-panel-network"
            aria-labelledby="settings-tab-network"
            hidden={activeSection !== 'network'}
            className="set-panel"
          >
            <h2 className="set-visually-hidden">Conectividad y Red Local</h2>
            <SettingsPairing pairingInfo={pairingInfo} setPairingInfo={setPairingInfo} />
          </section>

          <section
            role="tabpanel"
            id="settings-panel-system"
            aria-labelledby="settings-tab-system"
            hidden={activeSection !== 'system'}
            className="set-panel"
          >
            <h2 className="set-visually-hidden">Sistema y Mantenimiento</h2>
            <p className="set-section-label">Permisos y Respaldos</p>
            <ManualPriceRolesSection isAdmin={isAdmin} />
            <BackupsSection isAdmin={isAdmin} />
            <p className="set-section-label set-section-label--warning">ZONA DE ACCIONES CRÍTICAS</p>
            <div className="set-card set-critical-card">
              <div className="set-critical-main">
                <span className="set-card-icon set-card-icon--warning" aria-hidden="true">
                  <Power size={18} />
                </span>
                <div className="set-critical-copy">
                  <div className="set-critical-title-row">
                    <h3 className="set-card-title">Reiniciar sistema</h3>
                    <span className="ent-pill is-warning">Acción crítica</span>
                  </div>
                  <p className="set-card-subtitle">
                    Reinicie el servicio del sistema POS cuando presente lentitud o comportamiento anómalo.
                    Las ventas y la configuración se conservan; la caja se restablece en segundos.
                  </p>
                </div>
              </div>
              <div className="set-critical-action">
                <button
                  type="button"
                  className="set-btn-warning"
                  onClick={() => setRestartModalOpen(true)}
                  disabled={restarting}
                  title="Reiniciar el servicio del sistema POS"
                  aria-label="Reiniciar el servicio del sistema POS"
                >
                  {restarting ? <Loader2 size={16} className="animate-spin" /> : <Power size={16} />}
                  <span>{restarting ? 'Reiniciando...' : 'Reiniciar sistema'}</span>
                </button>
              </div>
            </div>
          </section>
        </div>
      </div>

      <ConfirmModal
        isOpen={restartModalOpen}
        onClose={() => setRestartModalOpen(false)}
        onConfirm={handleRestartSystem}
        title="¿Reiniciar el sistema POS?"
        message="El servicio se reiniciará durante unos segundos. Ninguna venta ni configuración se perderá, pero las operaciones en curso se interrumpirán brevemente."
        confirmText="Reiniciar sistema"
        cancelText="Cancelar"
        variant="primary"
        icon={<Power size={20} />}
      />
    </div>
  );
}
