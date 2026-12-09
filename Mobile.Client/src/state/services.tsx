import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { ActivityIndicator, StyleSheet, Text, View } from 'react-native';
import { HubApi } from '../api/client';
import { expoSecureStorage } from '../auth/expoSecureStorage';
import { AuthService, type AuthSnapshot } from '../auth/session';
import { openExpoSqliteDriver } from '../db/expoDriver';
import { LocalStore } from '../db/store';
import { expoRandomBytes } from '../runtime/random';

interface AppServices {
  store: LocalStore;
  auth: AuthService;
  session: AuthSnapshot;
  api: HubApi | null;
  dataVersion: number;
  refreshData: () => void;
  reloadSession: () => Promise<void>;
  setSession: (session: AuthSnapshot) => void;
}

const ServicesContext = createContext<AppServices | null>(null);

export function ServicesProvider({ children }: { children: ReactNode }) {
  const [services, setServices] = useState<{ store: LocalStore; auth: AuthService } | null>(null);
  const [session, setSession] = useState<AuthSnapshot | null>(null);
  const [dataVersion, setDataVersion] = useState(0);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    (async () => {
      try {
        const driver = await openExpoSqliteDriver();
        const store = new LocalStore(driver, expoRandomBytes, () => new Date());
        await store.initialize();
        const auth = new AuthService(expoSecureStorage, expoRandomBytes);
        const snapshot = await auth.load();
        if (!cancelled) {
          setServices({ store, auth });
          setSession(snapshot);
        }
      } catch (bootstrapError) {
        if (!cancelled) {
          setError(bootstrapError instanceof Error ? bootstrapError.message : 'No se pudo abrir el almacén local.');
        }
      }
    })();
    return () => {
      cancelled = true;
    };
  }, []);

  const reloadSession = useCallback(async () => {
    if (!services) return;
    setSession(await services.auth.load());
  }, [services]);

  const refreshData = useCallback(() => setDataVersion((version) => version + 1), []);

  const api = useMemo(
    () => (session?.hubUrl && session.token ? new HubApi(session.hubUrl, session.token) : null),
    [session?.hubUrl, session?.token],
  );

  const value = useMemo<AppServices | null>(() => {
    if (!services || !session) return null;
    return {
      store: services.store,
      auth: services.auth,
      session,
      api,
      dataVersion,
      refreshData,
      reloadSession,
      setSession,
    };
  }, [services, session, api, dataVersion, refreshData, reloadSession]);

  if (error) {
    return <BootstrapError message={error} />;
  }
  if (!value) {
    return <BootstrapLoading />;
  }
  return <ServicesContext.Provider value={value}>{children}</ServicesContext.Provider>;
}

export function useApp(): AppServices {
  const context = useContext(ServicesContext);
  if (!context) throw new Error('useApp debe usarse dentro de ServicesProvider.');
  return context;
}

function BootstrapLoading() {
  return (
    <View style={styles.center}>
      <ActivityIndicator size="large" color="#1d4ed8" />
      <Text style={styles.text}>Preparando el almacén local…</Text>
    </View>
  );
}

function BootstrapError({ message }: { message: string }) {
  return (
    <View style={styles.center}>
      <Text style={styles.title}>No se pudo iniciar la app</Text>
      <Text style={styles.text}>{message}</Text>
    </View>
  );
}

const styles = StyleSheet.create({
  center: { flex: 1, alignItems: 'center', justifyContent: 'center', padding: 24, backgroundColor: '#f5f7fb' },
  title: { fontSize: 18, fontWeight: '700', color: '#0f172a', marginBottom: 8 },
  text: { marginTop: 12, color: '#475569', textAlign: 'center' },
});
