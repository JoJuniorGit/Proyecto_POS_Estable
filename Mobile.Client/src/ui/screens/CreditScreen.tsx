import { useCallback, useEffect, useRef, useState } from 'react';
import { Pressable, StyleSheet, Text, View } from 'react-native';
import type {
  CreateCreditDebtResultDto,
  CreditFrequentDebtorDto,
  CreditPaymentResultDto,
  CreditReceivableItemDto,
  CreditReceivablesListDto,
  CreditStatementDto,
  CustomerSummaryDto,
  PaymentMethodDto,
} from '../../api/types';
import { debtConceptLabel, debtDocumentLabel, formatShortDate, isCxCOnlyDebt, isOpenReceivable } from '../../domain/credit';
import { formatBs, formatUsd } from '../../domain/money';
import { useApp } from '../../state/services';
import { Button, Card, Chip, Empty, Field, ModalSheet, Pill, Row, Screen, Subtitle, Title } from '../components';
import { theme } from '../theme';

type CreditApi = ReturnType<typeof useApp>['api'];

function num(value: unknown): number {
  const parsed = Number(value ?? 0);
  return Number.isFinite(parsed) ? parsed : 0;
}

function statusTone(row: CreditReceivableItemDto): 'success' | 'warning' | 'danger' | 'neutral' {
  if (row.isOverdue || String(row.status ?? '').toLowerCase() === 'vencida') return 'danger';
  if (String(row.status ?? '').toLowerCase() === 'parcial') return 'warning';
  return 'neutral';
}

function statusLabel(row: CreditReceivableItemDto): string {
  return row.isOverdue || String(row.status ?? '').toLowerCase() === 'vencida' ? 'En mora' : String(row.status ?? 'Vigente');
}

/**
 * 8.254 (S1/S2/S7): Cuentas por Cobrar en línea para la app móvil (cartera, deudores
 * frecuentes, nueva deuda, abono y estado de cuenta). Requiere conexión con el hub; las ventas
 * offline siguen funcionando sin línea de deuda.
 */
export function CreditScreen() {
  const { api, store } = useApp();
  const [items, setItems] = useState<CreditReceivableItemDto[]>([]);
  const [frequent, setFrequent] = useState<CreditFrequentDebtorDto[]>([]);
  const [totals, setTotals] = useState({ totalOpenUSD: 0, totalOverdueUSD: 0, openCount: 0, todayRate: 0 });
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [newDebtOpen, setNewDebtOpen] = useState(false);
  const [presetDebtor, setPresetDebtor] = useState<CreditFrequentDebtorDto | null>(null);
  const [paymentTarget, setPaymentTarget] = useState<CreditReceivableItemDto | null>(null);
  const [statementTarget, setStatementTarget] = useState<CreditReceivableItemDto | null>(null);
  const [banner, setBanner] = useState<string | null>(null);

  const load = useCallback(async () => {
    if (!api) {
      setLoading(false);
      setError('Sin conexión con el hub: Cuentas por Cobrar requiere conexión en línea.');
      setItems([]);
      setFrequent([]);
      return;
    }
    setLoading(true);
    setError(null);
    try {
      const book: CreditReceivablesListDto = await api.getCreditReceivables({ page: 1, pageSize: 100 });
      const rows = (book?.items ?? []).filter((row) => isOpenReceivable(row));
      setItems(rows);
      setFrequent(book?.frequentDebtors ?? []);
      setTotals({
        totalOpenUSD: num(book?.totalOpenUSD),
        totalOverdueUSD: num(book?.totalOverdueUSD),
        openCount: num(book?.openCount),
        todayRate: num(book?.todayRate),
      });
    } catch (loadError) {
      setError(loadError instanceof Error ? loadError.message : 'No se pudo cargar la cartera de cuentas por cobrar.');
      setItems([]);
    } finally {
      setLoading(false);
    }
  }, [api]);

  useEffect(() => {
    void load();
  }, [load]);

  const openNewDebt = (debtor: CreditFrequentDebtorDto | null = null) => {
    if (!api) {
      setError('Sin conexión con el hub: crear deudas requiere conexión en línea.');
      return;
    }
    setPresetDebtor(debtor);
    setNewDebtOpen(true);
  };

  const handleDebtCreated = async (result: CreateCreditDebtResultDto) => {
    setBanner(
      `Deuda #${result?.receivableId ?? '—'} registrada para ${result?.customerName ?? 'el deudor'}: `
      + `${formatUsd(num(result?.balanceUSD))}${result?.concept ? ` · ${result.concept}` : ''}. `
      + `Deuda total acumulada: ${formatUsd(num(result?.totalOpenDebtUSD))}. Sin factura ni historial hasta su cobro.`,
    );
    await load();
  };

  const handlePaid = async (result: CreditPaymentResultDto) => {
    setBanner(
      `Abono registrado (comprobante N° ${result?.paymentId ?? '—'}): ${formatUsd(num(result?.amountUSD))}`
      + ` (${formatBs(num(result?.amountBsS))}).`,
    );
    await load();
  };

  return (
    <Screen>
      <View style={styles.header}>
        <View style={styles.flex}>
          <Title>Cuentas por Cobrar</Title>
          <Subtitle>Cartera CxC en línea: deudas, deudores frecuentes, abonos y estado de cuenta</Subtitle>
        </View>
      </View>

      <Row gap={8}>
        <Button title="Nueva deuda" small onPress={() => openNewDebt(null)} />
        <Button title="Actualizar" variant="secondary" small onPress={() => void load()} loading={loading} />
      </Row>

      {banner ? (
        <Card>
          <Text style={styles.success}>{banner}</Text>
        </Card>
      ) : null}

      {error ? (
        <Card>
          <Text style={styles.error}>{error}</Text>
          {api ? <Button title="Reintentar" variant="secondary" onPress={() => void load()} /> : null}
        </Card>
      ) : null}

      {!error ? (
        <Row gap={8} wrap>
          <Card style={styles.kpi}>
            <Text style={styles.kpiLabel}>Cartera abierta</Text>
            <Text style={styles.kpiValue}>{formatUsd(totals.totalOpenUSD)}</Text>
            <Text style={styles.meta}>
              {`${totals.openCount} ${totals.openCount === 1 ? 'obligación abierta' : 'obligaciones abiertas'}`}
            </Text>
          </Card>
          <Card style={styles.kpi}>
            <Text style={styles.kpiLabel}>En mora</Text>
            <Text style={[styles.kpiValue, totals.totalOverdueUSD > 0 && styles.dangerText]}>
              {formatUsd(totals.totalOverdueUSD)}
            </Text>
            <Text style={styles.meta}>{totals.totalOverdueUSD > 0 ? 'Requiere seguimiento' : 'Sin mora activa'}</Text>
          </Card>
        </Row>
      ) : null}

      {frequent.length > 0 ? (
        <Card>
          <Text style={styles.sectionTitle}>Deudores frecuentes · acceso rápido</Text>
          <View style={styles.wrap}>
            {frequent.map((debtor) => (
              <Pressable
                key={String(debtor.customerId)}
                style={styles.frequentChip}
                onPress={() => openNewDebt(debtor)}
                accessibilityRole="button"
                accessibilityLabel={`Nueva deuda para ${debtor.customerName}`}
              >
                <Text style={styles.frequentName}>{debtor.customerName}</Text>
                <Text style={styles.meta}>
                  {`${formatUsd(num(debtor.totalBalanceUSD))} · ${num(debtor.openCount)} ${num(debtor.openCount) === 1 ? 'deuda' : 'deudas'}${debtor.hasOverdue ? ' · en mora' : ''}`}
                </Text>
              </Pressable>
            ))}
          </View>
        </Card>
      ) : null}

      {loading && items.length === 0 ? (
        <Text style={styles.meta}>Cargando cartera de cuentas por cobrar...</Text>
      ) : null}

      {!loading && !error && items.length === 0 ? (
        <Empty title="Sin deudas pendientes" detail="Cree una nueva deuda para un cliente registrado." />
      ) : null}

      {items.map((row) => {
        const id = Number(row.receivableId);
        const open = isOpenReceivable(row);
        return (
          <Card key={id}>
            <View style={styles.rowHead}>
              <View style={styles.flex}>
                <Text style={styles.customerName}>{row.customerName || 'Cliente'}</Text>
                <Text style={styles.meta}>{row.customerCedulaOrRif || '—'}</Text>
              </View>
              <Pill label={statusLabel(row)} tone={statusTone(row)} />
            </View>
            <Text style={styles.docLine}>
              {`${debtDocumentLabel(row)} · ${debtConceptLabel(row)}`}
            </Text>
            <Text style={styles.meta}>
              {`Emisión ${formatShortDate(row.issuedAtUtc)} · Vence ${formatShortDate(row.dueDateUtc)}`}
              {isCxCOnlyDebt(row) ? ' · Deuda CxC (sin factura)' : ''}
            </Text>
            <Row style={styles.balances}>
              <View style={styles.flex}>
                <Text style={styles.balance}>{formatUsd(num(row.balanceUSD))}</Text>
                <Text style={styles.meta}>{formatBs(num(row.balanceTodayBsS))}</Text>
              </View>
            </Row>
            <Row gap={8}>
              <Button
                title="Abonar"
                small
                onPress={() => setPaymentTarget(row)}
                disabled={!open}
              />
              <Button
                title="Estado de cuenta"
                small
                variant="secondary"
                onPress={() => setStatementTarget(row)}
              />
            </Row>
          </Card>
        );
      })}

      {newDebtOpen && api ? (
        <NewDebtSheet
          visible={newDebtOpen}
          api={api}
          store={store}
          presetDebtor={presetDebtor}
          onClose={() => {
            setNewDebtOpen(false);
            setPresetDebtor(null);
          }}
          onCreated={(result) => void handleDebtCreated(result)}
        />
      ) : null}

      {paymentTarget && api ? (
        <CreditPaymentSheet
          visible={Boolean(paymentTarget)}
          api={api}
          target={paymentTarget}
          onClose={() => setPaymentTarget(null)}
          onPaid={(result) => void handlePaid(result)}
        />
      ) : null}

      {statementTarget && api ? (
        <CreditStatementSheet
          visible={Boolean(statementTarget)}
          api={api}
          customerId={Number(statementTarget.customerId)}
          customerName={String(statementTarget.customerName ?? 'Cliente')}
          onClose={() => setStatementTarget(null)}
        />
      ) : null}
    </Screen>
  );
}

function NewDebtSheet({
  visible,
  api,
  store,
  presetDebtor,
  onClose,
  onCreated,
}: {
  visible: boolean;
  api: NonNullable<CreditApi>;
  store: ReturnType<typeof useApp>['store'];
  presetDebtor: CreditFrequentDebtorDto | null;
  onClose: () => void;
  onCreated: (result: CreateCreditDebtResultDto) => void;
}) {
  const [customer, setCustomer] = useState<CustomerSummaryDto | null>(null);
  const [customerQuery, setCustomerQuery] = useState('');
  const [customerResults, setCustomerResults] = useState<CustomerSummaryDto[]>([]);
  const [mode, setMode] = useState<'products' | 'manual'>('products');
  const [productQuery, setProductQuery] = useState('');
  const [productResults, setProductResults] = useState<Array<{ localId: number; sku: string; name: string; isGroupHeader: boolean; isCashAdvance: boolean }>>([]);
  const [products, setProducts] = useState<Array<{ localId: number; sku: string; name: string; quantity: string }>>([]);
  const [concept, setConcept] = useState('');
  const [amount, setAmount] = useState('');
  const [currency, setCurrency] = useState<'USD' | 'VES'>('USD');
  const [rate, setRate] = useState(0);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const idempotencyKeyRef = useRef<string | null>(null);

  useEffect(() => {
    if (!visible) return;
    idempotencyKeyRef.current = null;
    setMode('products');
    setCustomerQuery('');
    setCustomerResults([]);
    setProductQuery('');
    setProductResults([]);
    setProducts([]);
    setConcept('');
    setAmount('');
    setCurrency('USD');
    setError(null);
    setCustomer(
      presetDebtor?.customerId
        ? {
            id: Number(presetDebtor.customerId),
            name: String(presetDebtor.customerName ?? 'Cliente'),
            cedulaOrRif: presetDebtor.customerCedulaOrRif ?? null,
          }
        : null,
    );
    let cancelled = false;
    void store.getCurrentRate().then((currentRate) => {
      if (!cancelled) setRate(Number(currentRate) || 0);
    });
    return () => {
      cancelled = true;
    };
  }, [visible, presetDebtor, store]);

  useEffect(() => {
    if (!visible || customer || !customerQuery.trim()) {
      setCustomerResults([]);
      return undefined;
    }
    const timer = setTimeout(async () => {
      try {
        const rows = await api.getCustomers(customerQuery);
        setCustomerResults((rows ?? []).filter((row) => !row.isDefault && row.id !== undefined).slice(0, 8));
      } catch {
        setCustomerResults([]);
      }
    }, 250);
    return () => clearTimeout(timer);
  }, [visible, customer, customerQuery, api]);

  useEffect(() => {
    if (!visible || mode !== 'products' || !productQuery.trim()) {
      setProductResults([]);
      return undefined;
    }
    const timer = setTimeout(async () => {
      try {
        const rows = await store.searchProducts({ search: productQuery, limit: 20 });
        setProductResults(
          rows
            .filter((row) => !row.isGroupHeader && !row.isCashAdvance)
            .map((row) => ({
              localId: row.localId,
              sku: row.sku,
              name: row.name,
              isGroupHeader: row.isGroupHeader,
              isCashAdvance: row.isCashAdvance,
            })),
        );
      } catch {
        setProductResults([]);
      }
    }, 200);
    return () => clearTimeout(timer);
  }, [visible, mode, productQuery, store]);

  const parsedAmount = num(amount.replace(',', '.'));
  const changeCurrency = (next: 'USD' | 'VES') => {
    if (next === currency) return;
    if (rate > 0 && parsedAmount > 0) {
      const converted = next === 'VES' ? parsedAmount * rate : parsedAmount / rate;
      setAmount(String(Math.round(converted * 100) / 100));
    }
    setCurrency(next);
  };

  const addProduct = (row: { localId: number; sku: string; name: string }) => {
    setProducts((current) => {
      const exists = current.find((candidate) => candidate.localId === row.localId);
      if (exists) {
        return current.map((candidate) => candidate.localId === row.localId
          ? { ...candidate, quantity: String(num(candidate.quantity) + 1) }
          : candidate);
      }
      return [...current, { localId: row.localId, sku: row.sku, name: row.name, quantity: '1' }];
    });
    setProductQuery('');
    setProductResults([]);
    setError(null);
  };

  const submit = async () => {
    if (busy) return;
    setError(null);
    const typedName = customerQuery.trim();
    const hasSelectedCustomer = Boolean(customer?.id);
    if (!hasSelectedCustomer && typedName.length < 2) {
      setError('Escriba el nombre del deudor o seleccione uno existente.');
      return;
    }
    if (rate <= 0) {
      setError('No hay tasa de cambio vigente. Sincronice el equipo antes de registrar la deuda.');
      return;
    }

    const customerId = hasSelectedCustomer ? Number(customer!.id) : 0;
    const newCustomerName = hasSelectedCustomer ? null : typedName;

    setBusy(true);
    try {
      if (!idempotencyKeyRef.current) {
        idempotencyKeyRef.current = `debt-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
      }
      const idempotencyKey = idempotencyKeyRef.current;
      let result: CreateCreditDebtResultDto;
      if (mode === 'products') {
        if (products.length === 0) throw new Error('Agregue al menos un producto a la deuda.');
        if (products.some((row) => num(row.quantity) <= 0)) {
          throw new Error('La cantidad de cada producto debe ser mayor a cero.');
        }
        const items: Array<{ productId: number; quantity: number }> = [];
        for (const row of products) {
          const hit = await api.findHubProductBySku(row.sku);
          if (!hit) throw new Error(`El producto '${row.name}' (${row.sku}) no está sincronizado en el hub.`);
          items.push({ productId: Number(hit.id), quantity: num(row.quantity) });
        }
        result = await api.createCreditDebt({
          customerId,
          newCustomerName,
          exchangeRate: rate,
          concept: concept.trim() || null,
          items,
          idempotencyKey,
        });
      } else {
        if (!concept.trim()) throw new Error('El concepto es obligatorio para una deuda de monto manual.');
        if (parsedAmount <= 0) throw new Error('Ingrese un monto de deuda mayor a cero.');
        result = await api.createCreditDebt({
          customerId,
          newCustomerName,
          exchangeRate: rate,
          concept: concept.trim(),
          amountUSD: currency === 'USD' ? parsedAmount : null,
          amountBsS: currency === 'VES' ? parsedAmount : null,
          idempotencyKey,
        });
      }
      idempotencyKeyRef.current = null;
      onCreated(result);
      onClose();
    } catch (submitError) {
      setError(submitError instanceof Error ? submitError.message : 'No se pudo registrar la deuda.');
    } finally {
      setBusy(false);
    }
  };

  return (
    <ModalSheet visible={visible} title="Nueva deuda de crédito" onClose={onClose}>
      <Text style={styles.meta}>
        Sin factura ni historial de ventas hasta su cobro. Si el nombre no existe, se crea el deudor; las deudas del mismo deudor se acumulan.
      </Text>

      {customer ? (
        <Card>
          <View style={styles.rowHead}>
            <View style={styles.flex}>
              <Text style={styles.customerName}>{customer.name}</Text>
              <Text style={styles.meta}>{customer.cedulaOrRif || '—'}</Text>
            </View>
            <Button title="Cambiar" small variant="secondary" onPress={() => setCustomer(null)} />
          </View>
        </Card>
      ) : (
        <>
          <Field
            label="Deudor (nombre o cédula/RIF)"
            placeholder="Escriba el nombre para buscar o crear"
            value={customerQuery}
            onChangeText={(value) => {
              setCustomerQuery(value);
              setError(null);
            }}
          />
          {customerQuery.trim().length >= 2 ? (
            <Text style={styles.meta}>
              {customerResults.length > 0
                ? 'Seleccione un deudor existente o continúe para crear uno nuevo con ese nombre.'
                : `No existe un deudor con ese nombre: se creará uno nuevo ("${customerQuery.trim()}").`}
            </Text>
          ) : null}
          {customerResults.map((row) => (
            <Pressable
              key={String(row.id)}
              style={styles.option}
              onPress={() => {
                setCustomer(row);
                setCustomerQuery('');
                setCustomerResults([]);
              }}
            >
              <Text style={styles.optionTitle}>{row.name}</Text>
              <Text style={styles.meta}>{row.cedulaOrRif || '—'}</Text>
            </Pressable>
          ))}
        </>
      )}

      <Row gap={8}>
        <Chip label="Productos" active={mode === 'products'} onPress={() => setMode('products')} />
        <Chip label="Monto manual" active={mode === 'manual'} onPress={() => setMode('manual')} />
      </Row>

      {mode === 'products' ? (
        <>
          <Field label="Buscar producto" placeholder="Nombre o SKU" value={productQuery} onChangeText={setProductQuery} />
          {productResults.map((row) => (
            <Pressable key={row.localId} style={styles.option} onPress={() => addProduct(row)}>
              <Text style={styles.optionTitle}>{row.name}</Text>
              <Text style={styles.meta}>{row.sku}</Text>
            </Pressable>
          ))}
          {products.map((row) => (
            <Card key={row.localId}>
              <View style={styles.rowHead}>
                <View style={styles.flex}>
                  <Text style={styles.optionTitle}>{row.name}</Text>
                  <Text style={styles.meta}>{row.sku}</Text>
                </View>
                <Button
                  title="Quitar"
                  small
                  variant="ghost"
                  onPress={() => setProducts((current) => current.filter((candidate) => candidate.localId !== row.localId))}
                />
              </View>
              <Field
                label="Cantidad"
                value={row.quantity}
                onChangeText={(value) => setProducts((current) => current.map((candidate) => (
                  candidate.localId === row.localId ? { ...candidate, quantity: value } : candidate
                )))}
                keyboardType="decimal-pad"
              />
            </Card>
          ))}
          <Text style={styles.meta}>
            {products.length === 0 ? 'Agregue productos a la deuda.' : `${products.length} producto(s) seleccionado(s).`}
          </Text>
        </>
      ) : (
        <>
          <Field label="Monto de la deuda" value={amount} onChangeText={setAmount} keyboardType="decimal-pad" />
          {/* 8.254: el monto y el concepto se mantienen; al cambiar moneda se convierte a la tasa vigente. */}
        <Text style={styles.meta}>
          {rate > 0 && parsedAmount > 0
            ? currency === 'VES'
              ? `Equivale a ${formatUsd(parsedAmount / rate)}`
              : `Equivale a ${formatBs(parsedAmount * rate)}`
            : ''}
        </Text>
        <Row gap={8}>
          <Chip label="USD" active={currency === 'USD'} onPress={() => changeCurrency('USD')} />
          <Chip label="Bs.S" active={currency === 'VES'} onPress={() => changeCurrency('VES')} />
        </Row>
        </>
      )}

      <Field
        label="Concepto"
        placeholder="Obligatorio en monto manual; opcional con productos"
        value={concept}
        onChangeText={setConcept}
      />

      {rate <= 0 ? <Text style={styles.error}>No hay tasa de cambio vigente. Sincronice el equipo.</Text> : null}
      {error ? <Text style={styles.error}>{error}</Text> : null}

      <Button
        title="Registrar deuda"
        onPress={() => void submit()}
        loading={busy}
        disabled={(!customer?.id && customerQuery.trim().length < 2) || rate <= 0}
      />
      <Button title="Cancelar" variant="secondary" onPress={onClose} />
    </ModalSheet>
  );
}

function CreditPaymentSheet({
  visible,
  api,
  target,
  onClose,
  onPaid,
}: {
  visible: boolean;
  api: NonNullable<CreditApi>;
  target: CreditReceivableItemDto;
  onClose: () => void;
  onPaid: (result: CreditPaymentResultDto) => void;
}) {
  const [methods, setMethods] = useState<PaymentMethodDto[]>([]);
  const [methodId, setMethodId] = useState<number | null>(null);
  const [amount, setAmount] = useState(String(target.balanceUSD ?? ''));
  const [reference, setReference] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!visible) return;
    setAmount(String(target.balanceUSD ?? ''));
    setReference('');
    setError(null);
    let cancelled = false;
    void api.getActivePaymentMethods()
      .then((rows) => {
        if (cancelled) return;
        setMethods(rows ?? []);
        setMethodId(rows?.[0]?.id !== undefined && rows?.[0]?.id !== null ? Number(rows[0].id) : null);
      })
      .catch(() => {
        if (!cancelled) setError('No se pudieron cargar los métodos de pago.');
      });
    return () => {
      cancelled = true;
    };
  }, [visible, target, api]);

  const balance = num(target.balanceUSD);
  const parsedAmount = num(amount.replace(',', '.'));
  const invalid = !methodId || !Number.isFinite(parsedAmount) || parsedAmount <= 0 || parsedAmount > balance + 0.005;

  const submit = async () => {
    if (busy || invalid || !methodId) return;
    setBusy(true);
    setError(null);
    try {
      const result = await api.registerCreditPayment({
        customerId: Number(target.customerId),
        amountUSD: Math.round(parsedAmount * 10000) / 10000,
        paymentMethodId: methodId,
        referenceNumber: reference.trim() || null,
        receivableIds: [Number(target.receivableId)],
      });
      onPaid(result);
      onClose();
    } catch (submitError) {
      setError(submitError instanceof Error ? submitError.message : 'No se pudo registrar el abono.');
    } finally {
      setBusy(false);
    }
  };

  return (
    <ModalSheet visible={visible} title="Registrar abono" onClose={onClose}>
      <Text style={styles.customerName}>{target.customerName || 'Cliente'}</Text>
      <Text style={styles.meta}>
        {`${debtDocumentLabel(target)} · ${debtConceptLabel(target)} · Saldo ${formatUsd(balance)}`}
      </Text>

      <Field
        label="Monto del abono (USD)"
        value={amount}
        onChangeText={setAmount}
        keyboardType="decimal-pad"
        hint={invalid && parsedAmount > balance ? `El monto excede el saldo (${formatUsd(balance)}).` : `Máximo ${formatUsd(balance)}`}
      />
      <Text style={styles.sectionTitle}>Método de pago</Text>
      <Row gap={6} wrap>
        {(methods ?? []).map((method) => (
          <Chip
            key={String(method.id)}
            label={String(method.name ?? 'Método')}
            active={Number(method.id) === methodId}
            onPress={() => setMethodId(Number(method.id))}
          />
        ))}
      </Row>
      <Field label="Referencia" value={reference} onChangeText={setReference} placeholder="Opcional" />
      {error ? <Text style={styles.error}>{error}</Text> : null}
      <Button title="Registrar abono" onPress={() => void submit()} loading={busy} disabled={invalid} />
      <Button title="Cancelar" variant="secondary" onPress={onClose} />
    </ModalSheet>
  );
}

function CreditStatementSheet({
  visible,
  api,
  customerId,
  customerName,
  onClose,
}: {
  visible: boolean;
  api: NonNullable<CreditApi>;
  customerId: number;
  customerName: string;
  onClose: () => void;
}) {
  const [statement, setStatement] = useState<CreditStatementDto | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!visible) return;
    setStatement(null);
    setError(null);
    setLoading(true);
    let cancelled = false;
    void api.getCreditStatement(customerId)
      .then((result) => {
        if (!cancelled) setStatement(result);
      })
      .catch((loadError) => {
        if (!cancelled) setError(loadError instanceof Error ? loadError.message : 'No se pudo cargar el estado de cuenta.');
      })
      .finally(() => {
        if (!cancelled) setLoading(false);
      });
    return () => {
      cancelled = true;
    };
  }, [visible, customerId, api]);

  const profile = statement?.profile;
  return (
    <ModalSheet visible={visible} title="Estado de cuenta" onClose={onClose}>
      <Text style={styles.customerName}>{customerName}</Text>
      {loading ? <Text style={styles.meta}>Cargando estado de cuenta...</Text> : null}
      {error ? <Text style={styles.error}>{error}</Text> : null}
      {profile ? (
        <Card>
          <Text style={styles.meta}>{`Límite ${formatUsd(num(profile.creditLimitUSD))} · Deuda ${formatUsd(num(profile.currentDebtUSD))}`}</Text>
          <Text style={styles.meta}>{`Disponible ${formatUsd(num(profile.availableCreditUSD))} · Utilización ${num(profile.utilizationPercent).toFixed(2)}%`}</Text>
          <Text style={styles.meta}>{`Plazo ${num(profile.paymentTermDays)} días · Gracia ${num(profile.creditGraceDays)} días`}</Text>
        </Card>
      ) : null}
      {(statement?.receivables ?? []).map((row) => (
        <Card key={String(row.receivableId)}>
          <View style={styles.rowHead}>
            <View style={styles.flex}>
              <Text style={styles.optionTitle}>{`${debtDocumentLabel(row)} · ${debtConceptLabel(row)}`}</Text>
              <Text style={styles.meta}>{`Vence ${formatShortDate(row.dueDateUtc)}`}</Text>
            </View>
            <Text style={styles.balance}>{formatUsd(num(row.balanceUSD))}</Text>
          </View>
          <Text style={styles.meta}>{`Original ${formatUsd(num(row.originalUSD))} · ${row.status ?? ''}`}</Text>
        </Card>
      ))}
      {(statement?.payments ?? []).length > 0 ? (
        <Text style={styles.sectionTitle}>Abonos recientes</Text>
      ) : null}
      {(statement?.payments ?? []).map((payment) => (
        <Card key={String(payment.paymentId)}>
          <Text style={styles.optionTitle}>{`Abono #${payment.paymentId ?? '—'} · ${formatUsd(num(payment.amountUSD))}`}</Text>
          <Text style={styles.meta}>
            {`${formatBs(num(payment.amountBsS))} · tasa ${num(payment.paymentRate).toFixed(2)} · ${payment.paymentMethodName ?? 'Método'} · ${formatShortDate(payment.receivedAtUtc)}`}
          </Text>
        </Card>
      ))}
      <Button title="Cerrar" variant="secondary" onPress={onClose} />
    </ModalSheet>
  );
}

const styles = StyleSheet.create({
  flex: { flex: 1 },
  header: { flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between', gap: 12 },
  wrap: { flexDirection: 'row', flexWrap: 'wrap', gap: 8 },
  kpi: { flex: 1, minWidth: 140 },
  kpiLabel: { fontSize: 10, fontWeight: '700', color: theme.colors.muted, textTransform: 'uppercase' },
  kpiValue: { fontSize: 18, fontWeight: '800', color: theme.colors.text },
  dangerText: { color: theme.colors.danger },
  sectionTitle: { fontSize: 11, fontWeight: '800', color: theme.colors.muted, textTransform: 'uppercase' },
  meta: { fontSize: 11, color: theme.colors.muted, lineHeight: 16 },
  success: { fontSize: 12, color: theme.colors.success },
  error: { fontSize: 12, color: theme.colors.danger, lineHeight: 17 },
  rowHead: { flexDirection: 'row', alignItems: 'center', gap: 8 },
  customerName: { fontSize: 14, fontWeight: '700', color: theme.colors.text },
  docLine: { fontSize: 13, fontWeight: '600', color: theme.colors.text },
  balances: { alignItems: 'center' },
  balance: { fontSize: 17, fontWeight: '800', color: theme.colors.primary },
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
    borderWidth: 1,
    borderColor: theme.colors.border,
    borderRadius: theme.radius.md,
    paddingHorizontal: 12,
    paddingVertical: 9,
    backgroundColor: theme.colors.surface,
    gap: 2,
  },
  optionTitle: { fontSize: 13, fontWeight: '700', color: theme.colors.text },
});
