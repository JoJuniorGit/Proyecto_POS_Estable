import { useCallback, useEffect, useState } from 'react';
import { Pressable, StyleSheet, Text, View } from 'react-native';
import type { LocalSaleDetail, LocalSaleSummary } from '../../db/store';
import { venezuelaDate } from '../../domain/businessDay';
import { formatBs, formatQty, formatUsd } from '../../domain/money';
import { useApp } from '../../state/services';
import { Button, Card, Field, ModalSheet, Pill, Row, Screen, Subtitle, Title } from '../components';
import { theme } from '../theme';

export function HistoryScreen({ onGoSync }: { onGoSync: () => void }) {
  const { store, dataVersion } = useApp();
  const [sales, setSales] = useState<LocalSaleSummary[]>([]);
  const [businessDay, setBusinessDay] = useState('');
  const [search, setSearch] = useState('');
  const [detail, setDetail] = useState<LocalSaleDetail | null>(null);

  const load = useCallback(async () => {
    const rows = await store.getLocalSales({
      businessDay: businessDay || null,
      search,
      limit: 200,
    });
    setSales(rows);
  }, [store, businessDay, search]);

  useEffect(() => {
    void load();
  }, [load, dataVersion]);

  return (
    <Screen>
      <View style={styles.header}>
        <View style={styles.headerText}>
          <Title>Historial</Title>
          <Subtitle>{sales.length} ventas locales · día de negocio</Subtitle>
        </View>
        <Button title="Sincronizar" variant="secondary" small onPress={onGoSync} />
      </View>

      <Field
        label="Día de negocio (yyyy-mm-dd)"
        value={businessDay}
        onChangeText={setBusinessDay}
        placeholder="Todos"
        autoCapitalize="none"
      />
      <Row gap={6}>
        <Button
          title="Hoy"
          small
          variant="secondary"
          onPress={() => setBusinessDay(venezuelaDate(new Date()))}
        />
        <Button title="Todos" small variant="secondary" onPress={() => setBusinessDay('')} />
      </Row>
      <Field label="Buscar" placeholder="Cliente, cédula o producto" value={search} onChangeText={setSearch} />

      {sales.length === 0 ? (
        <Card>
          <Text style={styles.emptyTitle}>Sin ventas locales</Text>
          <Text style={styles.note}>
            Las ventas cobradas sin internet aparecen aquí como pendientes hasta que el hub las confirme.
          </Text>
        </Card>
      ) : null}

      {sales.map((sale) => (
        <Pressable key={sale.localId} onPress={() => void store.getLocalSale(sale.localId).then(setDetail)}>
          <Card>
            <Row style={styles.saleHead}>
              <View style={styles.flex}>
                <Text style={styles.saleTitle}>{sale.invoiceNumber ? `Venta #${sale.invoiceNumber}` : 'Venta sin número'}</Text>
                <Text style={styles.meta}>
                  {sale.businessDay} · {new Date(sale.occurredAtUtc).toLocaleString()}
                </Text>
                <Text style={styles.meta}>
                  {sale.customerName ?? 'Cliente General'} · tasa {sale.appliedRate}
                </Text>
              </View>
              <StatusPill status={sale.status} />
            </Row>
            <Row style={styles.saleTotals}>
              <Text style={styles.total}>{formatUsd(sale.totalUsd)}</Text>
              <Text style={styles.totalBs}>{formatBs(sale.totalBsS)}</Text>
            </Row>
            {sale.conflictReason ? <Text style={styles.conflict}>{sale.conflictReason}</Text> : null}
          </Card>
        </Pressable>
      ))}

      <ModalSheet visible={detail !== null} title="Detalle de venta" onClose={() => setDetail(null)}>
        {detail ? (
          <>
            <Row style={styles.saleHead}>
              <View style={styles.flex}>
                <Text style={styles.saleTitle}>{detail.invoiceNumber ? `Venta #${detail.invoiceNumber}` : 'Venta local'}</Text>
                <Text style={styles.meta}>{detail.businessDay} · {new Date(detail.occurredAtUtc).toLocaleString()}</Text>
              </View>
              <StatusPill status={detail.status} />
            </Row>
            <Text style={styles.meta}>Tasa aplicada: {detail.appliedRate}</Text>
            {detail.conflictReason ? <Text style={styles.conflict}>{detail.conflictReason}</Text> : null}
            <Text style={styles.sectionTitle}>Productos</Text>
            {detail.items.map((item, index) => (
              <Row key={`${item.productSyncId}-${index}`} style={styles.detailRow}>
                <View style={styles.flex}>
                  <Text style={styles.itemName}>{item.productName}</Text>
                  <Text style={styles.meta}>
                    {formatQty(item.quantity)} × {formatUsd(item.unitPrice)} · {formatBs(item.unitPriceBsS)}
                  </Text>
                </View>
                <Text style={styles.itemSubtotal}>{formatUsd(item.subtotal)}</Text>
              </Row>
            ))}
            <Text style={styles.sectionTitle}>Pagos</Text>
            {detail.payments.map((payment, index) => (
              <Row key={`${payment.paymentMethodName}-${index}`} style={styles.detailRow}>
                <Text style={styles.itemName}>{payment.paymentMethodName}</Text>
                <Text style={styles.meta}>
                  {payment.currencyCode === 'USD' ? formatUsd(payment.amount) : formatBs(payment.amountBsS)}
                  {payment.referenceNumber ? ` · ${payment.referenceNumber}` : ''}
                </Text>
              </Row>
            ))}
            <Row style={styles.saleTotals}>
              <Text style={styles.total}>{formatUsd(detail.totalUsd)}</Text>
              <Text style={styles.totalBs}>{formatBs(detail.totalBsS)}</Text>
            </Row>
            <Text style={styles.meta}>Pagado en Bs.S: {formatBs(detail.finalPaidAmountBsS)}</Text>
          </>
        ) : null}
      </ModalSheet>
    </Screen>
  );
}

function StatusPill({ status }: { status: string }) {
  if (status === 'confirmed') return <Pill label="Confirmada" tone="success" />;
  if (status === 'quarantined') return <Pill label="Cuarentena" tone="danger" />;
  return <Pill label="Pendiente" tone="warning" />;
}

const styles = StyleSheet.create({
  header: { flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between', gap: 12 },
  headerText: { flex: 1 },
  flex: { flex: 1 },
  emptyTitle: { fontWeight: '700', color: theme.colors.text },
  note: { fontSize: 12, color: theme.colors.muted, lineHeight: 17 },
  saleHead: { justifyContent: 'space-between', alignItems: 'flex-start', gap: 8 },
  saleTitle: { fontSize: 15, fontWeight: '700', color: theme.colors.text },
  meta: { fontSize: 11, color: theme.colors.muted },
  saleTotals: { justifyContent: 'space-between' },
  total: { fontSize: 17, fontWeight: '800', color: theme.colors.primary },
  totalBs: { fontSize: 13, color: theme.colors.muted },
  conflict: { fontSize: 11, color: theme.colors.danger },
  sectionTitle: { fontSize: 12, fontWeight: '800', color: theme.colors.muted, textTransform: 'uppercase' },
  detailRow: { justifyContent: 'space-between', gap: 8 },
  itemName: { fontSize: 13, fontWeight: '600', color: theme.colors.text },
  itemSubtotal: { fontSize: 13, fontWeight: '700', color: theme.colors.text },
});
