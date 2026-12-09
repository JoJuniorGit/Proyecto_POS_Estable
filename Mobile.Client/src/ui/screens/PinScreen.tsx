import { useEffect, useState } from 'react';
import { StyleSheet, Text, View } from 'react-native';
import { useApp } from '../../state/services';
import { Button, Card, Field, Screen, Subtitle, Title } from '../components';
import { theme } from '../theme';

export function PinScreen({ mode, onDone }: { mode: 'setup' | 'unlock'; onDone: () => void }) {
  const { auth, session, reloadSession } = useApp();
  const [pin, setPin] = useState('');
  const [confirm, setConfirm] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [now, setNow] = useState(Date.now());

  useEffect(() => {
    if (mode !== 'unlock' || !session.locked) return;
    const timer = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(timer);
  }, [mode, session.locked]);

  const submit = async () => {
    setError(null);
    setBusy(true);
    try {
      if (mode === 'setup') {
        if (pin !== confirm) throw new Error('Los PIN no coinciden.');
        await auth.setPin(pin);
        await reloadSession();
        onDone();
        return;
      }
      const result = await auth.unlock(pin);
      if (result.ok) {
        await reloadSession();
        onDone();
        return;
      }
      if (result.reason === 'locked') {
        setError('PIN bloqueado por intentos fallidos. Espere o inicie sesión online.');
      } else if (result.reason === 'window-expired') {
        setError('La ventana offline venció. Inicie sesión online para renovar el token.');
      } else if (result.reason === 'no-pin') {
        setError('Este dispositivo no tiene PIN configurado.');
      } else {
        setError('PIN incorrecto.');
      }
      setPin('');
    } catch (pinError) {
      setError(pinError instanceof Error ? pinError.message : 'No se pudo validar el PIN.');
    } finally {
      setBusy(false);
    }
  };

  const lockMinutes = session.lockedUntilUtc
    ? Math.max(0, Math.ceil((Date.parse(session.lockedUntilUtc) - now) / 60_000))
    : 0;

  return (
    <Screen>
      <View style={styles.hero}>
        <Title>{mode === 'setup' ? 'Defina su PIN' : 'Desbloquear'}</Title>
        <Subtitle>
          {mode === 'setup'
            ? 'El PIN protege el acceso local cuando no hay internet. Se guarda con hash en el almacén seguro.'
            : `${session.user?.name ?? 'Usuario'} · ventana offline de ${session.windowHours} h.`}
        </Subtitle>
      </View>

      <Card>
        <Field
          label={mode === 'setup' ? 'PIN (4 a 6 dígitos)' : 'PIN'}
          value={pin}
          onChangeText={(value) => setPin(value.replace(/[^0-9]/g, '').slice(0, 6))}
          keyboardType="number-pad"
          secureTextEntry
          autoFocus
          maxLength={6}
        />
        {mode === 'setup' ? (
          <Field
            label="Confirmar PIN"
            value={confirm}
            onChangeText={(value) => setConfirm(value.replace(/[^0-9]/g, '').slice(0, 6))}
            keyboardType="number-pad"
            secureTextEntry
            maxLength={6}
          />
        ) : null}
        {session.locked && lockMinutes > 0 ? (
          <Text style={styles.warning}>Bloqueado por intentos fallidos. Reintente en {lockMinutes} min.</Text>
        ) : null}
        {error ? <Text style={styles.error}>{error}</Text> : null}
        <Button
          title={mode === 'setup' ? 'Guardar PIN' : 'Entrar'}
          onPress={submit}
          loading={busy}
          disabled={mode === 'setup' ? pin.length < 4 || confirm.length < 4 : pin.length < 4}
        />
      </Card>
    </Screen>
  );
}

const styles = StyleSheet.create({
  hero: { gap: 6, paddingVertical: 12 },
  error: { color: theme.colors.danger, fontSize: 13 },
  warning: { color: theme.colors.warning, fontSize: 13 },
});
