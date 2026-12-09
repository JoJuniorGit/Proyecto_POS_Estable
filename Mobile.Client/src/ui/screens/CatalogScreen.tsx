import { useCallback, useEffect, useState } from 'react';
import { Alert, Pressable, StyleSheet, Text, View } from 'react-native';
import type { Category, MergeNotice, Product } from '../../db/store';
import { formatUsd, formatBs, formatQty } from '../../domain/money';
import { productBsS } from '../../db/store';
import { canManageCatalog } from '../../auth/session';
import { useApp } from '../../state/services';
import { Button, Card, Chip, Field, ModalSheet, Pill, Row, Screen, Subtitle, Title } from '../components';
import { ProductEditor } from '../ProductEditor';
import { ScannerModal } from '../ScannerModal';
import { theme } from '../theme';

export function CatalogScreen({
  onSell,
  onGoSync,
}: {
  onSell: (product: Product) => void;
  onGoSync: () => void;
}) {
  const { store, session, dataVersion, refreshData } = useApp();
  const [products, setProducts] = useState<Product[]>([]);
  const [categories, setCategories] = useState<Category[]>([]);
  const [notices, setNotices] = useState<MergeNotice[]>([]);
  const [rate, setRate] = useState('0');
  const [defaultCashRule, setDefaultCashRule] = useState(0);
  const [neverRoundDown, setNeverRoundDown] = useState(true);
  const [search, setSearch] = useState('');
  const [categoryId, setCategoryId] = useState<number | null>(null);
  const [selected, setSelected] = useState<Product | null>(null);
  const [variants, setVariants] = useState<Product[]>([]);
  const [editing, setEditing] = useState<Product | null | 'new'>(null);
  const [scanner, setScanner] = useState(false);
  const [hasSnapshot, setHasSnapshot] = useState(true);
  const allowed = canManageCatalog(session.user);

  const load = useCallback(async () => {
    const state = await store.getSnapshotState();
    setHasSnapshot(state.hasSnapshot);
    const [list, categoryList, currentRate, rule, never, pendingNotices] = await Promise.all([
      store.searchProducts({ search, categoryId, limit: 300 }),
      store.getCategories(),
      store.getCurrentRate(),
      store.getDefaultCashRule(),
      store.getNeverRoundDown(),
      store.getMergeNotices(),
    ]);
    setProducts(list);
    setCategories(categoryList);
    setRate(currentRate);
    setDefaultCashRule(rule);
    setNeverRoundDown(never);
    setNotices(pendingNotices);
  }, [store, search, categoryId]);

  useEffect(() => {
    void load();
  }, [load, dataVersion]);

  useEffect(() => {
    if (!selected) {
      setVariants([]);
      return;
    }
    void store.getVariants(selected.syncId).then(setVariants);
  }, [selected, dataVersion, store]);

  useEffect(() => {
    if (!selected) return;
    void store.getProduct(selected.localId).then((fresh) => {
      if (fresh) setSelected(fresh);
    });
    // Refresh only when the underlying dataset changes, not when selection changes.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [dataVersion, store]);

  return (
    <Screen>
      <View style={styles.header}>
        <View style={styles.headerText}>
          <Title>Catálogo</Title>
          <Subtitle>{products.length} productos · tasa Bs.S {rate}</Subtitle>
        </View>
        <Button title="Escanear" variant="secondary" small onPress={() => setScanner(true)} />
      </View>

      {!hasSnapshot ? (
        <Card>
          <Text style={styles.warning}>Este teléfono todavía no descargó el catálogo completo.</Text>
          <Button title="Ir a sincronizar" onPress={onGoSync} />
        </Card>
      ) : null}

      {notices.length > 0 ? (
        <Card>
          <Text style={styles.noticeTitle}>
            {notices.length === 1 ? 'Producto fusionado por SKU' : `${notices.length} productos fusionados por SKU`}
          </Text>
          <Text style={styles.noticeDetail}>
            {notices.map((notice) => notice.sku).filter(Boolean).join(', ') || 'El hub unificó productos creados en dos dispositivos.'}
          </Text>
          <Button
            title="Entendido"
            variant="secondary"
            small
            onPress={async () => {
              await store.acknowledgeMergeNotices();
              refreshData();
            }}
          />
        </Card>
      ) : null}

      <Field label="Buscar" placeholder="Nombre, SKU o código" value={search} onChangeText={setSearch} />
      <Row wrap gap={6}>
        <Chip label="Todas" active={categoryId === null} onPress={() => setCategoryId(null)} />
        {categories.map((category) => (
          <Chip
            key={category.id}
            label={category.name}
            active={categoryId === category.id}
            onPress={() => setCategoryId(category.id)}
          />
        ))}
      </Row>

      {allowed ? <Button title="Nuevo producto" onPress={() => setEditing('new')} /> : null}

      {products.length === 0 ? (
        <Card>
          <Text style={styles.emptyTitle}>Sin productos para mostrar</Text>
          <Text style={styles.emptyDetail}>
            {hasSnapshot ? 'Ajuste la búsqueda o la categoría.' : 'Sincronice con el hub para descargar el catálogo.'}
          </Text>
        </Card>
      ) : null}

      {products.map((product) => (
        <Pressable key={product.localId} onPress={() => setSelected(product)}>
          <Card>
            <View style={styles.productHead}>
              <View style={styles.productTitle}>
                <Text style={styles.productName}>{product.name}</Text>
                <Text style={styles.productSku}>
                  {product.sku} {product.categoryNames.length ? `· ${product.categoryNames.join(', ')}` : ''}
                </Text>
              </View>
              {!product.isActive ? <Pill label="Inactivo" tone="warning" /> : null}
            </View>
            <View style={styles.productBottom}>
              <View>
                <Text style={styles.price}>{formatUsd(product.priceRetailUsd)}</Text>
                <Text style={styles.priceBs}>{formatBs(productBsS(product, rate, defaultCashRule, neverRoundDown))}</Text>
              </View>
              <View style={styles.stockBox}>
                <Text style={styles.stockLabel}>Stock</Text>
                <Text style={[styles.stock, Number(product.stockQuantity) < 0 && styles.stockNegative]}>
                  {formatQty(product.stockQuantity)}
                </Text>
              </View>
            </View>
            {product.hasWholesale ? (
              <Text style={styles.wholesale}>
                Mayorista {formatUsd(product.priceWholesaleUsd)} desde {formatQty(product.minWholesaleQuantity)} u.
              </Text>
            ) : null}
          </Card>
        </Pressable>
      ))}

      <ModalSheet visible={selected !== null} title={selected?.name ?? 'Producto'} onClose={() => setSelected(null)}>
        {selected ? (
          <>
            <Row wrap gap={6}>
              <Pill label={selected.sku} />
              {selected.isFractional ? <Pill label="Fraccionado" /> : null}
              {selected.isGroupHeader ? <Pill label="Grupo de variantes" tone="warning" /> : null}
              {!selected.isActive ? <Pill label="Inactivo" tone="warning" /> : null}
            </Row>
            {selected.description ? <Text style={styles.detailText}>{selected.description}</Text> : null}
            <Text style={styles.detailText}>
              Precio minorista {formatUsd(selected.priceRetailUsd)} ·{' '}
              {formatBs(productBsS(selected, rate, defaultCashRule, neverRoundDown))}
            </Text>
            {selected.hasWholesale ? (
              <Text style={styles.detailText}>
                Mayorista {formatUsd(selected.priceWholesaleUsd)} desde {formatQty(selected.minWholesaleQuantity)} u.
              </Text>
            ) : null}
            <Text style={styles.detailText}>Stock informativo: {formatQty(selected.stockQuantity)}</Text>
            <Text style={styles.detailText}>
              Categorías: {selected.categoryNames.length ? selected.categoryNames.join(', ') : 'Sin categoría'}
            </Text>

            {selected.isGroupHeader && variants.length > 0 ? (
              <View style={styles.variants}>
                <Text style={styles.variantTitle}>Variantes</Text>
                {variants.map((variant) => (
                  <Row key={variant.localId} gap={8}>
                    <Text style={styles.variantName}>{variant.name}</Text>
                    <Button
                      title="Vender"
                      small
                      onPress={() => {
                        onSell(variant);
                        setSelected(null);
                      }}
                    />
                  </Row>
                ))}
              </View>
            ) : null}

            <Row gap={8}>
              {allowed && !selected.isGroupHeader && !selected.parentSyncId ? (
                <Button title="Editar" variant="secondary" onPress={() => setEditing(selected)} />
              ) : null}
              {!selected.isGroupHeader && selected.isActive ? (
                <Button
                  title="Vender"
                  onPress={() => {
                    onSell(selected);
                    setSelected(null);
                  }}
                />
              ) : null}
            </Row>
            {!allowed ? (
              <Text style={styles.note}>El catálogo se consulta con cualquier rol; editar exige Admin o Gerente.</Text>
            ) : null}
          </>
        ) : null}
      </ModalSheet>

      {editing !== null ? (
        <ProductEditor
          product={editing === 'new' ? null : editing}
          categories={categories}
          onClose={() => setEditing(null)}
          onSaved={refreshData}
        />
      ) : null}

      <ScannerModal
        visible={scanner}
        onClose={() => setScanner(false)}
        onScanned={(code) => {
          setSearch(code);
          setScanner(false);
          Alert.alert('Código leído', code);
        }}
      />
    </Screen>
  );
}

const styles = StyleSheet.create({
  header: { flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between', gap: 12 },
  headerText: { flex: 1 },
  warning: { color: theme.colors.warning, fontSize: 13 },
  noticeTitle: { fontWeight: '700', color: theme.colors.text },
  noticeDetail: { fontSize: 12, color: theme.colors.muted },
  productHead: { flexDirection: 'row', justifyContent: 'space-between', gap: 8 },
  productTitle: { flex: 1 },
  productName: { fontSize: 16, fontWeight: '700', color: theme.colors.text },
  productSku: { fontSize: 12, color: theme.colors.muted, marginTop: 2 },
  productBottom: { flexDirection: 'row', justifyContent: 'space-between', alignItems: 'flex-end' },
  price: { fontSize: 17, fontWeight: '800', color: theme.colors.primary },
  priceBs: { fontSize: 12, color: theme.colors.muted },
  stockBox: { alignItems: 'flex-end' },
  stockLabel: { fontSize: 10, color: theme.colors.muted, textTransform: 'uppercase' },
  stock: { fontSize: 14, fontWeight: '700', color: theme.colors.text },
  stockNegative: { color: theme.colors.danger },
  wholesale: { fontSize: 11, color: theme.colors.muted },
  emptyTitle: { fontWeight: '700', color: theme.colors.text },
  emptyDetail: { fontSize: 12, color: theme.colors.muted },
  detailText: { fontSize: 13, color: theme.colors.text, lineHeight: 19 },
  variants: { gap: 8, paddingTop: 4 },
  variantTitle: { fontSize: 12, fontWeight: '700', color: theme.colors.muted, textTransform: 'uppercase' },
  variantName: { flex: 1, fontSize: 14, color: theme.colors.text },
  note: { fontSize: 11, color: theme.colors.muted },
});
