import { useCallback, useEffect, useRef, useState } from 'react';
import { Alert, StyleSheet, Text, TextInput, View } from 'react-native';
import * as DocumentPicker from 'expo-document-picker';
import { CameraView, useCameraPermissions } from 'expo-camera';
import * as FileSystem from 'expo-file-system/legacy';
import type { UploadFile } from '../../api/client';
import type {
  ConfirmLineDto,
  OcrExtractionResultDto,
  PriceListPreviewDto,
  SupplierInvoiceDetailDto,
  SupplierInvoiceLineDto,
  SupplierSummaryDto,
} from '../../api/types';
import { canManageCatalog } from '../../auth/session';
import type { DocumentKind, DocumentUpload } from '../../db/store';
import { uuidV7 } from '../../domain/uuid';
import { expoRandomBytes } from '../../runtime/random';
import { processPendingDocuments, validateDocumentFile } from '../../sync/documents';
import { useApp } from '../../state/services';
import { Button, Card, Chip, Divider, Empty, ModalSheet, Pill, Row, Screen, Subtitle, Title } from '../components';
import { theme } from '../theme';

const KIND_LABEL: Record<DocumentKind, string> = {
  invoice: 'Factura de proveedor',
  price_list: 'Lista de precios',
};

const STATUS_LABEL: Record<DocumentUpload['status'], string> = {
  pending: 'Pendiente',
  uploading: 'Subiendo',
  preview: 'Preview',
  staged: 'En revisión',
  confirmed: 'Confirmada',
  applied: 'Aplicada',
  error: 'Error',
};

function statusTone(status: DocumentUpload['status']): 'neutral' | 'success' | 'warning' | 'danger' {
  if (status === 'confirmed' || status === 'applied') return 'success';
  if (status === 'preview' || status === 'staged') return 'neutral';
  if (status === 'error') return 'danger';
  return 'warning';
}

export function DocumentsScreen({ onGoSync }: { onGoSync: () => void }) {
  const { store, api, session, dataVersion, refreshData } = useApp();
  const roleAllowed = canManageCatalog(session.user);
  const [documents, setDocuments] = useState<DocumentUpload[]>([]);
  const [suppliers, setSuppliers] = useState<SupplierSummaryDto[]>([]);
  const [selected, setSelected] = useState<DocumentUpload | null>(null);
  const [cameraOpen, setCameraOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [supplierId, setSupplierId] = useState<number | null>(null);
  const [linkLine, setLinkLine] = useState<SupplierInvoiceLineDto | null>(null);
  const [linkSearch, setLinkSearch] = useState('');
  const [linkResults, setLinkResults] = useState<Array<{ id: number; sku: string; name: string }>>([]);

  const load = useCallback(async () => {
    setDocuments(await store.getDocuments());
  }, [store]);

  useEffect(() => {
    void load();
  }, [load, dataVersion]);

  useEffect(() => {
    if (!api) {
      setSuppliers([]);
      return;
    }
    let cancelled = false;
    api
      .getSuppliers()
      .then((result) => {
        if (!cancelled) setSuppliers(result);
      })
      .catch(() => {
        // Sin conexión se conserva la lista previa; el staging exige hub.
      });
    return () => {
      cancelled = true;
    };
  }, [api]);

  useEffect(() => {
    if (!linkLine) {
      setLinkResults([]);
      return;
    }
    let cancelled = false;
    void store.searchProducts({ search: linkSearch, limit: 20 }).then((products) => {
      if (!cancelled) {
        setLinkResults(products.map((product) => ({ id: product.localId, sku: product.sku, name: product.name })));
      }
    });
    return () => {
      cancelled = true;
    };
  }, [linkLine, linkSearch, store]);

  if (!roleAllowed) {
    return (
      <Screen>
        <Title>Facturas y precios</Title>
        <Empty title="Solo Admin/Gerente" detail="Un Cajero no puede subir facturas ni listas de precios." />
      </Screen>
    );
  }

  const pick = async (kind: DocumentKind) => {
    const result = await DocumentPicker.getDocumentAsync({
      type: kind === 'invoice' ? ['image/*', 'application/pdf'] : ['*/*'],
      copyToCacheDirectory: true,
      multiple: false,
    });
    if (result.canceled || result.assets.length === 0) return;
    const asset = result.assets[0];
    await addFile(kind, {
      uri: asset.uri,
      name: asset.name || `${kind}-${Date.now()}`,
      mimeType: asset.mimeType || (kind === 'invoice' ? 'image/jpeg' : 'application/octet-stream'),
      size: asset.size,
    });
  };

  const addFile = async (
    kind: DocumentKind,
    asset: { uri: string; name: string; mimeType: string; size?: number },
  ) => {
    let size = asset.size ?? 0;
    if (!size) {
      const info = await FileSystem.getInfoAsync(asset.uri);
      size = info.exists ? info.size : 0;
    }
    const validation = validateDocumentFile(kind, asset.name, size);
    if (validation) {
      Alert.alert('Archivo no válido', validation);
      return;
    }

    const directory = `${FileSystem.documentDirectory}uploads/`;
    if (!FileSystem.documentDirectory) {
      Alert.alert('Almacenamiento no disponible', 'El teléfono no expuso el almacenamiento de la app.');
      return;
    }
    await FileSystem.makeDirectoryAsync(directory, { intermediates: true });
    const safeName = asset.name.replace(/[^a-zA-Z0-9._-]/g, '_');
    const target = `${directory}${Date.now()}-${safeName}`;
    await FileSystem.copyAsync({ from: asset.uri, to: target });
    const document = await store.enqueueDocument({
      kind,
      fileName: asset.name,
      mimeType: asset.mimeType,
      sizeBytes: size,
      localUri: target,
    });
    refreshData();
    if (api) {
      await processOne(document);
    } else {
      Alert.alert('Guardado sin conexión', 'El archivo quedó en cola; se procesará al sincronizar o con Reintentar.');
    }
  };

  const processOne = async (document: DocumentUpload) => {
    if (!api) {
      Alert.alert('Sin conexión', 'El OCR y el parseo de listas requieren conexión con el hub.');
      return;
    }
    setBusy(true);
    await store.markDocumentUploading(document.id);
    try {
      const file: UploadFile = {
        uri: document.localUri,
        name: document.fileName,
        mimeType: document.mimeType || 'application/octet-stream',
      };
      const preview =
        document.kind === 'invoice'
          ? await api.ocrExtract(file, document.supplierId ?? undefined)
          : await api.priceListPreview(file, document.supplierId ?? undefined);
      await store.markDocumentPreview(document.id, JSON.stringify(preview));
      refreshData();
    } catch (error) {
      const message = error instanceof Error ? error.message : 'No se pudo procesar el documento.';
      await store.markDocumentError(document.id, message);
      refreshData();
      Alert.alert('No se pudo procesar', message);
    } finally {
      setBusy(false);
    }
  };

  const retryAll = async () => {
    if (!api) {
      Alert.alert('Sin conexión', 'Conéctese al hub para reintentar los archivos pendientes.');
      return;
    }
    setBusy(true);
    try {
      const result = await processPendingDocuments(api, store);
      refreshData();
      Alert.alert('Cola procesada', `${result.processed} archivo(s) listos; ${result.failed} con error.`);
    } finally {
      setBusy(false);
    }
  };

  const retry = async (document: DocumentUpload) => {
    await store.retryDocument(document.id);
    refreshData();
    await processOne({ ...document, status: 'pending', error: null });
  };

  const discard = (document: DocumentUpload) => {
    Alert.alert('Descartar archivo', 'Se quitará de la cola local. El archivo copiado se eliminará.', [
      { text: 'Cancelar', style: 'cancel' },
      {
        text: 'Descartar',
        style: 'destructive',
        onPress: async () => {
          await store.discardDocument(document.id);
          void FileSystem.deleteAsync(document.localUri, { idempotent: true });
          setSelected(null);
          refreshData();
        },
      },
    ]);
  };

  const stageInvoice = async (document: DocumentUpload) => {
    if (!api) {
      Alert.alert('Sin conexión', 'El staging de la factura requiere conexión con el hub.');
      return;
    }
    const supplier = suppliers.find((candidate) => Number(candidate.id) === supplierId);
    if (!supplier) {
      Alert.alert('Proveedor requerido', 'Seleccione el proveedor de la factura antes de enviarla a revisión.');
      return;
    }
    const ocr = parsePreview<OcrExtractionResultDto>(document);
    if (!ocr) return;
    const detectedRate = Number(ocr.detectedExchangeRate ?? 0);
    const supplierCurrency = (supplier.invoiceCurrency ?? '').toUpperCase();
    const isBsS = supplierCurrency.includes('BS') || supplierCurrency === 'VES' || detectedRate > 0;
    const currency = isBsS ? 'Bs.S' : 'USD';
    const appliedRate = isBsS
      ? detectedRate > 0
        ? detectedRate
        : Number((await store.getCurrentRate()) || 0)
      : 1;
    if (isBsS && appliedRate <= 0) {
      Alert.alert('Tasa requerida', 'La factura está en Bs.S y no hay tasa detectada ni configurada.');
      return;
    }

    setBusy(true);
    try {
      const lines = ocr.lines.map((line) => ({
        supplierCode: line.supplierCode ?? null,
        barcode: line.barcode ?? null,
        name: line.name ?? null,
        quantity: Number(line.quantity ?? 0),
        unitCostDocument: Number(line.unitCost ?? 0),
        ocrNameConfidence: line.nameConfidence == null ? null : Number(line.nameConfidence),
        ocrQuantityConfidence: line.quantityConfidence == null ? null : Number(line.quantityConfidence),
        ocrUnitCostConfidence: line.unitCostConfidence == null ? null : Number(line.unitCostConfidence),
        conversionFactor: line.extractedConversionFactor == null ? null : Number(line.extractedConversionFactor),
      }));
      const invoice = await api.stageSupplierInvoice({
        supplierId: supplier.id,
        supplierRifOrNit: null,
        supplierCommercialName: null,
        columnMapping: null,
        lines,
        currency,
        appliedRate,
        ocrSourced: true,
      });
      await store.setDocumentSupplier(document.id, Number(supplier.id), supplier.commercialName);
      await store.setDocumentPreview(document.id, JSON.stringify(invoice));
      await store.markDocumentStatus(document.id, 'staged', String(invoice.id));
      setSelected({ ...document, previewJson: JSON.stringify(invoice), status: 'staged', hubRef: String(invoice.id) });
      refreshData();
    } catch (error) {
      const message = error instanceof Error ? error.message : 'No se pudo enviar la factura a revisión.';
      await store.markDocumentError(document.id, message);
      refreshData();
      Alert.alert('Error de staging', message);
    } finally {
      setBusy(false);
    }
  };

  const confirmInvoice = async (document: DocumentUpload) => {
    if (!api) {
      Alert.alert('Sin conexión', 'La confirmación de la factura requiere conexión con el hub.');
      return;
    }
    const invoice = parsePreview<SupplierInvoiceDetailDto>(document);
    if (!invoice) return;
    const approved = invoice.lines.filter((line) => line.resolvedProductId != null);
    if (approved.length === 0) {
      Alert.alert('Sin líneas resueltas', 'Enlace al menos una línea a un producto antes de confirmar.');
      return;
    }
    const lines: ConfirmLineDto[] = approved.map((line) => ({
      lineId: Number(line.id),
      isApproved: true,
      marginRetailOverride: null,
      marginWholesaleOverride: null,
    }));
    setBusy(true);
    try {
      const confirmed = await api.confirmSupplierInvoice(Number(invoice.id), { lines });
      await store.setDocumentPreview(document.id, JSON.stringify(confirmed));
      await store.markDocumentStatus(document.id, 'confirmed', String(confirmed.id));
      setSelected({ ...document, previewJson: JSON.stringify(confirmed), status: 'confirmed' });
      refreshData();
      Alert.alert('Factura confirmada', 'Los costos, precios y stock se aplicaron en el hub.');
    } catch (error) {
      const message = error instanceof Error ? error.message : 'No se pudo confirmar la factura.';
      await store.markDocumentError(document.id, message);
      refreshData();
      Alert.alert('Error al confirmar', message);
    } finally {
      setBusy(false);
    }
  };

  const createProductForLine = async (document: DocumentUpload, line: SupplierInvoiceLineDto) => {
    if (!api) return;
    const invoice = parsePreview<SupplierInvoiceDetailDto>(document);
    if (!invoice) return;
    const barcode = line.barcode || line.supplierCode || line.name || '';
    if (!barcode.trim()) {
      Alert.alert('Sin identificador', 'La línea no tiene código de barras ni código de proveedor.');
      return;
    }
    setBusy(true);
    try {
      const updated = await api.createProductFromInvoiceLine(Number(invoice.id), Number(line.id), {
        barcode: barcode.trim(),
        name: (line.name ?? 'Producto sin nombre').slice(0, 100),
      });
      await store.setDocumentPreview(document.id, JSON.stringify(updated));
      setSelected({ ...document, previewJson: JSON.stringify(updated) });
      refreshData();
    } catch (error) {
      Alert.alert('No se pudo crear el producto', error instanceof Error ? error.message : 'Error del hub.');
    } finally {
      setBusy(false);
    }
  };

  const linkProduct = async (productId: number) => {
    if (!api || !selected || !linkLine) return;
    const invoice = parsePreview<SupplierInvoiceDetailDto>(selected);
    if (!invoice) return;
    setBusy(true);
    try {
      const updated = await api.linkSupplierInvoiceLine(Number(invoice.id), Number(linkLine.id), {
        productId,
        invoiceDescription: linkLine.name ?? null,
      });
      await store.setDocumentPreview(selected.id, JSON.stringify(updated));
      setSelected({ ...selected, previewJson: JSON.stringify(updated) });
      setLinkLine(null);
      refreshData();
    } catch (error) {
      Alert.alert('No se pudo enlazar', error instanceof Error ? error.message : 'Error del hub.');
    } finally {
      setBusy(false);
    }
  };

  const applyPriceList = async (document: DocumentUpload) => {
    if (!api) {
      Alert.alert('Sin conexión', 'Aplicar precios requiere conexión con el hub.');
      return;
    }
    const preview = parsePreview<PriceListPreviewDto>(document);
    if (!preview) return;
    const items = applicableRows(preview).map((row) => ({
      productId: Number(row.productId),
      priceUsd: Number(row.priceUsd),
    }));
    if (items.length === 0) {
      Alert.alert('Nada que aplicar', 'El precio actual ya es el máximo en todas las filas.');
      return;
    }
    const batchId = document.batchId ?? uuidV7(expoRandomBytes);
    await store.setDocumentBatchId(document.id, batchId);
    setBusy(true);
    try {
      const result = await api.applyPriceList({
        batchId,
        items,
        fileName: document.fileName,
        fileHash: preview.fileHash,
        supplierId: document.supplierId,
        appliedRate: Number(preview.appliedRate),
        sourceCurrency: preview.sourceCurrency,
      });
      await store.markDocumentStatus(document.id, 'applied', JSON.stringify(result));
      setSelected({ ...document, status: 'applied', hubRef: JSON.stringify(result) });
      refreshData();
      Alert.alert(
        'Lista aplicada',
        `${result.appliedCount} precio(s) actualizados; ${result.skippedCount} sin cambio.`,
      );
    } catch (error) {
      const message = error instanceof Error ? error.message : 'No se pudo aplicar la lista.';
      await store.markDocumentError(document.id, message);
      refreshData();
      Alert.alert('Error al aplicar', message);
    } finally {
      setBusy(false);
    }
  };

  const openDocument = (document: DocumentUpload) => {
    setSupplierId(document.supplierId);
    setSelected(document);
  };

  return (
    <Screen>
      <View style={styles.header}>
        <View style={styles.flex}>
          <Title>Facturas y precios</Title>
          <Subtitle>OCR de facturas y listas de precio; aplicar siempre sube, nunca baja.</Subtitle>
        </View>
        <Pill label={busy ? 'Procesando' : 'Admin/Gerente'} tone={busy ? 'warning' : 'success'} />
      </View>

      <Card>
        <Text style={styles.sectionTitle}>Subir</Text>
        <Row gap={8} wrap>
          <Button title="Tomar foto" onPress={() => setCameraOpen(true)} disabled={busy} small />
          <Button title="Foto o PDF" variant="secondary" onPress={() => void pick('invoice')} disabled={busy} small />
          <Button title="Lista Excel/CSV" variant="secondary" onPress={() => void pick('price_list')} disabled={busy} small />
          <Button title="Procesar pendientes" variant="ghost" onPress={() => void retryAll()} loading={busy} small />
        </Row>
        <Text style={styles.note}>
          Facturas: 20 MB (PDF/imagen). Listas: 10 MB (XLSX/CSV). Sin internet el archivo queda en cola;
          el OCR/parseo y el apply se ejecutan en el hub.
        </Text>
      </Card>

      {documents.length === 0 ? (
        <Empty title="Sin archivos" detail="Tome una foto de la factura o suba una lista de precios." />
      ) : (
        documents.map((document) => (
          <Card key={document.id}>
            <Row style={styles.documentHeader}>
              <View style={styles.flex}>
                <Text style={styles.documentTitle}>{KIND_LABEL[document.kind]}</Text>
                <Text style={styles.documentFile} numberOfLines={1}>
                  {document.fileName}
                </Text>
              </View>
              <Pill label={STATUS_LABEL[document.status]} tone={statusTone(document.status)} />
            </Row>
            <Text style={styles.meta}>
              {new Date(document.createdAtUtc).toLocaleString()}
              {document.supplierName ? ` · ${document.supplierName}` : ''}
              {` · ${Math.max(1, Math.round(document.sizeBytes / 1024))} KB`}
            </Text>
            {document.error ? <Text style={styles.error}>{document.error}</Text> : null}
            <Row gap={8} wrap>
              {document.status === 'pending' || document.status === 'error' ? (
                <Button
                  title={document.status === 'error' ? 'Reintentar' : 'Procesar'}
                  small
                  onPress={() => void (document.status === 'error' ? retry(document) : processOne(document))}
                  disabled={busy}
                />
              ) : null}
              {document.previewJson ? (
                <Button title="Ver preview" variant="secondary" small onPress={() => openDocument(document)} />
              ) : null}
              {document.status !== 'confirmed' && document.status !== 'applied' ? (
                <Button title="Descartar" variant="ghost" small onPress={() => discard(document)} disabled={busy} />
              ) : null}
            </Row>
          </Card>
        ))
      )}

      <Button title="Ir a Sincronización" variant="ghost" onPress={onGoSync} />

      <InvoiceCameraModal
        visible={cameraOpen}
        onClose={() => setCameraOpen(false)}
        onCaptured={async (file) => {
          setCameraOpen(false);
          await addFile('invoice', { ...file, size: undefined });
        }}
      />

      <ModalSheet
        visible={selected !== null}
        title={selected ? KIND_LABEL[selected.kind] : ''}
        onClose={() => setSelected(null)}
      >
        {selected ? (
          <DocumentPreview
            document={selected}
            suppliers={suppliers}
            supplierId={supplierId}
            onSelectSupplier={setSupplierId}
            busy={busy}
            onStage={() => void stageInvoice(selected)}
            onConfirm={() => void confirmInvoice(selected)}
            onApply={() => void applyPriceList(selected)}
            onRetry={() => void retry(selected)}
            onCreateProduct={(line) => void createProductForLine(selected, line)}
            onLinkProduct={setLinkLine}
          />
        ) : null}
      </ModalSheet>

      <ModalSheet visible={linkLine !== null} title="Enlazar producto" onClose={() => setLinkLine(null)}>
        <Text style={styles.note}>{linkLine?.name ?? 'Línea sin nombre'}</Text>
        <View style={styles.searchBox}>
          <TextInput
            value={linkSearch}
            onChangeText={setLinkSearch}
            placeholder="Buscar por SKU o nombre…"
            placeholderTextColor={theme.colors.muted}
            style={styles.linkSearch}
            autoFocus
          />
        </View>
        {linkResults.map((product) => (
          <Button
            key={product.id}
            title={`${product.sku} · ${product.name}`}
            variant="secondary"
            small
            onPress={() => void linkProduct(product.id)}
            disabled={busy}
          />
        ))}
        {linkResults.length === 0 ? <Text style={styles.note}>Sin resultados en el catálogo local.</Text> : null}
      </ModalSheet>
    </Screen>
  );
}

function DocumentPreview({
  document,
  suppliers,
  supplierId,
  onSelectSupplier,
  busy,
  onStage,
  onConfirm,
  onApply,
  onRetry,
  onCreateProduct,
  onLinkProduct,
}: {
  document: DocumentUpload;
  suppliers: SupplierSummaryDto[];
  supplierId: number | null;
  onSelectSupplier: (id: number) => void;
  busy: boolean;
  onStage: () => void;
  onConfirm: () => void;
  onApply: () => void;
  onRetry: () => void;
  onCreateProduct: (line: SupplierInvoiceLineDto) => void;
  onLinkProduct: (line: SupplierInvoiceLineDto) => void;
}) {
  if (document.status === 'error') {
    return (
      <Card>
        <Text style={styles.error}>{document.error ?? 'Error al procesar el archivo.'}</Text>
        <Button title="Reintentar" onPress={onRetry} loading={busy} />
      </Card>
    );
  }

  if (document.kind === 'price_list') {
    return (
      <PriceListPreview
        document={document}
        busy={busy}
        onApply={onApply}
      />
    );
  }

  const invoice = parsePreview<SupplierInvoiceDetailDto>(document);
  if (document.status === 'staged' || document.status === 'confirmed') {
    return (
      <InvoiceStagedPreview
        document={document}
        invoice={invoice}
        busy={busy}
        onConfirm={onConfirm}
        onCreateProduct={onCreateProduct}
        onLinkProduct={onLinkProduct}
      />
    );
  }

  const ocr = parsePreview<OcrExtractionResultDto>(document);
  if (!ocr) {
    return <Text style={styles.note}>Sin preview disponible. Reintente el archivo.</Text>;
  }

  return (
    <View style={styles.preview}>
      <Text style={styles.sectionTitle}>Proveedor</Text>
      <Row gap={6} wrap>
        {suppliers.map((supplier) => (
          <Chip
            key={supplier.id}
            label={supplier.commercialName}
            active={supplierId === Number(supplier.id)}
            onPress={() => onSelectSupplier(Number(supplier.id))}
          />
        ))}
        {suppliers.length === 0 ? <Text style={styles.note}>Cargue proveedores con conexión al hub.</Text> : null}
      </Row>
      {ocr.detectedSupplierName ? <Text style={styles.note}>Detectado: {ocr.detectedSupplierName}</Text> : null}
      <Text style={styles.sectionTitle}>Líneas OCR ({ocr.lines.length})</Text>
      {ocr.lines.map((line, index) => (
        <View key={`${line.name ?? 'line'}-${index}`} style={styles.line}>
          <Text style={styles.lineTitle}>{line.name ?? 'Sin descripción'}</Text>
          <Text style={styles.meta}>
            {`Cant. ${line.quantity ?? '—'} · costo ${line.unitCost ?? '—'} · conf. ${line.nameConfidence ?? 0}%`}
          </Text>
          <Text style={styles.meta}>{`Código: ${line.supplierCode ?? '—'} · Barras: ${line.barcode ?? '—'}`}</Text>
        </View>
      ))}
      <Button title="Enviar a revisión" onPress={onStage} loading={busy} disabled={busy} />
    </View>
  );
}

function InvoiceStagedPreview({
  document,
  invoice,
  busy,
  onConfirm,
  onCreateProduct,
  onLinkProduct,
}: {
  document: DocumentUpload;
  invoice: SupplierInvoiceDetailDto | null;
  busy: boolean;
  onConfirm: () => void;
  onCreateProduct: (line: SupplierInvoiceLineDto) => void;
  onLinkProduct: (line: SupplierInvoiceLineDto) => void;
}) {
  if (!invoice) {
    return <Text style={styles.note}>El detalle de la factura no está disponible; reintente el staging.</Text>;
  }
  const resolved = invoice.lines.filter((line) => line.resolvedProductId != null).length;
  return (
    <View style={styles.preview}>
      <Text style={styles.meta}>
        {`Factura #${invoice.id} · ${invoice.currency} · tasa ${invoice.appliedRate} · ${resolved}/${invoice.lines.length} resueltas`}
      </Text>
      {invoice.lines.map((line) => {
        const matched = line.resolvedProductId != null;
        return (
          <View key={String(line.id)} style={styles.line}>
            <Row style={styles.documentHeader}>
              <Text style={[styles.lineTitle, styles.flex]}>{line.name ?? 'Sin descripción'}</Text>
              <Pill label={matched ? 'Enlazada' : 'Sin match'} tone={matched ? 'success' : 'warning'} />
            </Row>
            <Text style={styles.meta}>
              {`Cant. ${line.quantity} · costo doc. ${line.unitCostDocument} · USD ${line.unitCostUSD}`}
            </Text>
            {!matched ? (
              <Row gap={6} wrap>
                <Button title="Enlazar" small variant="secondary" onPress={() => onLinkProduct(line)} disabled={busy} />
                <Button title="Crear producto" small variant="ghost" onPress={() => onCreateProduct(line)} disabled={busy} />
              </Row>
            ) : null}
          </View>
        );
      })}
      <Button
        title={document.status === 'confirmed' ? 'Factura confirmada' : `Confirmar ${resolved} línea(s)`}
        onPress={onConfirm}
        loading={busy}
        disabled={busy || document.status === 'confirmed' || resolved === 0}
      />
    </View>
  );
}

function PriceListPreview({
  document,
  busy,
  onApply,
}: {
  document: DocumentUpload;
  busy: boolean;
  onApply: () => void;
}) {
  const preview = parsePreview<PriceListPreviewDto>(document);
  if (!preview) {
    return <Text style={styles.note}>El preview de la lista no está disponible; reintente el archivo.</Text>;
  }
  const applicable = applicableRows(preview);
  const visible = preview.rows.slice(0, 200);
  return (
    <View style={styles.preview}>
      <Text style={styles.meta}>
        {`${preview.sheetName} · encabezado fila ${preview.headerRowNumber} · precio: ${preview.priceColumn} (${preview.sourceCurrency})`}
      </Text>
      <Text style={styles.meta}>
        {`${preview.matchedRows} con producto · ${preview.unmatchedRows} sin match · ${applicable.length} para subir`}
      </Text>
      {preview.warnings.map((warning) => (
        <Text key={warning} style={styles.warning}>
          {warning}
        </Text>
      ))}
      {visible.map((row) => (
        <View key={`${row.rowNumber}-${row.code ?? row.barcode ?? ''}`} style={styles.line}>
          <Text style={styles.lineTitle}>{row.productName ?? row.name ?? row.code ?? row.barcode ?? 'Fila'}</Text>
          <Text style={styles.meta}>
            {`SKU ${row.productSku ?? row.code ?? '—'} · actual ${row.currentPriceUsd ?? '—'} → candidato ${row.priceUsd} · seleccionado ${row.selectedPriceUsd ?? '—'}`}
          </Text>
          {row.skipReason ? <Text style={styles.warning}>{row.skipReason}</Text> : null}
        </View>
      ))}
      {preview.rows.length > visible.length ? (
        <Text style={styles.note}>Mostrando 200 de {preview.rows.length} filas; el apply usa todas las válidas.</Text>
      ) : null}
      <Button
        title={document.status === 'applied' ? 'Lista aplicada' : `Aplicar ${applicable.length} precio(s)`}
        onPress={onApply}
        loading={busy}
        disabled={busy || document.status === 'applied' || applicable.length === 0}
      />
    </View>
  );
}

function InvoiceCameraModal({
  visible,
  onClose,
  onCaptured,
}: {
  visible: boolean;
  onClose: () => void;
  onCaptured: (file: UploadFile) => void;
}) {
  const [permission, requestPermission] = useCameraPermissions();
  const camera = useRef<CameraView>(null);
  const [taking, setTaking] = useState(false);

  const capture = async () => {
    if (!camera.current || taking) return;
    setTaking(true);
    try {
      const photo = await camera.current.takePictureAsync({ quality: 0.6 });
      if (photo?.uri) {
        onCaptured({
          uri: photo.uri,
          name: `factura-${Date.now()}.jpg`,
          mimeType: 'image/jpeg',
        });
      }
    } catch (error) {
      Alert.alert('Cámara', error instanceof Error ? error.message : 'No se pudo tomar la foto.');
    } finally {
      setTaking(false);
    }
  };

  return (
    <ModalSheet visible={visible} title="Foto de la factura" onClose={onClose}>
      {!permission?.granted ? (
        <View style={styles.cameraPermission}>
          <Text style={styles.note}>La cámara se usa para fotografiar la factura del proveedor.</Text>
          <Button title="Permitir cámara" onPress={() => void requestPermission()} />
        </View>
      ) : (
        <>
          <View style={styles.camera}>
            <CameraView ref={camera} style={styles.cameraView} facing="back" />
          </View>
          <Button title={taking ? 'Capturando…' : 'Capturar'} onPress={() => void capture()} loading={taking} />
        </>
      )}
    </ModalSheet>
  );
}

function parsePreview<T>(document: DocumentUpload): T | null {
  if (!document.previewJson) return null;
  try {
    return JSON.parse(document.previewJson) as T;
  } catch {
    return null;
  }
}

function applicableRows(preview: PriceListPreviewDto): PriceListPreviewDto['rows'] {
  return preview.rows.filter(
    (row) =>
      row.productId != null
      && !row.skipReason
      && Number(row.priceUsd) > Number(row.currentPriceUsd ?? 0),
  );
}

const styles = StyleSheet.create({
  header: { flexDirection: 'row', alignItems: 'center', gap: 12 },
  flex: { flex: 1 },
  sectionTitle: { fontSize: 12, fontWeight: '800', color: theme.colors.muted, textTransform: 'uppercase' },
  note: { fontSize: 11, color: theme.colors.muted, lineHeight: 17 },
  documentHeader: { justifyContent: 'space-between', gap: 8 },
  documentTitle: { fontSize: 14, fontWeight: '800', color: theme.colors.text },
  documentFile: { fontSize: 12, color: theme.colors.muted },
  meta: { fontSize: 11, color: theme.colors.muted },
  error: { color: theme.colors.danger, fontSize: 12 },
  warning: { color: theme.colors.warning, fontSize: 11 },
  preview: { gap: 10 },
  line: { gap: 3, paddingVertical: 6, borderBottomWidth: 1, borderBottomColor: theme.colors.border },
  lineTitle: { fontSize: 13, fontWeight: '700', color: theme.colors.text },
  searchBox: { borderWidth: 1, borderColor: theme.colors.border, borderRadius: theme.radius.sm, padding: 10 },
  linkSearch: { color: theme.colors.muted },
  cameraPermission: { gap: 12, alignItems: 'center' },
  camera: { height: 360, borderRadius: theme.radius.md, overflow: 'hidden', backgroundColor: '#0f172a' },
  cameraView: { flex: 1 },
});
