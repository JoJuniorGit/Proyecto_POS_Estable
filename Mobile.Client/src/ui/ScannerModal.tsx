import { useRef, useState } from 'react';
import { Modal, StyleSheet, Text, View } from 'react-native';
import { CameraView, useCameraPermissions } from 'expo-camera';
import { Button } from './components';
import { theme } from './theme';

export function ScannerModal({
  visible,
  onClose,
  onScanned,
}: {
  visible: boolean;
  onClose: () => void;
  onScanned: (code: string) => void;
}) {
  const [permission, requestPermission] = useCameraPermissions();
  const [locked, setLocked] = useState(false);
  const lastCode = useRef<string | null>(null);

  const handleScan = (data: string) => {
    if (locked || !data || lastCode.current === data) return;
    lastCode.current = data;
    setLocked(true);
    onScanned(data);
    setTimeout(() => setLocked(false), 1200);
  };

  return (
    <Modal visible={visible} animationType="slide" onRequestClose={onClose}>
      <View style={styles.root}>
        <View style={styles.header}>
          <Text style={styles.title}>Escanear código</Text>
          <Button title="Cerrar" variant="secondary" small onPress={onClose} />
        </View>
        {!permission?.granted ? (
          <View style={styles.permission}>
            <Text style={styles.permissionText}>La cámara se usa solo para leer códigos de barras.</Text>
            <Button title="Permitir cámara" onPress={requestPermission} />
          </View>
        ) : (
          <CameraView
            style={styles.camera}
            facing="back"
            barcodeScannerSettings={{
              barcodeTypes: ['ean13', 'ean8', 'upc_a', 'upc_e', 'code128', 'code39', 'code93', 'itf14', 'qr'],
            }}
            onBarcodeScanned={(result) => handleScan(result.data)}
          />
        )}
        <Text style={styles.hint}>Apunte al código del producto.</Text>
      </View>
    </Modal>
  );
}

const styles = StyleSheet.create({
  root: { flex: 1, backgroundColor: '#0f172a', padding: 16, gap: 12 },
  header: { flexDirection: 'row', alignItems: 'center', justifyContent: 'space-between' },
  title: { color: '#fff', fontSize: 18, fontWeight: '700' },
  camera: { flex: 1, borderRadius: theme.radius.md, overflow: 'hidden' },
  permission: { flex: 1, alignItems: 'center', justifyContent: 'center', gap: 12 },
  permissionText: { color: '#cbd5e1', textAlign: 'center' },
  hint: { color: '#94a3b8', textAlign: 'center', fontSize: 12 },
});
