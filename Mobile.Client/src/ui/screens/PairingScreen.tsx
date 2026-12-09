import { useState } from 'react';
import { Alert, Platform, StyleSheet, Text, View } from 'react-native';
import { HubApi, parsePairingPayload } from '../../api/client';
import { useApp } from '../../state/services';
import { Button, Card, Field, Screen, Subtitle, Title } from '../components';
import { ScannerModal } from '../ScannerModal';
import { theme } from '../theme';
import { normalizePairingCode } from '../../api/client';

export function PairingScreen() {
  const { auth, setSession } = useApp();
  const [hubUrl, setHubUrl] = useState('');
  const [code, setCode] = useState('');
  const [cedula, setCedula] = useState('');
  const [password, setPassword] = useState('');
  const [deviceName, setDeviceName] = useState(Platform.OS === 'android' ? 'Teléfono Android' : 'Teléfono');
  const [scanner, setScanner] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const pair = async () => {
    setError(null);
    if (!hubUrl.trim() || !code.trim() || !cedula.trim() || !password) {
      setError('Complete la dirección del hub, el código, el usuario y la contraseña.');
      return;
    }
    setBusy(true);
    try {
      const api = new HubApi(hubUrl);
      const login = await api.login(cedula.trim(), password);
      if (!login.token || !login.user) {
        throw new Error(login.message || 'El hub no devolvió un token válido.');
      }
      if (Number(login.user.role) === 4) {
        throw new Error('El rol Chofer no opera la app móvil. Use un usuario Admin, Gerente o Cajero.');
      }
      const compact = code.replace(/[^A-Za-z0-9]/g, '');
      const secret = compact.length === 8 ? normalizePairingCode(code) : code.trim().toUpperCase();
      const claim = await api.claim({
        code: secret,
        deviceName: deviceName.trim(),
        platform: Platform.OS,
        fingerprint: `${Platform.OS}-${deviceName}`.slice(0, 128),
        cedula: cedula.trim(),
        password,
      });
      if (!claim.deviceId) throw new Error('El hub no registró el dispositivo.');
      const snapshot = await auth.savePairing({
        hubUrl: api.baseUrl,
        deviceId: claim.deviceId,
        token: login.token,
        user: login.user,
        cedula: cedula.trim(),
      });
      setSession(snapshot);
      Alert.alert('Dispositivo vinculado', 'Ahora defina un PIN para operar sin internet.');
    } catch (pairError) {
      setError(pairError instanceof Error ? pairError.message : 'No se pudo vincular el dispositivo.');
    } finally {
      setBusy(false);
    }
  };

  return (
    <Screen>
      <View style={styles.hero}>
        <Title>CommandCenter POS Móvil</Title>
        <Subtitle>Vincule este teléfono con el hub para operar catálogo, ventas e historial sin internet.</Subtitle>
      </View>

      <Card>
        <Field
          label="Dirección del hub"
          placeholder="https://mi-negocio.com o http://192.168.1.10:5000"
          autoCapitalize="none"
          autoCorrect={false}
          keyboardType="url"
          value={hubUrl}
          onChangeText={setHubUrl}
          hint="El QR de vínculo completa esta dirección. Fuera de la LAN use HTTPS."
        />
        <Field
          label="Código de vínculo"
          placeholder="ABCD-EFGH"
          autoCapitalize="characters"
          value={code}
          onChangeText={setCode}
          hint="Escríbalo o escanee el QR del hub. Es de un solo uso."
        />
        <Button title="Escanear QR" variant="secondary" onPress={() => setScanner(true)} />
        <Field label="Usuario" placeholder="Cédula del usuario" autoCapitalize="none" value={cedula} onChangeText={setCedula} />
        <Field label="Contraseña" placeholder="Contraseña" secureTextEntry value={password} onChangeText={setPassword} />
        <Field label="Nombre del dispositivo" value={deviceName} onChangeText={setDeviceName} />
        {error ? <Text style={styles.error}>{error}</Text> : null}
        <Button title="Vincular dispositivo" onPress={pair} loading={busy} />
      </Card>

      <Text style={styles.note}>
        El código no otorga roles: el usuario se autentica con sus credenciales. La app guarda el token en el
        almacén seguro del teléfono.
      </Text>

      <ScannerModal
        visible={scanner}
        onClose={() => setScanner(false)}
        onScanned={(payload) => {
          const parsed = parsePairingPayload(payload);
          if (parsed.hubUrl) setHubUrl(parsed.hubUrl);
          if (parsed.code) setCode(parsed.code);
          setScanner(false);
        }}
      />
    </Screen>
  );
}

const styles = StyleSheet.create({
  hero: { gap: 6, paddingVertical: 10 },
  error: { color: theme.colors.danger, fontSize: 13 },
  note: { color: theme.colors.muted, fontSize: 12, lineHeight: 18 },
});
