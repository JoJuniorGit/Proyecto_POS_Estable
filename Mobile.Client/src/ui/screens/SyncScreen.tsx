import { useCallback, useEffect, useState } from 'react';
import { Alert, StyleSheet, Text, TextInput, View } from 'react-native';
import type { MergeNotice, SyncStatus } from '../../db/store';
import { canManageCatalog } from '../../auth/session';
import { useApp } from '../../state/services';
import type { SyncController } from '../../state/useSync';
import { Button, Card, Divider, Pill, Row, Screen, Subtitle, Title } from '../components';
import { theme } from '../theme';

export function SyncScreen({
  sync,
  onOnlineLogin,
  onUnpair,
}: {
  sync: SyncController;
  onOnlineLogin: () => void;
  onUnpair: () => void;
}) {
  const { store, session, dataVersion, refreshData, auth, reloadSession } = useApp();
  const [status, setStatus] = useState<SyncStatus | null>(null);
  const [notices, setNotices] = useState<MergeNotice[]>([]);
  const [windowHours, setWindowHours] = useState(String(session.windowHours));
  const [windowMessage, setWindowMessage] = useState<string | null>(null);

  const load = useCallback(async () => {
    const [syncStatus, mergeNotices] = await Promise.all([store.getSyncStatus(), store.getMergeNotices()]);
    setStatus(syncStatus);
    setNotices(mergeNotices);
  }, [store]);

  useEffect(() => {
    void load();
  }, [load, dataVersion, sync.message, sync.error, sync.syncing]);

  const roleLabel = session.user
    ? { 1: 'Cajero', 2: 'Gerente', 3: 'Administrador', 4: 'Chofer' }[session.user.role as 1 | 2 | 3 | 4] ?? 'Usuario'
    : 'Sin usuario';

  return (
    <Screen>
      <View style={styles.header}>
        <View style={styles.flex}>
          <Title>Sincronización</Title>
          <Subtitle>{status?.lastSyncedAtUtc ? `Última: ${new Date(status.lastSyncedAtUtc).toLocaleString()}` : 'Sin sincronizar'}</Subtitle>
        </View>
        <Pill
          label={session.revoked ? 'Revocado' : sync.syncing ? 'Sincronizando' : status?.hasSnapshot ? 'Listo' : 'Sin snapshot'}
          tone={session.revoked ? 'danger' : status?.hasSnapshot ? 'success' : 'warning'}
        />
      </View>

      {sync.error ? <Card><Text style={styles.error}>{sync.error}</Text></Card> : null}
      {sync.message ? <Card><Text style={styles.success}>{sync.message}</Text></Card> : null}
      {session.revoked ? (
        <Card>
          <Text style={styles.error}>El hub revocó este dispositivo. La app no puede sincronizar ni renovar el token.</Text>
          <Button title="Vincular de nuevo" variant="danger" onPress={onUnpair} />
        </Card>
      ) : null}

      <Card>
        <Text style={styles.sectionTitle}>Estado local</Text>
        <StatusRow label="Snapshot completo" value={status?.hasSnapshot ? 'Sí' : 'No'} />
        <StatusRow label="Cursor de pull" value={String(status?.cursor ?? 0)} />
        <StatusRow label="Cambios pendientes" value={String(status?.pendingChanges ?? 0)} />
        <StatusRow label="Cambios con error" value={String(status?.failedChanges ?? 0)} />
        <StatusRow label="Ventas pendientes" value={String(status?.pendingSales ?? 0)} />
        <StatusRow label="Ventas en cuarentena" value={String(status?.quarantinedSales ?? 0)} />
        <StatusRow label="Avisos de merge" value={String(status?.mergeNotices ?? 0)} />
        {status?.lastError ? <Text style={styles.error}>Último error: {status.lastError}</Text> : null}
        <Row gap={8} wrap>
          <Button title="Sincronizar ahora" onPress={() => void sync.syncNow()} loading={sync.syncing} />
          <Button
            title="Reintentar fallidos"
            variant="secondary"
            onPress={async () => {
              await store.retryFailedOutbox();
              refreshData();
              void sync.syncNow();
            }}
          />
        </Row>
      </Card>

      <Card>
        <Text style={styles.sectionTitle}>Dispositivo</Text>
        <StatusRow label="Hub" value={session.hubUrl ?? '—'} />
        <StatusRow label="Device ID" value={session.deviceId ? `${session.deviceId.slice(0, 18)}…` : '—'} />
        <StatusRow label="Usuario" value={`${session.user?.name ?? '—'} (${roleLabel})`} />
        <StatusRow label="Ventana offline" value={`${session.windowHours} h`} />
        <StatusRow label="Último login online" value={session.lastOnlineLoginAtUtc ? new Date(session.lastOnlineLoginAtUtc).toLocaleString() : '—'} />
        <StatusRow label="Editar catálogo" value={canManageCatalog(session.user) ? 'Permitido' : 'Solo lectura'} />
        <Row gap={8}>
          <View style={styles.flex}>
            <Text style={styles.statusLabel}>Ventana offline (horas)</Text>
          </View>
          <View style={styles.windowInput}>
            <TextInput
              value={windowHours}
              onChangeText={setWindowHours}
              keyboardType="number-pad"
              style={styles.input}
              placeholder="72"
            />
          </View>
          <Button
            title="Guardar"
            small
            variant="secondary"
            onPress={async () => {
              try {
                await auth.setWindowHours(Number(windowHours));
                await reloadSession();
                setWindowMessage('Ventana actualizada.');
              } catch (error) {
                setWindowMessage(error instanceof Error ? error.message : 'Valor inválido.');
              }
            }}
          />
        </Row>
        {windowMessage ? <Text style={styles.note}>{windowMessage}</Text> : null}
        <Divider />
        <Row gap={8} wrap>
          <Button title="Iniciar sesión online" variant="secondary" onPress={onOnlineLogin} />
          <Button title="Desvincular" variant="danger" onPress={() => confirmUnpair(onUnpair)} />
        </Row>
      </Card>

      {notices.length > 0 ? (
        <Card>
          <Text style={styles.sectionTitle}>Productos fusionados por SKU</Text>
          {notices.map((notice) => (
            <Text key={notice.id} style={styles.notice}>
              {notice.sku ?? 'SKU'} · {notice.localSyncId.slice(0, 8)} → {notice.globalSyncId.slice(0, 8)}
            </Text>
          ))}
          <Button
            title="Aceptar avisos"
            variant="secondary"
            onPress={async () => {
              await store.acknowledgeMergeNotices();
              refreshData();
            }}
          />
        </Card>
      ) : null}

      <Text style={styles.note}>
        Push: primero productos, luego ventas y precios. Pull por cursor con idempotencia por clientChangeId.
        Los cortes de red se reintentan con backoff; un token vencido exige login online.
      </Text>
    </Screen>
  );
}

function StatusRow({ label, value }: { label: string; value: string }) {
  return (
    <Row style={styles.statusRow}>
      <Text style={styles.statusLabel}>{label}</Text>
      <Text style={styles.statusValue} numberOfLines={1}>
        {value}
      </Text>
    </Row>
  );
}

function confirmUnpair(onUnpair: () => void) {
  Alert.alert(
    'Desvincular dispositivo',
    'Se borrarán el token y el PIN locales. El catálogo y las ventas pendientes quedarán en este teléfono hasta que se vuelva a vincular. ¿Continuar?',
    [
      { text: 'Cancelar', style: 'cancel' },
      { text: 'Desvincular', style: 'destructive', onPress: onUnpair },
    ],
  );
}

const styles = StyleSheet.create({
  header: { flexDirection: 'row', alignItems: 'center', gap: 12 },
  flex: { flex: 1 },
  sectionTitle: { fontSize: 12, fontWeight: '800', color: theme.colors.muted, textTransform: 'uppercase' },
  statusRow: { justifyContent: 'space-between', gap: 12 },
  statusLabel: { fontSize: 12, color: theme.colors.muted, flex: 1 },
  statusValue: { fontSize: 12, color: theme.colors.text, fontWeight: '600', maxWidth: '60%' },
  windowInput: { width: 70 },
  input: {
    borderWidth: 1,
    borderColor: theme.colors.border,
    borderRadius: theme.radius.sm,
    paddingHorizontal: 8,
    paddingVertical: 6,
    color: theme.colors.text,
    textAlign: 'center',
  },
  error: { color: theme.colors.danger, fontSize: 13 },
  success: { color: theme.colors.success, fontSize: 13 },
  notice: { fontSize: 12, color: theme.colors.text },
  note: { fontSize: 11, color: theme.colors.muted, lineHeight: 17 },
});
