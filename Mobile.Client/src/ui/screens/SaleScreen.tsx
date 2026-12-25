import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Pressable, StyleSheet, Text, View } from 'react-native';
import type { PaymentMethod, Product } from '../../db/store';
import { canManageCatalog } from '../../auth/session';
import { useApp } from '../../state/services';
import { expoRandomBytes } from '../../runtime/random';
import { uuidV7 } from '../../domain/uuid';
import { venezuelaDate } from '../../domain/businessDay';
import { D, formatBs, formatQty, formatUsd, toBsS } from '../../domain/money';
import {
  addItem,
  completeSale,
  createDraft,
  previewPayments,
  removeLine,
  setPriceList,
  setRate as setDraftRate,
  updateQuantity,
  type DraftSale,
  type PaymentInput,
} from '../../domain/sale';
import { Button, Card, Chip, Field, ModalSheet, Pill, Row, Screen, Subtitle, Title } from '../components';
import { ScannerModal } from '../ScannerModal';
import { SupplierPricesModal, type SupplierPricesTarget } from '../SupplierPricesModal';
import { DebtLineSheet, type OnlineDebtCustomer, type OnlineDebtLineInput } from '../DebtLineSheet';
import { theme } from '../theme';

export function SaleScreen({
  seed,
  onSeedConsumed,
  onGoSync,
  onSaleCompleted,
}: {
  seed: Product | null;
  onSeedConsumed: () => void;
  onGoSync: () => void;
  onSaleCompleted: () => void;
}) {
  const { store, session, dataVersion, api } = useApp();
  const [draft, setDraft] = useState<DraftSale | null>(null);
  const [debtLines, setDebtLines] = useState<OnlineDebtLineInput[]>([]);
  const [onlineCustomer, setOnlineCustomer] = useState<OnlineDebtCustomer | null>(null);
  const [debtSheetOpen, setDebtSheetOpen] = useState(false);
  const [rate, setRate] = useState('0');
  const [defaultCashRule, setDefaultCashRule] = useState(0);
  const [neverRoundDown, setNeverRoundDown] = useState(true);
  const [methods, setMethods] = useState<PaymentMethod[]>([]);
  const [search, setSearch] = useState('');
  const [results, setResults] = useState<Product[]>([]);
  const [scanner, setScanner] = useState(false);
  const [methodName, setMethodName] = useState('');
  const [amount, setAmount] = useState('');
  const [reference, setReference] = useState('');
  const [payments, setPayments] = useState<PaymentInput[]>([]);
  const [customLineId, setCustomLineId] = useState<number | null>(null);
  const [customPrice, setCustomPrice] = useState('');
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [supplierPrices, setSupplierPrices] = useState<SupplierPricesTarget | null>(null);
  const seededProduct = useRef<string | null>(null);
  const allowedCustomPrice = canManageCatalog(session.user);

  const load = useCallback(async () => {
    const [currentRate, rule, never, cachedMethods] = await Promise.all([
      store.getCurrentRate(),
      store.getDefaultCashRule(),
      store.getNeverRoundDown(),
      store.getPaymentMethods(),
    ]);
    setRate(currentRate);
    setDefaultCashRule(rule);
    setNeverRoundDown(never);
    setMethods(cachedMethods);
    setMethodName((current) => current || cachedMethods[0]?.name || '');
  }, [store]);

  useEffect(() => {
    void load();
  }, [load, dataVersion]);

  useEffect(() => {
    if (draft) return;
    if (!(Number(rate) > 0)) return;
    setDraft(
      createDraft({
        syncId: uuidV7(expoRandomBytes),
        rate,
        cashierId: session.user?.id ?? null,
      }),
    );
  }, [draft, rate, session.user?.id]);

  useEffect(() => {
    const timer = setTimeout(async () => {
      if (!search.trim()) {
        setResults([]);
        return;
      }
      const products = await store.searchProducts({ search, limit: 20 });
      setResults(products.filter((product) => !product.isGroupHeader && !product.isCashAdvance));
    }, 200);
    return () => clearTimeout(timer);
  }, [search, store, dataVersion]);

  const addProduct = useCallback(
    (product: Product, quantity = 1, customUnitPriceUsd?: string) => {
      if (!draft) return;
      try {
        const next = addItem(draft, product, quantity, {
          allowCustomPrice: allowedCustomPrice,
          defaultCashRule,
          neverRoundDown,
          customUnitPriceUsd,
        });
        setDraft(next);
        setMessage(null);
      } catch (error) {
        Alert.alert('No se puede agregar', error instanceof Error ? error.message : 'Producto inválido.');
      }
    },
    [draft, allowedCustomPrice, defaultCashRule, neverRoundDown],
  );

  useEffect(() => {
    if (!seed) {
      seededProduct.current = null;
      return;
    }
    if (!draft || seededProduct.current === seed.syncId) return;
    seededProduct.current = seed.syncId;
    addProduct(seed);
    onSeedConsumed();
  }, [seed, draft, addProduct, onSeedConsumed]);

  const debtTotals = useMemo(() => {
    const rate = draft?.rate ?? D(0);
    return debtLines.reduce(
      (acc, line) => {
        const amount = D(line.amountUSD);
        return { usd: acc.usd.plus(amount), bsS: acc.bsS.plus(toBsS(amount, rate)) };
      },
      { usd: D(0), bsS: D(0) },
    );
  }, [debtLines, draft?.rate]);

  const preview = useMemo(() => {
    if (!draft) return null;
    try {
      return previewPayments(
        draft,
        payments,
        debtLines.length > 0
          ? { totalUsd: debtTotals.usd.toFixed(), totalBsS: debtTotals.bsS.toFixed() }
          : {},
      );
    } catch {
      return null;
    }
  }, [draft, payments, debtLines.length, debtTotals.usd, debtTotals.bsS]);

  const totalDebtUsd = debtTotals.usd.toNumber();
  const hasCart = (draft?.lines.length ?? 0) > 0 || debtLines.length > 0;

  const selectedMethod = methods.find((method) => method.name === methodName) ?? null;

  const addPayment = () => {
    if (!selectedMethod) {
      Alert.alert('Método de pago', 'Sincronice el equipo para descargar los métodos de pago.');
      return;
    }
    const value = Number(amount.replace(',', '.'));
    if (!Number.isFinite(value) || value <= 0) {
      Alert.alert('Monto inválido', 'Ingrese un monto mayor a cero.');
      return;
    }
    const currency = methodCurrency(selectedMethod);
    setPayments((current) => [
      ...current,
      {
        methodName: selectedMethod.name,
        currencyCode: currency,
        amount: String(value),
        referenceNumber: selectedMethod.requiresReference ? reference : null,
      },
    ]);
    setAmount('');
    setReference('');
  };

  const completeOnline = async () => {
    if (!draft || !preview) return;
    if (!preview.isFullyPaid) {
      Alert.alert('Cobro incompleto', 'Los pagos no cubren la totalidad de la venta.');
      return;
    }
    if (!api) {
      Alert.alert('Sin conexión', 'La venta con línea de deuda requiere conexión con el hub.');
      return;
    }
    if (!onlineCustomer) {
      Alert.alert('Cliente requerido', 'Seleccione el cliente de la deuda antes de cobrar.');
      return;
    }
    if (draft.lines.some((line) => line.isCustomPrice)) {
      Alert.alert('No disponible', 'El precio manual no está disponible en ventas con deuda en línea.');
      return;
    }

    const rateNumber = draft.rate.toNumber();
    setBusy(true);
    try {
      const opened = await api.startOnlineSale(session.user?.id ?? null);
      const saleId = Number(opened.id);
      if (!Number.isFinite(saleId) || saleId <= 0) throw new Error('No se pudo iniciar la venta en línea.');
      await api.updateOnlineSaleCustomer(saleId, onlineCustomer.id);
      for (const line of draft.lines) {
        const hit = await api.findHubProductBySku(line.product.sku);
        if (!hit) {
          throw new Error(`El producto '${line.product.name}' (${line.product.sku}) no está sincronizado en el hub.`);
        }
        await api.addOnlineSaleItem(saleId, Number(hit.id), line.quantity.toNumber(), rateNumber);
      }
      for (const line of debtLines) {
        await api.addOnlineReceivableLine(saleId, {
          receivableId: line.receivableId,
          amountUSD: Number(line.amountUSD),
          exchangeRate: rateNumber,
        });
      }
      const paymentPayload = preview.payments.map((payment) => {
        const method = methods.find((candidate) => candidate.name === payment.methodName);
        if (!method) throw new Error(`Método de pago no encontrado: ${payment.methodName}`);
        return {
          paymentMethodId: method.id,
          amount: payment.amount.toNumber(),
          amountBsS: payment.amountBsS.toNumber(),
          amountLocal: payment.amountBsS.toNumber(),
          referenceNumber: payment.referenceNumber,
        };
      });
      const invoice = await api.completeOnlineSale(saleId, {
        exchangeRate: rateNumber,
        payments: paymentPayload,
        roundingAdjustment: preview.roundingAdjustment.toNumber(),
        cashierId: session.user?.id ?? null,
        isPendingPickup: false,
      });

      Alert.alert(
        'Venta registrada',
        `Factura N° ${String(invoice).padStart(5, '0')} completada en el hub. La deuda fue imputada y cada cobro queda en el historial.`,
      );
      setDraft(createDraft({
        syncId: uuidV7(expoRandomBytes),
        rate,
        cashierId: session.user?.id ?? null,
      }));
      setPayments([]);
      setDebtLines([]);
      setOnlineCustomer(null);
      setSearch('');
      setMessage('Venta en línea registrada.');
      onSaleCompleted();
    } catch (error) {
      Alert.alert('No se pudo cobrar', error instanceof Error ? error.message : 'Error al completar la venta en línea.');
    } finally {
      setBusy(false);
    }
  };

  const complete = async () => {
    if (!draft || !preview) return;
    if (debtLines.length > 0) {
      await completeOnline();
      return;
    }
    if (!preview.isFullyPaid) {
      Alert.alert('Cobro incompleto', 'Los pagos no cubren la totalidad de la venta.');
      return;
    }
    setBusy(true);
    try {
      const occurredAt = new Date().toISOString();
      const businessDay = (await store.getLastKnownBusinessDay()) ?? venezuelaDate(new Date());
      const sale = completeSale({
        draft,
        preview,
        businessDay,
        occurredAtUtc: occurredAt,
        random: expoRandomBytes,
        cashierId: session.user?.id ?? null,
      });
      await store.saveOfflineSale(sale);
      const change = preview.changeBsS.gt(0)
        ? ` Vuelto: ${formatBs(preview.changeBsS)} (${formatUsd(preview.changeUsd)}).`
        : '';
      Alert.alert(
        'Venta registrada',
        `${formatUsd(preview.totalUsd)} · ${formatBs(preview.totalBsS)}.${change} Queda pendiente de sincronizar.`,
      );
      setDraft(
        createDraft({
          syncId: uuidV7(expoRandomBytes),
          rate,
          cashierId: session.user?.id ?? null,
        }),
      );
      setPayments([]);
      setSearch('');
      setMessage('Venta guardada en el outbox local.');
      onSaleCompleted();
    } catch (error) {
      Alert.alert('No se pudo cobrar', error instanceof Error ? error.message : 'Error al guardar la venta.');
    } finally {
      setBusy(false);
    }
  };

  if (Number(rate) <= 0) {
    return (
      <Screen>
        <Title>Venta</Title>
        <Card>
          <Text style={styles.warning}>No hay tasa de cambio local.</Text>
          <Text style={styles.note}>Sincronice el equipo con el hub antes de vender offline.</Text>
          <Button title="Ir a sincronizar" onPress={onGoSync} />
        </Card>
      </Screen>
    );
  }

  return (
    <Screen>
      <View style={styles.header}>
        <View style={styles.headerText}>
          <Title>Venta offline</Title>
          <Subtitle>Tasa {rate} · {draft?.lines.length ?? 0} líneas</Subtitle>
        </View>
        <Button title="Escanear" variant="secondary" small onPress={() => setScanner(true)} />
      </View>

      <Row gap={6}>
        <Chip label="Minorista" active={draft?.priceListType === 'Retail'} onPress={() => draft && setDraft(setPriceList(draft, 'Retail'))} />
        <Chip label="Mayorista" active={draft?.priceListType === 'Wholesale'} onPress={() => draft && setDraft(setPriceList(draft, 'Wholesale'))} />
        <Chip label="Actualizar tasa" onPress={() => draft && setDraft(setDraftRate(draft, rate, neverRoundDown))} />
      </Row>

      <Button
        title="Agregar deuda (en línea)"
        variant="secondary"
        small
        onPress={() => {
          if (!api) {
            Alert.alert('Sin conexión', 'Agregar una deuda al carrito requiere conexión con el hub.');
            return;
          }
          setDebtSheetOpen(true);
        }}
      />
      {onlineCustomer && debtLines.length > 0 ? (
        <Text style={styles.note}>{`Cliente de la deuda: ${onlineCustomer.name}`}</Text>
      ) : null}

      <Field
        label="Agregar producto"
        placeholder="Buscar por nombre, SKU o código"
        value={search}
        onChangeText={setSearch}
      />
      {results.map((product) => (
        <Card key={product.localId} style={styles.result}>
          <Pressable onPress={() => addProduct(product)} style={styles.resultPress}>
            <View style={styles.resultText}>
              <Text style={styles.resultName}>{product.name}</Text>
              <Text style={styles.resultDetail}>
                {product.sku} · {formatUsd(product.priceRetailUsd)} · stock {formatQty(product.stockQuantity)}
              </Text>
            </View>
            <Pill label="Agregar" tone="success" />
          </Pressable>
          {allowedCustomPrice ? (
            <Button
              title="Precios de distribuidoras"
              variant="ghost"
              small
              onPress={() => setSupplierPrices({ name: product.name, sku: product.sku })}
            />
          ) : null}
        </Card>
      ))}

      {!hasCart ? (
        <Card>
          <Text style={styles.emptyTitle}>Carrito vacío</Text>
          <Text style={styles.note}>Busque un producto o escanee su código para comenzar.</Text>
        </Card>
      ) : null}

      {draft?.lines.map((line) => (
        <Card key={line.lineId}>
          <View style={styles.lineHead}>
            <View style={styles.resultText}>
              <Text style={styles.resultName}>{line.product.name}</Text>
              <Text style={styles.resultDetail}>
                {formatUsd(line.unitPrice)} · {formatBs(line.unitPriceBsS)}
                {line.isWholesaleApplied ? ' · mayorista' : ''}
                {line.isCustomPrice ? ' · precio manual' : ''}
              </Text>
            </View>
            <Text style={styles.lineTotal}>{formatUsd(line.subtotal)}</Text>
          </View>
          <Row gap={8}>
            <Button
              title="−"
              small
              variant="secondary"
              onPress={() =>
                draft &&
                setDraft(
                  updateQuantity(
                    draft,
                    line.lineId,
                    Math.max(0.1, line.quantity.minus(line.product.isFractional ? 0.5 : 1).toNumber()).toString(),
                    { neverRoundDown },
                  ),
                )
              }
            />
            <Text style={styles.qty}>{formatQty(line.quantity)}</Text>
            <Button
              title="+"
              small
              variant="secondary"
              onPress={() =>
                draft &&
                setDraft(
                  updateQuantity(
                    draft,
                    line.lineId,
                    line.quantity.plus(line.product.isFractional ? 0.5 : 1).toNumber().toString(),
                    { neverRoundDown },
                  ),
                )
              }
            />
            {allowedCustomPrice && !line.isCustomPrice ? (
              <Button
                title="Precio manual"
                small
                variant="ghost"
                onPress={() => {
                  setCustomLineId(line.lineId);
                  setCustomPrice(line.unitPrice.toFixed(2));
                }}
              />
            ) : null}
            <Button
              title="Quitar"
              small
              variant="ghost"
              onPress={() => draft && setDraft(removeLine(draft, line.lineId))}
            />
          </Row>
        </Card>
      ))}

      {debtLines.map((line) => (
        <Card key={`debt-${line.receivableId}`}>
          <View style={styles.lineHead}>
            <View style={styles.resultText}>
              <Text style={styles.resultName}>{line.label}</Text>
              <Text style={styles.resultDetail}>Línea cobrable de deuda · sin inventario</Text>
            </View>
            <Text style={styles.lineTotal}>{formatUsd(Number(line.amountUSD))}</Text>
          </View>
          <Row gap={8}>
            <Pill label="Deuda" tone="warning" />
            <Button
              title="Quitar"
              small
              variant="ghost"
              onPress={() => {
                const next = debtLines.filter((current) => current.receivableId !== line.receivableId);
                setDebtLines(next);
                if (next.length === 0) setOnlineCustomer(null);
              }}
            />
          </Row>
        </Card>
      ))}

      {draft && hasCart ? (
        <Card>
          <Row gap={8} style={styles.totalsRow}>
            <View style={styles.totalBox}>
              <Text style={styles.totalLabel}>Total USD</Text>
              <Text style={styles.totalValue}>{formatUsd(preview?.totalUsd ?? 0)}</Text>
            </View>
            <View style={styles.totalBox}>
              <Text style={styles.totalLabel}>Total Bs.S</Text>
              <Text style={styles.totalValue}>{formatBs(preview?.totalBsS ?? 0)}</Text>
            </View>
          </Row>
          <Text style={styles.note}>
            Subtotal {formatUsd(draft.subtotal)} · {formatBs(draft.subtotalBsS)}
          </Text>
          {debtLines.length > 0 ? (
            <Text style={styles.note}>
              {`Incluye deuda por ${formatUsd(totalDebtUsd)} · cobro en línea con factura.`}
            </Text>
          ) : null}
        </Card>
      ) : null}

      {draft && hasCart ? (
        <Card>
          <Text style={styles.sectionTitle}>Pagos</Text>
          {methods.length === 0 ? (
            <Text style={styles.warning}>No hay métodos de pago en caché. Sincronice el equipo.</Text>
          ) : (
            <>
              <Row wrap gap={6}>
                {methods.map((method) => (
                  <Chip
                    key={method.id}
                    label={`${method.name} (${methodCurrency(method)})`}
                    active={methodName === method.name}
                    onPress={() => setMethodName(method.name)}
                  />
                ))}
              </Row>
              <Row gap={8}>
                <View style={styles.flex}>
                  <Field
                    label={`Monto ${selectedMethod ? methodCurrency(selectedMethod) : ''}`}
                    value={amount}
                    onChangeText={setAmount}
                    keyboardType="decimal-pad"
                  />
                </View>
                <View style={styles.flex}>
                  <Field
                    label="Referencia"
                    value={reference}
                    onChangeText={setReference}
                    editable={Boolean(selectedMethod?.requiresReference)}
                    placeholder={selectedMethod?.requiresReference ? 'Obligatoria' : 'Opcional'}
                  />
                </View>
              </Row>
              <Button title="Agregar pago" variant="secondary" onPress={addPayment} />
            </>
          )}

          {payments.map((payment, index) => (
            <Row key={`${payment.methodName}-${index}`} gap={8}>
              <Text style={styles.paymentText}>
                {payment.methodName} · {payment.amount} {payment.currencyCode}
              </Text>
              <Button
                title="Quitar"
                small
                variant="ghost"
                onPress={() => setPayments((current) => current.filter((_, position) => position !== index))}
              />
            </Row>
          ))}

          {preview ? (
            <View style={styles.preview}>
              <Text style={styles.previewLine}>Pagado {formatUsd(preview.paidUsd)} · {formatBs(preview.paidBsS)}</Text>
              <Text style={styles.previewLine}>
                Restante {formatUsd(preview.remainingUsd)} · {formatBs(preview.remainingBsS)}
              </Text>
              {preview.changeBsS.gt(0) ? (
                <Text style={styles.change}>
                  Vuelto {formatBs(preview.changeBsS)} ({formatUsd(preview.changeUsd)})
                </Text>
              ) : null}
              {preview.roundingAdjustment.abs().gt(0.01) ? (
                <Text style={styles.note}>Ajuste de redondeo {formatBs(preview.roundingAdjustment)}</Text>
              ) : null}
            </View>
          ) : null}

          <Button
            title={debtLines.length > 0 ? 'Cobrar en línea' : 'Cobrar venta'}
            onPress={complete}
            loading={busy}
            disabled={!preview?.isFullyPaid}
          />
          {message ? <Text style={styles.success}>{message}</Text> : null}
        </Card>
      ) : null}

      <ModalSheet
        visible={customLineId !== null}
        title="Precio manual"
        onClose={() => setCustomLineId(null)}
      >
        <Text style={styles.note}>Solo Admin/Gerente. El precio queda registrado como precio manual de la línea.</Text>
        <Field label="Precio unitario USD" value={customPrice} onChangeText={setCustomPrice} keyboardType="decimal-pad" />
        <Button
          title="Aplicar"
          onPress={() => {
            if (!draft || customLineId === null) return;
            const current = draft.lines.find((line) => line.lineId === customLineId);
            if (!current) return;
            try {
              const cleared = removeLine(draft, customLineId);
              const next = addItem(cleared, current.product, current.quantity.toNumber(), {
                allowCustomPrice: allowedCustomPrice,
                defaultCashRule,
                neverRoundDown,
                customUnitPriceUsd: customPrice,
              });
              setDraft(next);
              setCustomLineId(null);
            } catch (error) {
              Alert.alert('Precio inválido', error instanceof Error ? error.message : 'No se pudo aplicar.');
            }
          }}
        />
      </ModalSheet>

      <ScannerModal
        visible={scanner}
        onClose={() => setScanner(false)}
        onScanned={(code) => {
          setSearch(code);
          setScanner(false);
        }}
      />

      <SupplierPricesModal
        visible={supplierPrices !== null}
        product={supplierPrices}
        onClose={() => setSupplierPrices(null)}
      />

      <DebtLineSheet
        visible={debtSheetOpen}
        onClose={() => setDebtSheetOpen(false)}
        onAdd={(line, customer) => {
          if (onlineCustomer && onlineCustomer.id !== customer.id) {
            Alert.alert(
              'Cliente distinto',
              'Todas las deudas agregadas a la venta deben pertenecer al mismo cliente.',
            );
            return;
          }
          setDebtLines((current) => [
            ...current.filter((existing) => existing.receivableId !== line.receivableId),
            line,
          ]);
          setOnlineCustomer(customer);
          setMessage(null);
        }}
      />
    </Screen>
  );
}

function methodCurrency(method: PaymentMethod): 'USD' | 'VES' {
  const currency = (method.currency ?? '').trim().toUpperCase();
  if (currency === 'USD' || currency === 'VES') return currency;
  return method.isCash ? 'VES' : 'USD';
}

const styles = StyleSheet.create({
  header: { flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between', gap: 12 },
  headerText: { flex: 1 },
  warning: { color: theme.colors.warning, fontSize: 13 },
  success: { color: theme.colors.success, fontSize: 12 },
  note: { fontSize: 12, color: theme.colors.muted, lineHeight: 17 },
  result: { paddingVertical: 10 },
  resultPress: { flexDirection: 'row', alignItems: 'center', gap: 8 },
  resultText: { flex: 1 },
  resultName: { fontSize: 14, fontWeight: '700', color: theme.colors.text },
  resultDetail: { fontSize: 12, color: theme.colors.muted },
  emptyTitle: { fontWeight: '700', color: theme.colors.text },
  lineHead: { flexDirection: 'row', justifyContent: 'space-between', gap: 8 },
  lineTotal: { fontSize: 15, fontWeight: '700', color: theme.colors.primary },
  qty: { minWidth: 40, textAlign: 'center', fontWeight: '700', color: theme.colors.text },
  totalsRow: { justifyContent: 'space-between' },
  totalBox: { flex: 1, gap: 2 },
  totalLabel: { fontSize: 10, color: theme.colors.muted, textTransform: 'uppercase' },
  totalValue: { fontSize: 20, fontWeight: '800', color: theme.colors.text },
  sectionTitle: { fontSize: 12, fontWeight: '800', color: theme.colors.muted, textTransform: 'uppercase' },
  flex: { flex: 1 },
  paymentText: { flex: 1, fontSize: 13, color: theme.colors.text },
  preview: { gap: 3, paddingVertical: 4 },
  previewLine: { fontSize: 13, color: theme.colors.text },
  change: { fontSize: 15, fontWeight: '800', color: theme.colors.success },
});
