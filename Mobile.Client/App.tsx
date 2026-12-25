import { useEffect, useState, type ComponentProps } from 'react';
import { Modal, Pressable, SafeAreaView, ScrollView, StyleSheet, Text, View } from 'react-native';
import { StatusBar } from 'expo-status-bar';
import { Feather } from '@expo/vector-icons';
import { useApp, ServicesProvider } from './src/state/services';
import { useSync } from './src/state/useSync';
import { PairingScreen } from './src/ui/screens/PairingScreen';
import { PinScreen } from './src/ui/screens/PinScreen';
import { OnlineLoginScreen } from './src/ui/screens/OnlineLoginScreen';
import { CatalogScreen } from './src/ui/screens/CatalogScreen';
import { SaleScreen } from './src/ui/screens/SaleScreen';
import { HistoryScreen } from './src/ui/screens/HistoryScreen';
import { DocumentsScreen } from './src/ui/screens/DocumentsScreen';
import { SyncScreen } from './src/ui/screens/SyncScreen';
import { AuditScreen } from './src/ui/screens/AuditScreen';
import { CreditScreen } from './src/ui/screens/CreditScreen';
import { Button, Card, Screen, Subtitle, Title } from './src/ui/components';
import { theme } from './src/ui/theme';
import { canManageCatalog, canViewAudit, canViewCredit, type StoredUser } from './src/auth/session';
import type { Product } from './src/db/store';

export default function App() {
  return (
    <ServicesProvider>
      <StatusBar style="dark" />
      <Root />
    </ServicesProvider>
  );
}

function Root() {
  const { session, reloadSession, previewMode } = useApp();
  const [unlocked, setUnlocked] = useState(false);

  useEffect(() => {
    const timer = setInterval(() => {
      void reloadSession();
    }, 60_000);
    return () => clearInterval(timer);
  }, [reloadSession]);

  useEffect(() => {
    if (unlocked && (session.windowExpired || session.revoked || !session.paired)) {
      setUnlocked(false);
    }
  }, [unlocked, session.windowExpired, session.revoked, session.paired]);

  // Web review preview (?preview=1): open straight into the shell so the UI can be explored
  // without pairing, login or PIN setup; the seeded demo session is only for display.
  if (previewMode) return <MainApp />;

  if (!session.paired) return <PairingScreen />;
  if (!session.hasPin) {
    return (
      <SafeAreaView style={styles.safe}>
        <PinScreen mode="setup" onDone={() => setUnlocked(true)} />
      </SafeAreaView>
    );
  }
  if (session.revoked) return <RevokedScreen />;
  if (!unlocked) {
    return (
      <SafeAreaView style={styles.safe}>
        {session.windowExpired ? (
          <OnlineLoginScreen onDone={() => setUnlocked(true)} />
        ) : (
          <PinScreen mode="unlock" onDone={() => setUnlocked(true)} />
        )}
      </SafeAreaView>
    );
  }
  return <MainApp />;
}

function RevokedScreen() {
  const { auth, reloadSession, session } = useApp();
  return (
    <SafeAreaView style={styles.safe}>
      <Screen>
        <View style={styles.revokedHero}>
          <Title>Dispositivo revocado</Title>
          <Subtitle>
            El hub revocó el acceso de este teléfono ({session.deviceId?.slice(0, 18)}…). Para volver a operar,
            vincúlelo con un código nuevo.
          </Subtitle>
        </View>
        <Card>
          <Button
            title="Vincular de nuevo"
            variant="danger"
            onPress={async () => {
              await auth.clearCredentials();
              await reloadSession();
            }}
          />
        </Card>
      </Screen>
    </SafeAreaView>
  );
}

type Tab = 'catalog' | 'sale' | 'history' | 'audit' | 'credit' | 'documents' | 'sync';
type FeatherName = ComponentProps<typeof Feather>['name'];

interface NavItem {
  id: Tab;
  label: string;
  icon: FeatherName;
  adminOnly?: boolean;
}

const NAV_SECTIONS: Array<{ label: string; items: NavItem[] }> = [
  {
    label: 'PRINCIPAL',
    items: [
      { id: 'sale', label: 'Punto de Venta', icon: 'shopping-cart' },
      { id: 'history', label: 'Historial de Ventas', icon: 'clock' },
      { id: 'credit', label: 'Cuentas por Cobrar', icon: 'credit-card' },
    ],
  },
  {
    label: 'ANÁLISIS',
    items: [
      { id: 'audit', label: 'Auditoría', icon: 'clipboard', adminOnly: true },
    ],
  },
  {
    label: 'INVENTARIO',
    items: [
      { id: 'catalog', label: 'Catálogo de Productos', icon: 'package' },
      { id: 'documents', label: 'Facturas y precios', icon: 'file-text', adminOnly: true },
    ],
  },
  {
    label: 'SISTEMA',
    items: [{ id: 'sync', label: 'Sincronización', icon: 'refresh-cw' }],
  },
];

function roleLabel(user: StoredUser | null): string {
  if (user?.role === 3) return 'Administrador';
  if (user?.role === 2) return 'Gerente';
  if (user?.role === 1) return 'Cajero';
  return 'Usuario';
}

function sectionLabel(tab: Tab): string {
  for (const section of NAV_SECTIONS) {
    const item = section.items.find((candidate) => candidate.id === tab);
    if (item) return item.label;
  }
  return 'CommandCenter POS';
}

function MainApp() {
  const { auth, reloadSession, session } = useApp();
  const sync = useSync();
  const [tab, setTab] = useState<Tab>('catalog');
  const [seed, setSeed] = useState<Product | null>(null);
  const [onlineLogin, setOnlineLogin] = useState(false);
  const [menuOpen, setMenuOpen] = useState(false);
  const canManage = canManageCatalog(session.user);
  const canAudit = canViewAudit(session.user);
  const canCredit = canViewCredit(session.user);

  const go = (next: Tab) => {
    setTab(next);
    setMenuOpen(false);
  };

  const unpair = async () => {
    await auth.clearCredentials();
    await reloadSession();
    setTab('catalog');
  };

  if (onlineLogin) {
    return (
      <SafeAreaView style={styles.safe}>
        <OnlineLoginScreen
          onDone={() => {
            setOnlineLogin(false);
            void sync.syncNow();
          }}
        />
      </SafeAreaView>
    );
  }

  return (
    <SafeAreaView style={styles.safe}>
      <View style={styles.topBar}>
        <Pressable
          style={styles.menuButton}
          onPress={() => setMenuOpen(true)}
          accessibilityRole="button"
          accessibilityLabel="Abrir menú"
        >
          <Feather name="menu" size={20} color={theme.colors.text} />
        </Pressable>
        <View style={styles.topBarText}>
          <Text style={styles.topBarTitle} numberOfLines={1}>
            {sectionLabel(tab)}
          </Text>
          <Text style={styles.topBarSubtitle} numberOfLines={1}>
            {`${session.user?.name ?? 'Usuario'} · ${session.hubUrl ?? ''}`}
          </Text>
        </View>
        <Pressable
          onPress={() => go('sync')}
          accessibilityRole="button"
          style={styles.syncShortcut}
        >
          {sync.error ? <View style={styles.dot} /> : null}
          <Text style={styles.bannerLink}>
            {sync.syncing ? 'Sincronizando…' : sync.error ? 'Sync con error' : 'Sync'}
          </Text>
        </Pressable>
      </View>

      <View style={styles.content}>
        {tab === 'catalog' ? (
          <CatalogScreen
            onSell={(product) => {
              setSeed(product);
              setTab('sale');
            }}
            onGoSync={() => setTab('sync')}
          />
        ) : null}
        {tab === 'sale' ? (
          <SaleScreen
            seed={seed}
            onSeedConsumed={() => setSeed(null)}
            onGoSync={() => setTab('sync')}
            onSaleCompleted={() => void sync.syncNow(true)}
          />
        ) : null}
        {tab === 'history' ? <HistoryScreen onGoSync={() => setTab('sync')} /> : null}
        {tab === 'audit' && canAudit ? <AuditScreen /> : null}
        {tab === 'credit' && canCredit ? <CreditScreen /> : null}
        {tab === 'documents' && canManage ? (
          <DocumentsScreen onGoSync={() => setTab('sync')} />
        ) : null}
        {tab === 'sync' ? (
          <SyncScreen
            sync={sync}
            onOnlineLogin={() => setOnlineLogin(true)}
            onUnpair={() => void unpair()}
          />
        ) : null}
      </View>

      <Modal visible={menuOpen} transparent animationType="fade" onRequestClose={() => setMenuOpen(false)}>
        <View style={styles.drawerOverlay}>
          <View style={styles.drawer}>
            <View style={styles.drawerHeader}>
              <View style={styles.drawerBrandBadge}>
                <Feather name="shopping-cart" size={16} color="#ffffff" />
              </View>
              <View style={styles.flex}>
                <Text style={styles.drawerBrand}>CommandCenter POS</Text>
                <Text style={styles.drawerBrandSub}>{`${roleLabel(session.user)} · Sistema POS`}</Text>
              </View>
              <Pressable
                onPress={() => setMenuOpen(false)}
                accessibilityRole="button"
                accessibilityLabel="Cerrar menú"
                style={styles.drawerCloseButton}
              >
                <Feather name="x" size={20} color={theme.colors.muted} />
              </Pressable>
            </View>

            <ScrollView style={styles.drawerNav} contentContainerStyle={styles.drawerNavContent}>
              {NAV_SECTIONS.map((section) => {
                const items = section.items.filter((item) => {
                  if (item.id === 'credit' && !canCredit) return false;
                  return !item.adminOnly || canManage;
                });
                if (items.length === 0) return null;
                return (
                  <View key={section.label} style={styles.navSection}>
                    <Text style={styles.navSectionLabel}>{section.label}</Text>
                    {items.map((item) => {
                      const active = tab === item.id;
                      return (
                        <Pressable
                          key={item.id}
                          onPress={() => go(item.id)}
                          accessibilityRole="button"
                          accessibilityState={{ selected: active }}
                          style={[styles.navItem, active && styles.navItemActive]}
                        >
                          <Feather
                            name={item.icon}
                            size={18}
                            color={active ? '#ffffff' : theme.colors.text}
                          />
                          <Text style={[styles.navItemLabel, active && styles.navItemLabelActive]}>
                            {item.label}
                          </Text>
                        </Pressable>
                      );
                    })}
                  </View>
                );
              })}
            </ScrollView>

            <View style={styles.drawerFooter}>
              <View style={styles.drawerUserIcon}>
                <Feather name="user" size={14} color={theme.colors.muted} />
              </View>
              <View style={styles.flex}>
                <Text style={styles.drawerUserName}>{session.user?.name ?? 'Sin sesión'}</Text>
                <Text style={styles.drawerUserMeta}>{roleLabel(session.user)}</Text>
              </View>
            </View>
          </View>
          <Pressable
            style={styles.drawerBackdrop}
            onPress={() => setMenuOpen(false)}
            accessibilityRole="button"
            accessibilityLabel="Cerrar menú"
          />
        </View>
      </Modal>
    </SafeAreaView>
  );
}

const styles = StyleSheet.create({
  safe: { flex: 1, backgroundColor: theme.colors.bg },
  flex: { flex: 1 },
  content: { flex: 1 },
  topBar: {
    flexDirection: 'row',
    alignItems: 'center',
    gap: 10,
    paddingHorizontal: 12,
    paddingVertical: 8,
    backgroundColor: theme.colors.surface,
    borderBottomWidth: 1,
    borderBottomColor: theme.colors.border,
  },
  menuButton: {
    width: 38,
    height: 38,
    borderRadius: theme.radius.sm,
    borderWidth: 1,
    borderColor: theme.colors.border,
    alignItems: 'center',
    justifyContent: 'center',
    backgroundColor: theme.colors.surface,
  },
  topBarText: { flex: 1, minWidth: 0 },
  topBarTitle: { fontSize: 15, fontWeight: '800', color: theme.colors.text },
  topBarSubtitle: { fontSize: 11, color: theme.colors.muted },
  syncShortcut: { flexDirection: 'row', alignItems: 'center', gap: 4, paddingVertical: 6 },
  bannerLink: { fontSize: 12, fontWeight: '700', color: theme.colors.primary },
  dot: { width: 6, height: 6, borderRadius: 3, backgroundColor: theme.colors.danger },
  revokedHero: { gap: 6, paddingVertical: 12 },

  drawerOverlay: { flex: 1, flexDirection: 'row', backgroundColor: 'rgba(15,23,42,0.45)' },
  drawer: {
    width: 292,
    maxWidth: '84%',
    backgroundColor: theme.colors.navBg,
    borderRightWidth: 1,
    borderRightColor: theme.colors.navBorder,
  },
  drawerBackdrop: { flex: 1 },
  drawerHeader: {
    flexDirection: 'row',
    alignItems: 'center',
    gap: 10,
    paddingHorizontal: 16,
    paddingVertical: 14,
    borderBottomWidth: 1,
    borderBottomColor: theme.colors.navBorder,
  },
  drawerBrandBadge: {
    width: 34,
    height: 34,
    borderRadius: 17,
    backgroundColor: theme.colors.primary,
    alignItems: 'center',
    justifyContent: 'center',
  },
  drawerBrand: { fontSize: 16, fontWeight: '800', color: theme.colors.primary },
  drawerBrandSub: { fontSize: 11, color: theme.colors.muted, marginTop: 1 },
  drawerCloseButton: { padding: 4 },
  drawerNav: { flex: 1 },
  drawerNavContent: { paddingVertical: 8 },
  navSection: { marginBottom: 10 },
  navSectionLabel: {
    paddingHorizontal: 16,
    paddingTop: 6,
    paddingBottom: 4,
    fontSize: 10,
    fontWeight: '700',
    letterSpacing: 0.8,
    color: theme.colors.muted,
  },
  navItem: {
    flexDirection: 'row',
    alignItems: 'center',
    gap: 12,
    marginHorizontal: 8,
    marginVertical: 1,
    paddingHorizontal: 12,
    paddingVertical: 11,
    borderRadius: theme.radius.sm,
  },
  navItemActive: { backgroundColor: theme.colors.navActive },
  navItemLabel: { fontSize: 14, fontWeight: '600', color: theme.colors.text },
  navItemLabelActive: { color: '#ffffff', fontWeight: '700' },
  drawerFooter: {
    flexDirection: 'row',
    alignItems: 'center',
    gap: 10,
    paddingHorizontal: 16,
    paddingVertical: 12,
    borderTopWidth: 1,
    borderTopColor: theme.colors.navBorder,
  },
  drawerUserIcon: {
    width: 28,
    height: 28,
    borderRadius: 14,
    backgroundColor: theme.colors.chip,
    alignItems: 'center',
    justifyContent: 'center',
  },
  drawerUserName: { fontSize: 13, fontWeight: '700', color: theme.colors.text },
  drawerUserMeta: { fontSize: 11, color: theme.colors.muted },
});
