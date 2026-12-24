import { useCallback, useEffect, useRef, useState } from 'react';
import { ActivityIndicator, Pressable, StyleSheet, Text, View } from 'react-native';
import { Feather } from '@expo/vector-icons';
import { useApp } from '../../state/services';
import { formatBs, formatUsd } from '../../domain/money';
import {
  auditClosureLabel,
  auditClosureSummary,
  auditPaymentDisplay,
  formatAuditBusinessDay,
  formatAuditDate,
  normalizeSalesAudit,
  type AuditGroup,
  type SalesAuditView,
} from '../../domain/salesAudit';
import { Button, Card, ModalSheet, Pill, Row, Screen, Subtitle, Title } from '../components';
import { theme } from '../theme';

export function AuditScreen() {
  const { api } = useApp();
  const [view, setView] = useState<SalesAuditView>(() => normalizeSalesAudit(null));
  const [selectedId, setSelectedId] = useState<number | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [selectorOpen, setSelectorOpen] = useState(false);
  const requestRef = useRef(0);
  const selectedIdRef = useRef<number | null>(null);

  const load = useCallback(async (closureId: number | null) => {
    const requestId = ++requestRef.current;
    if (!api) {
      setLoading(false);
      setError('Sin conexión con el hub: la Auditoría requiere conexión para consultar las cajas cerradas.');
      return;
    }

    setLoading(true);
    setError(null);
    try {
      const data = await api.getSalesAudit(closureId);
      if (requestRef.current !== requestId) return;
      const normalized = normalizeSalesAudit(data);
      selectedIdRef.current = normalized.selectedClosure?.id ?? null;
      setSelectedId(normalized.selectedClosure?.id ?? null);
      setView(normalized);
    } catch (err) {
      if (requestRef.current !== requestId) return;
      setError(err instanceof Error ? err.message : 'No se pudo cargar la Auditoría.');
    } finally {
      if (requestRef.current === requestId) setLoading(false);
    }
  }, [api]);

  useEffect(() => {
    void load(null);
    return () => {
      requestRef.current += 1;
    };
  }, [load]);

  const selectClosure = (closureId: number) => {
    setSelectorOpen(false);
    selectedIdRef.current = closureId;
    setSelectedId(closureId);
    void load(closureId);
  };

  const selectedClosure = view.selectedClosure;

  return (
    <Screen>
      <View style={styles.header}>
        <View style={styles.flex}>
          <Title>Auditoría</Title>
          <Subtitle>Ventas de la última caja cerrada por medio de pago</Subtitle>
        </View>
        <Button
          title="Actualizar"
          variant="secondary"
          small
          onPress={() => void load(selectedIdRef.current)}
        />
      </View>

      <Pressable
        style={styles.selector}
        onPress={() => setSelectorOpen(true)}
        accessibilityRole="button"
        accessibilityLabel="Seleccionar caja cerrada"
      >
        <Text style={styles.selectorLabel}>Caja cerrada</Text>
        <View style={styles.selectorRow}>
          <Feather name="calendar" size={16} color={theme.colors.primary} />
          <Text style={styles.selectorValue} numberOfLines={1}>
            {selectedClosure ? auditClosureSummary(selectedClosure) : 'Sin caja cerrada seleccionada'}
          </Text>
          <Feather name="chevron-down" size={16} color={theme.colors.muted} />
        </View>
      </Pressable>

      {loading ? (
        <Row gap={8}>
          <ActivityIndicator size="small" color={theme.colors.primary} />
          <Text style={styles.meta}>Cargando pagos de la caja…</Text>
        </Row>
      ) : null}

      {error ? (
        <Card>
          <Text style={styles.error}>{error}</Text>
          <Button title="Reintentar" variant="secondary" onPress={() => void load(selectedIdRef.current)} />
        </Card>
      ) : null}

      {!loading && !error && view.closures.length === 0 ? (
        <Card>
          <Text style={styles.emptyTitle}>No hay cajas cerradas registradas</Text>
          <Text style={styles.meta}>Cierre una caja para revisar sus ventas por medio de pago.</Text>
        </Card>
      ) : null}

      {view.closures.length > 0
        ? view.groups.map((group) => <AuditGroupCard key={group.key} group={group} />)
        : null}

      <ModalSheet
        visible={selectorOpen}
        title="Caja cerrada"
        onClose={() => setSelectorOpen(false)}
      >
        {view.closures.length === 0 ? (
          <Text style={styles.meta}>No hay cajas cerradas registradas.</Text>
        ) : null}
        {view.closures.map((closure) => {
          const active = closure.id === selectedId;
          return (
            <Pressable
              key={closure.id}
              onPress={() => selectClosure(closure.id)}
              accessibilityRole="button"
              accessibilityState={{ selected: active }}
              style={[styles.option, active && styles.optionActive]}
            >
              <Text style={styles.optionTitle}>{auditClosureLabel(closure)}</Text>
              <Text style={styles.meta}>
                {`Día de caja ${formatAuditBusinessDay(closure.businessDay)} · Cerrada ${formatAuditDate(closure.closedAtUtc)}`}
              </Text>
            </Pressable>
          );
        })}
      </ModalSheet>
    </Screen>
  );
}

function AuditGroupCard({ group }: { group: AuditGroup }) {
  return (
    <Card>
      <Row style={styles.groupHead}>
        <View style={styles.flex}>
          <Text style={styles.groupTitle}>{group.label}</Text>
          <Text style={styles.meta}>{group.count === 1 ? '1 pago' : `${group.count} pagos`}</Text>
        </View>
        <View style={styles.groupTotals}>
          <Text style={styles.groupTotalBs}>{formatBs(group.totalAmountBsS)}</Text>
          <Text style={styles.meta}>{formatUsd(group.totalAmountUsd)}</Text>
        </View>
      </Row>

      {group.items.length === 0 ? (
        <Text style={styles.emptyGroup}>Sin pagos en esta caja.</Text>
      ) : (
        group.items.map((item) => (
          <View key={item.key} style={styles.item}>
            <Row style={styles.itemTop}>
              <Text style={styles.itemSale} numberOfLines={1}>{auditPaymentDisplay(item)}</Text>
              <Text style={styles.itemBs}>{formatBs(item.amountBsS)}</Text>
            </Row>
            <Text style={styles.meta}>{formatAuditDate(item.paymentDateUtc)}</Text>
            <Text style={styles.customer} numberOfLines={1}>{item.customerName}</Text>
            <Row style={styles.itemTop}>
              <Text style={styles.meta} numberOfLines={1}>{item.paymentMethodName}</Text>
              <Text style={styles.meta}>{formatUsd(item.amountUsd)}</Text>
            </Row>
            <Row style={styles.itemTop}>
              <Text style={styles.meta} numberOfLines={1}>
                {`Ref: ${item.referenceNumber ?? 'Sin referencia'}`}
              </Text>
              {item.isCashAdvance ? <Pill label="Adelanto" tone="warning" /> : null}
            </Row>
          </View>
        ))
      )}
    </Card>
  );
}

const styles = StyleSheet.create({
  header: { flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between', gap: 12 },
  flex: { flex: 1 },
  selector: {
    backgroundColor: theme.colors.surface,
    borderWidth: 1,
    borderColor: theme.colors.border,
    borderRadius: theme.radius.md,
    paddingHorizontal: 14,
    paddingVertical: 10,
    gap: 4,
  },
  selectorLabel: { fontSize: 11, fontWeight: '700', color: theme.colors.muted, textTransform: 'uppercase' },
  selectorRow: { flexDirection: 'row', alignItems: 'center', gap: 8 },
  selectorValue: { flex: 1, fontSize: 14, fontWeight: '700', color: theme.colors.text },
  meta: { fontSize: 11, color: theme.colors.muted },
  error: { fontSize: 12, color: theme.colors.danger, lineHeight: 17 },
  emptyTitle: { fontSize: 14, fontWeight: '700', color: theme.colors.text },
  groupHead: { justifyContent: 'space-between', alignItems: 'flex-start', gap: 8 },
  groupTitle: { fontSize: 15, fontWeight: '800', color: theme.colors.text },
  groupTotals: { alignItems: 'flex-end', gap: 2 },
  groupTotalBs: { fontSize: 14, fontWeight: '800', color: theme.colors.primary },
  emptyGroup: { fontSize: 12, color: theme.colors.muted, textAlign: 'center', paddingVertical: 12 },
  item: {
    borderTopWidth: 1,
    borderTopColor: theme.colors.border,
    paddingTop: 8,
    gap: 3,
  },
  itemTop: { justifyContent: 'space-between', alignItems: 'baseline', gap: 8 },
  itemSale: { flex: 1, fontSize: 13, fontWeight: '700', color: theme.colors.text },
  itemBs: { fontSize: 13, fontWeight: '800', color: theme.colors.text },
  customer: { fontSize: 12, color: theme.colors.text },
  option: {
    borderWidth: 1,
    borderColor: theme.colors.border,
    borderRadius: theme.radius.md,
    paddingHorizontal: 12,
    paddingVertical: 10,
    gap: 3,
    backgroundColor: theme.colors.surface,
  },
  optionActive: { borderColor: theme.colors.primary, backgroundColor: theme.colors.chip },
  optionTitle: { fontSize: 13, fontWeight: '700', color: theme.colors.text },
});
