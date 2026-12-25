import { useEffect, useState } from 'react';
import { Pressable, StyleSheet, Text, View } from 'react-native';
import type { CreditFrequentDebtorDto, CreditReceivableItemDto, CustomerSummaryDto } from '../api/types';
import { debtConceptLabel, debtDocumentLabel, formatShortDate, isOpenReceivable } from '../domain/credit';
import { formatUsd } from '../domain/money';
import { useApp } from '../state/services';
import { Button, Card, Empty, Field, ModalSheet } from './components';
import { theme } from './theme';

export interface OnlineDebtLineInput {
  receivableId: number;
  label: string;
  amountUSD: string;
}

export interface OnlineDebtCustomer {
  id: number;
  name: string;
  cedulaOrRif?: string | null;
}

/**
 * 8.254 (S4/S7): elegir una deuda abierta del cliente y el monto (total o parcial) para
 * agregarla como línea cobrable de la venta en línea en la app móvil.
 */
export function DebtLineSheet({
  visible,
  onClose,
  onAdd,
}: {
  visible: boolean;
  onClose: () => void;
  onAdd: (line: OnlineDebtLineInput, customer: OnlineDebtCustomer) => void;
}) {
  const { api } = useApp();
  const [frequent, setFrequent] = useState<CreditFrequentDebtorDto[]>([]);
  const [customerQuery, setCustomerQuery] = useState('');
  const [customerResults, setCustomerResults] = useState<CustomerSummaryDto[]>([]);
  const [customer, setCustomer] = useState<OnlineDebtCustomer | null>(null);
  const [receivables, setReceivables] = useState<CreditReceivableItemDto[]>([]);
  const [selectedId, setSelectedId] = useState<number | null>(null);
  const [amount, setAmount] = useState('');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!visible) return;
    setFrequent([]);
    setCustomerQuery('');
    setCustomerResults([]);
    setCustomer(null);
    setReceivables([]);
    setSelectedId(null);
    setAmount('');
    setError(null);
    if (!api) {
      setError('Sin conexión con el hub: la deuda en línea requiere conexión.');
      return;
    }
    let cancelled = false;
    (async () => {
      try {
        const list = await api.getCreditReceivables({ page: 1, pageSize: 1 });
        if (!cancelled) setFrequent(list.frequentDebtors ?? []);
      } catch {
        if (!cancelled) setFrequent([]);
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [visible, api]);

  useEffect(() => {
    if (!visible || !api || customer) return undefined;
    const timer = setTimeout(async () => {
      try {
        const rows = await api.getCustomers(customerQuery);
        setCustomerResults((rows ?? []).filter((row) => !row.isDefault).slice(0, 8));
      } catch {
        setCustomerResults([]);
      }
    }, 250);
    return () => clearTimeout(timer);
  }, [visible, api, customerQuery, customer]);

  const selectCustomer = async (next: OnlineDebtCustomer) => {
    setCustomer(next);
    setCustomerResults([]);
    setCustomerQuery('');
    setReceivables([]);
    setSelectedId(null);
    setAmount('');
    setError(null);
    if (!api) return;
    setLoading(true);
    try {
      const book = await api.getCreditReceivables({ customerId: next.id, page: 1, pageSize: 200 });
      const open = (book.items ?? []).filter(isOpenReceivable);
      setReceivables(open);
      if (open.length === 0) {
        setError('El cliente no posee deudas abiertas con saldo pendiente.');
      } else {
        const first = open[0];
        const firstId = Number(first.receivableId);
        setSelectedId(firstId);
        setAmount(String(first.balanceUSD ?? ''));
      }
    } catch (loadError) {
      setError(loadError instanceof Error ? loadError.message : 'No se pudieron cargar las deudas del cliente.');
    } finally {
      setLoading(false);
    }
  };

  const selected = receivables.find((row) => Number(row.receivableId) === selectedId) ?? null;
  const parsedAmount = Number(amount.replace(',', '.'));
  const balance = Number(selected?.balanceUSD ?? 0);
  const amountInvalid = !selected
    || !Number.isFinite(parsedAmount)
    || parsedAmount <= 0
    || parsedAmount > balance + 0.005;

  const confirm = () => {
    if (!customer || !selected || amountInvalid) return;
    onAdd(
      {
        receivableId: Number(selected.receivableId),
        label: `${debtDocumentLabel(selected)} · ${debtConceptLabel(selected)}`,
        amountUSD: String(Math.round(parsedAmount * 10000) / 10000),
      },
      customer,
    );
    onClose();
  };

  return (
    <ModalSheet visible={visible} title="Agregar deuda a la venta" onClose={onClose}>
      {error ? <Text style={styles.error}>{error}</Text> : null}

      {!customer ? (
        <>
          {frequent.length > 0 ? (
            <View style={styles.section}>
              <Text style={styles.sectionTitle}>Deudores frecuentes</Text>
              <View style={styles.wrap}>
                {frequent.map((debtor) => (
                  <Pressable
                    key={String(debtor.customerId)}
                    style={styles.frequentChip}
                    onPress={() => void selectCustomer({
                      id: Number(debtor.customerId),
                      name: String(debtor.customerName ?? 'Cliente'),
                      cedulaOrRif: debtor.customerCedulaOrRif ?? null,
                    })}
                  >
                    <Text style={styles.frequentName}>{debtor.customerName}</Text>
                    <Text style={styles.meta}>
                      {`${formatUsd(Number(debtor.totalBalanceUSD ?? 0))} · ${Number(debtor.openCount ?? 0)} deuda(s)`}
                    </Text>
                  </Pressable>
                ))}
              </View>
            </View>
          ) : null}

          <Field
            label="Buscar cliente"
            placeholder="Nombre o cédula/RIF"
            value={customerQuery}
            onChangeText={setCustomerQuery}
          />
          {customerResults.map((row) => (
            <Pressable
              key={String(row.id)}
              style={styles.option}
              onPress={() => void selectCustomer({
                id: Number(row.id),
                name: String(row.name ?? `Cliente #${row.id}`),
                cedulaOrRif: row.cedulaOrRif ?? null,
              })}
            >
              <Text style={styles.optionTitle}>{row.name}</Text>
              <Text style={styles.meta}>{row.cedulaOrRif || '—'}</Text>
            </Pressable>
          ))}
        </>
      ) : (
        <>
          <Card>
            <View style={styles.customerRow}>
              <View style={styles.flex}>
                <Text style={styles.optionTitle}>{customer.name}</Text>
                <Text style={styles.meta}>{customer.cedulaOrRif || '—'}</Text>
              </View>
              <Button title="Cambiar" small variant="secondary" onPress={() => setCustomer(null)} />
            </View>
          </Card>

          {loading ? <Text style={styles.meta}>Cargando deudas abiertas...</Text> : null}

          {!loading && receivables.length > 0 ? (
            <View style={styles.section}>
              <Text style={styles.sectionTitle}>Deudas abiertas</Text>
              {receivables.map((row) => {
                const id = Number(row.receivableId);
                const active = id === selectedId;
                return (
                  <Pressable
                    key={id}
                    style={[styles.option, active && styles.optionActive]}
                    onPress={() => {
                      setSelectedId(id);
                      setAmount(String(row.balanceUSD ?? ''));
                    }}
                  >
                    <View style={styles.flex}>
                      <Text style={styles.optionTitle}>
                        {`${debtDocumentLabel(row)} · ${debtConceptLabel(row)}`}
                      </Text>
                      <Text style={styles.meta}>
                        {`Vence ${formatShortDate(row.dueDateUtc)} · ${row.isOverdue ? 'En mora' : row.status ?? ''}`}
                      </Text>
                    </View>
                    <Text style={styles.balance}>{formatUsd(Number(row.balanceUSD ?? 0))}</Text>
                  </Pressable>
                );
              })}
            </View>
          ) : null}

          {selected ? (
            <>
              <Field
                label="Monto a cobrar en esta venta (USD)"
                value={amount}
                onChangeText={setAmount}
                keyboardType="decimal-pad"
                hint={
                  amountInvalid
                    ? `Monto mayor a 0 y hasta ${formatUsd(balance)}.`
                    : parsedAmount >= balance - 0.005
                      ? 'Cobrará la deuda completa con esta venta.'
                      : `Saldo restante: ${formatUsd(Math.max(0, balance - parsedAmount))}`
                }
              />
              <Button title="Agregar al carrito" onPress={confirm} disabled={amountInvalid} />
            </>
          ) : null}
        </>
      )}

      <Button title="Cerrar" variant="secondary" onPress={onClose} />
    </ModalSheet>
  );
}

const styles = StyleSheet.create({
  flex: { flex: 1 },
  section: { gap: 6 },
  sectionTitle: { fontSize: 11, fontWeight: '800', color: theme.colors.muted, textTransform: 'uppercase' },
  wrap: { flexDirection: 'row', flexWrap: 'wrap', gap: 8 },
  frequentChip: {
    borderWidth: 1,
    borderColor: theme.colors.border,
    borderRadius: theme.radius.md,
    paddingHorizontal: 10,
    paddingVertical: 7,
    backgroundColor: theme.colors.surface,
  },
  frequentName: { fontSize: 13, fontWeight: '700', color: theme.colors.text },
  option: {
    flexDirection: 'row',
    alignItems: 'center',
    gap: 8,
    borderWidth: 1,
    borderColor: theme.colors.border,
    borderRadius: theme.radius.md,
    paddingHorizontal: 12,
    paddingVertical: 9,
    backgroundColor: theme.colors.surface,
  },
  optionActive: { borderColor: theme.colors.primary, backgroundColor: '#f5f3ff' },
  optionTitle: { fontSize: 13, fontWeight: '700', color: theme.colors.text },
  meta: { fontSize: 11, color: theme.colors.muted },
  balance: { fontSize: 14, fontWeight: '800', color: theme.colors.primary },
  customerRow: { flexDirection: 'row', alignItems: 'center', gap: 8 },
  error: { color: theme.colors.danger, fontSize: 12 },
});
