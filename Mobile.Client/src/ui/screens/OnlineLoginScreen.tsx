import { useState } from 'react';
import { StyleSheet, Text, View } from 'react-native';
import { HubApi } from '../../api/client';
import { useApp } from '../../state/services';
import { Button, Card, Field, Screen, Subtitle, Title } from '../components';
import { theme } from '../theme';

export function OnlineLoginScreen({ onDone }: { onDone: () => void }) {
  const { auth, session, setSession } = useApp();
  const [cedula, setCedula] = useState(session.cedula ?? '');
  const [password, setPassword] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const login = async () => {
    setError(null);
    if (!session.hubUrl) {
      setError('El dispositivo no tiene un hub configurado.');
      return;
    }
    setBusy(true);
    try {
      const api = new HubApi(session.hubUrl);
      const result = await api.login(cedula.trim(), password);
      if (!result.token || !result.user) throw new Error(result.message || 'Credenciales inválidas.');
      if (Number(result.user.role) === 4) {
        throw new Error('El rol Chofer no opera la app móvil. Use un usuario Admin, Gerente o Cajero.');
      }
      const snapshot = await auth.updateOnlineLogin({
        token: result.token,
        user: result.user,
        cedula: cedula.trim(),
      });
      setSession(snapshot);
      onDone();
    } catch (loginError) {
      setError(loginError instanceof Error ? loginError.message : 'No se pudo iniciar sesión.');
    } finally {
      setBusy(false);
    }
  };

  return (
    <Screen>
      <View style={styles.hero}>
        <Title>Iniciar sesión online</Title>
        <Subtitle>
          {session.windowExpired
            ? 'La ventana offline venció. Conéctese al hub para renovar el token y seguir operando.'
            : 'Renueve el token del dispositivo para sincronizar.'}
        </Subtitle>
      </View>
      <Card>
        <Field label="Hub" value={session.hubUrl ?? ''} editable={false} />
        <Field label="Usuario" value={cedula} onChangeText={setCedula} autoCapitalize="none" />
        <Field label="Contraseña" value={password} onChangeText={setPassword} secureTextEntry />
        {error ? <Text style={styles.error}>{error}</Text> : null}
        <Button title="Ingresar" onPress={login} loading={busy} />
      </Card>
    </Screen>
  );
}

const styles = StyleSheet.create({
  hero: { gap: 6, paddingVertical: 12 },
  error: { color: theme.colors.danger, fontSize: 13 },
});
