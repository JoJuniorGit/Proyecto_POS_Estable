import { useMemo, useState } from 'react';
import { Alert, StyleSheet, Switch, Text, View } from 'react-native';
import type { Category, LocalProductInput, Product } from '../db/store';
import { useApp } from '../state/services';
import { canManageCatalog } from '../auth/session';
import { Button, Chip, Field, Label, ModalSheet, Row } from './components';
import { theme } from './theme';

const UNITS = ['Und', 'Kg', 'Grs', 'Lb', 'Lt', 'Ml'];
const CASH_RULES = [
  { value: 0, label: 'Exacto' },
  { value: 2, label: 'Entero' },
  { value: 3, label: 'Paso 5' },
  { value: 4, label: 'Paso 10' },
];

export function ProductEditor({
  product,
  categories,
  onClose,
  onSaved,
}: {
  product: Product | null;
  categories: Category[];
  onClose: () => void;
  onSaved: () => void;
}) {
  const { store, session } = useApp();
  const allowed = canManageCatalog(session.user);
  const [name, setName] = useState(product?.name ?? '');
  const [sku, setSku] = useState(product?.sku ?? '');
  const [description, setDescription] = useState(product?.description ?? '');
  const [unit, setUnit] = useState(product?.unitOfMeasure ?? 'Und');
  const [isFractional, setIsFractional] = useState(product?.isFractional ?? false);
  const [hasWholesale, setHasWholesale] = useState(product?.hasWholesale ?? false);
  const [minWholesale, setMinWholesale] = useState(product?.minWholesaleQuantity ?? '6');
  const [retail, setRetail] = useState(product?.priceRetailUsd ?? '0');
  const [wholesale, setWholesale] = useState(product?.priceWholesaleUsd ?? '0');
  const [marginRetail, setMarginRetail] = useState(product?.profitMarginRetail ?? '0');
  const [marginWholesale, setMarginWholesale] = useState(product?.profitMarginWholesale ?? '0');
  const [roundingUsd, setRoundingUsd] = useState(product?.roundingRuleUsd ?? 0);
  const [roundingCash, setRoundingCash] = useState(product?.roundingRuleCashBs ?? 0);
  const [lowStock, setLowStock] = useState(product?.lowStockThreshold ?? '0');
  const [isActive, setIsActive] = useState(product?.isActive ?? true);
  const [categoryIds, setCategoryIds] = useState<number[]>(product?.categoryIds ?? []);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const input = useMemo<LocalProductInput>(
    () => ({
      sku,
      name,
      description,
      isActive,
      isFractional,
      unitOfMeasure: unit,
      hasWholesale,
      minWholesaleQuantity: minWholesale,
      conversionFactor: '1',
      groupKey: product?.groupKey ?? null,
      parentSyncId: product?.parentSyncId ?? null,
      lowStockThreshold: lowStock,
      priceRetailUsd: retail,
      priceWholesaleUsd: hasWholesale ? wholesale : retail,
      profitMarginRetail: marginRetail,
      profitMarginWholesale: hasWholesale ? marginWholesale : marginRetail,
      roundingRuleUsd: roundingUsd,
      roundingRuleCashBs: roundingCash,
    }),
    [
      sku,
      name,
      description,
      isActive,
      isFractional,
      unit,
      hasWholesale,
      minWholesale,
      retail,
      wholesale,
      marginRetail,
      marginWholesale,
      roundingUsd,
      roundingCash,
      lowStock,
      product?.groupKey,
      product?.parentSyncId,
    ],
  );

  const save = async () => {
    setError(null);
    if (!allowed) {
      setError('Solo un administrador o gerente puede editar el catálogo.');
      return;
    }
    if (!name.trim() || !sku.trim()) {
      setError('Nombre y SKU son obligatorios.');
      return;
    }
    if (Number(retail) < 0 || Number(wholesale) < 0) {
      setError('Los precios no pueden ser negativos.');
      return;
    }
    if (hasWholesale && Number(wholesale) > Number(retail)) {
      setError('El precio mayorista no puede superar al minorista.');
      return;
    }
    setBusy(true);
    try {
      if (product) {
        await store.updateProduct(product.localId, input, categoryIds);
      } else {
        await store.createProduct(input, categoryIds);
      }
      onSaved();
      onClose();
      Alert.alert('Producto guardado', 'El cambio quedó pendiente de sincronizar.');
    } catch (saveError) {
      setError(saveError instanceof Error ? saveError.message : 'No se pudo guardar el producto.');
    } finally {
      setBusy(false);
    }
  };

  return (
    <ModalSheet visible title={product ? 'Editar producto' : 'Nuevo producto'} onClose={onClose}>
      <Field label="Nombre" value={name} onChangeText={setName} placeholder="Harina de maíz 1 kg" />
      <Field label="SKU" value={sku} onChangeText={setSku} autoCapitalize="characters" placeholder="HAR-001" />
      <Field label="Descripción" value={description} onChangeText={setDescription} multiline />
      <Label>Unidad</Label>
      <Row wrap gap={6}>
        {UNITS.map((candidate) => (
          <Chip key={candidate} label={candidate} active={unit === candidate} onPress={() => setUnit(candidate)} />
        ))}
      </Row>

      <ToggleRow label="Producto fraccionado" value={isFractional} onChange={setIsFractional} />
      <ToggleRow label="Activo" value={isActive} onChange={setIsActive} />

      <Row gap={8}>
        <View style={styles.half}>
          <Field label="Precio minorista USD" value={retail} onChangeText={setRetail} keyboardType="decimal-pad" />
        </View>
        <View style={styles.half}>
          <Field label="Margen minorista %" value={marginRetail} onChangeText={setMarginRetail} keyboardType="decimal-pad" />
        </View>
      </Row>
      <ToggleRow label="Tiene precio mayorista" value={hasWholesale} onChange={setHasWholesale} />
      {hasWholesale ? (
        <Row gap={8}>
          <View style={styles.half}>
            <Field label="Precio mayorista USD" value={wholesale} onChangeText={setWholesale} keyboardType="decimal-pad" />
          </View>
          <View style={styles.half}>
            <Field label="Margen mayorista %" value={marginWholesale} onChangeText={setMarginWholesale} keyboardType="decimal-pad" />
          </View>
        </Row>
      ) : null}
      {hasWholesale ? (
        <Field label="Cantidad mínima mayorista" value={minWholesale} onChangeText={setMinWholesale} keyboardType="decimal-pad" />
      ) : null}

      <Label>Redondeo USD</Label>
      <Row wrap gap={6}>
        <Chip label="Exacto" active={roundingUsd === 0} onPress={() => setRoundingUsd(0)} />
        <Chip label="Psicológico" active={roundingUsd === 1} onPress={() => setRoundingUsd(1)} />
      </Row>
      <Label>Redondeo efectivo Bs.S</Label>
      <Row wrap gap={6}>
        {CASH_RULES.map((rule) => (
          <Chip key={rule.value} label={rule.label} active={roundingCash === rule.value} onPress={() => setRoundingCash(rule.value)} />
        ))}
      </Row>

      <Field label="Stock bajo (informativo)" value={lowStock} onChangeText={setLowStock} keyboardType="decimal-pad" />
      <Label>Categorías</Label>
      <Row wrap gap={6}>
        {categories.map((category) => (
          <Chip
            key={category.id}
            label={category.name}
            active={categoryIds.includes(category.id)}
            onPress={() =>
              setCategoryIds((current) =>
                current.includes(category.id) ? current.filter((id) => id !== category.id) : [...current, category.id],
              )
            }
          />
        ))}
      </Row>

      <Text style={styles.note}>
        El costo no se edita en el móvil: el hub lo mantiene desde facturas de proveedor. El precio se guarda como
        versión nueva y se sincroniza sin mutar el historial.
      </Text>
      {error ? <Text style={styles.error}>{error}</Text> : null}
      <Button title="Guardar producto" onPress={save} loading={busy} />
    </ModalSheet>
  );
}

function ToggleRow({ label, value, onChange }: { label: string; value: boolean; onChange: (value: boolean) => void }) {
  return (
    <View style={styles.toggle}>
      <Text style={styles.toggleLabel}>{label}</Text>
      <Switch value={value} onValueChange={onChange} trackColor={{ true: theme.colors.primary }} />
    </View>
  );
}

const styles = StyleSheet.create({
  half: { flex: 1 },
  note: { fontSize: 11, color: theme.colors.muted, lineHeight: 16 },
  error: { color: theme.colors.danger, fontSize: 13 },
  toggle: { flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between', gap: 8 },
  toggleLabel: { fontSize: 14, color: theme.colors.text, flex: 1 },
});
