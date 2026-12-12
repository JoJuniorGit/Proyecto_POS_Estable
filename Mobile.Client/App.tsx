import { useEffect, useState } from 'react';
import { Pressable, SafeAreaView, StyleSheet, Text, View } from 'react-native';
import { StatusBar } from 'expo-status-bar';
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
import { Button, Card, Screen, Subtitle, Title } from './src/ui/components';
import { theme } from './src/ui/theme';
import { canManageCatalog } from './src/auth/session';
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
  const { session, reloadSession } = useApp();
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

type Tab = 'catalog' | 'sale' | 'history' | 'documents' | 'sync';

function MainApp() {
  const { auth, reloadSession, session } = useApp();
  const sync = useSync();
  const [tab, setTab] = useState<Tab>('catalog');
  const [seed, setSeed] = useState<Product | null>(null);
  const [onlineLogin, setOnlineLogin] = useState(false);
  const canManage = canManageCatalog(session.user);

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
      <View style={styles.banner}>
        <Text style={styles.bannerText}>
          {session.user?.name ?? 'Usuario'} · {session.hubUrl}
        </Text>
        <Pressable onPress={() => setTab('sync')}>
          <Text style={styles.bannerLink}>{sync.syncing ? 'Sincronizando…' : sync.error ? 'Sync con error' : 'Sync'}</Text>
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

      <View style={styles.tabBar}>
        {([
          ['catalog', 'Catálogo'],
          ['sale', 'Venta'],
          ['history', 'Historial'],
          ...(canManage ? ([['documents', 'Facturas']] as Array<[Tab, string]>) : []),
          ['sync', 'Sync'],
        ] as Array<[Tab, string]>).map(([key, label]) => (
          <Pressable key={key} style={styles.tabButton} onPress={() => setTab(key)}>
            <Text style={[styles.tabLabel, tab === key && styles.tabLabelActive]}>{label}</Text>
            {key === 'sync' && sync.error ? <View style={styles.dot} /> : null}
          </Pressable>
        ))}
      </View>
    </SafeAreaView>
  );
}

const styles = StyleSheet.create({
  safe: { flex: 1, backgroundColor: theme.colors.bg },
  content: { flex: 1 },
  banner: {
    flexDirection: 'row',
    alignItems: 'center',
    justifyContent: 'space-between',
    paddingHorizontal: 16,
    paddingVertical: 8,
    backgroundColor: theme.colors.surface,
    borderBottomWidth: 1,
    borderBottomColor: theme.colors.border,
    gap: 8,
  },
  bannerText: { flex: 1, fontSize: 11, color: theme.colors.muted },
  bannerLink: { fontSize: 12, fontWeight: '700', color: theme.colors.primary },
  tabBar: {
    flexDirection: 'row',
    backgroundColor: theme.colors.surface,
    borderTopWidth: 1,
    borderTopColor: theme.colors.border,
  },
  tabButton: { flex: 1, alignItems: 'center', paddingVertical: 12, gap: 2 },
  tabLabel: { fontSize: 13, fontWeight: '600', color: theme.colors.muted },
  tabLabelActive: { color: theme.colors.primary, fontWeight: '800' },
  dot: { width: 6, height: 6, borderRadius: 3, backgroundColor: theme.colors.danger },
  revokedHero: { gap: 6, paddingVertical: 12 },
});
