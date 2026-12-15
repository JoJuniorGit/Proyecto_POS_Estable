import { useState } from 'react';
import { useAuth } from '../context/AuthContext';
import { getBaseUrl } from '../services/api';
import { UserCheck, KeyRound, Lock, Eye, EyeOff, Loader2, LogIn, CheckCircle2 } from 'lucide-react';
import './LoginPage.css';

function resolveServerLabel() {
  try {
    return new URL(getBaseUrl()).host;
  } catch {
    return getBaseUrl();
  }
}

// mapNetworkError (api.js) ya normaliza timeouts y cortes con un mensaje genérico de reintento;
// en el login eso no es accionable, así que se traduce a la causa probable.
function isConnectionFailure(err) {
  return err?.isNetworkError === true
    || err?.status === 0
    || /Failed to fetch|NetworkError|fetch/.test(err?.message || '');
}

function connectionErrorMessage() {
  const isHttps = typeof window !== 'undefined' && window.location?.protocol === 'https:';
  if (isHttps) {
    return 'No se pudo conectar con el servidor seguro (HTTPS). Si es su primera vez en este dispositivo, acepte la advertencia del certificado de seguridad en el navegador.';
  }

  // H-02: las conexiones remotas por HTTP se redirigen a HTTPS (:5001). Un certificado no
  // aceptado en este dispositivo hace fallar el fetch como error de red genérico.
  const label = resolveServerLabel();
  const httpsHint = `https://${label.replace(/:5000$/, ':5001')}`;
  return `No se pudo conectar con el servidor POS (${label}). Verifique que el backend esté en ejecución y en su red. Si el servidor usa HTTPS, abra ${httpsHint} una vez, acepte la advertencia del certificado y reintente.`;
}

export default function LoginPage() {
  const { login, changePassword } = useAuth();
  const [cedula, setCedula] = useState('');
  const [password, setPassword] = useState('');
  const [showPassword, setShowPassword] = useState(false);
  const [error, setError] = useState('');
  const [loading, setLoading] = useState(false);

  // Estado para cambio de contraseña obligatorio
  const [mustChange, setMustChange] = useState(false);
  const [newPassword, setNewPassword] = useState('');
  const [confirmPassword, setConfirmPassword] = useState('');
  const [showNewPassword, setShowNewPassword] = useState(false);

  // Un error viejo no debe sobrevivir a la corrección del campo que lo causó.
  const updateField = (setter) => (event) => {
    setter(event.target.value);
    if (error) setError('');
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    if (!cedula.trim()) {
      setError('Por favor ingrese su usuario.');
      return;
    }
    if (!password) {
      setError('Por favor ingrese su contraseña.');
      return;
    }

    setLoading(true);
    setError('');

    try {
      const result = await login(cedula, password);
      if (result?.requiresPasswordChange) {
        setMustChange(true);
      }
    } catch (err) {
      if (err.requiresPasswordChange) {
        setMustChange(true);
      } else if (isConnectionFailure(err)) {
        setError(connectionErrorMessage());
      } else {
        setError(err.message || 'Usuario o contraseña incorrectos.');
      }
    } finally {
      setLoading(false);
    }
  };

  const handleChangePasswordSubmit = async (e) => {
    e.preventDefault();
    if (!newPassword || newPassword.length < 8) {
      setError('La nueva contraseña debe tener al menos 8 caracteres');
      return;
    }
    if (!/[a-zA-Z]/.test(newPassword)) {
      setError('La nueva contraseña debe incluir al menos una letra.');
      return;
    }
    if (!/[0-9]/.test(newPassword)) {
      setError('La nueva contraseña debe incluir al menos un número.');
      return;
    }
    if (newPassword !== confirmPassword) {
      setError('Las contraseñas no coinciden.');
      return;
    }

    setLoading(true);
    setError('');

    try {
      await changePassword(cedula, password, newPassword);
      // Auto-login con la nueva contraseña
      await login(cedula, newPassword);
    } catch (err) {
      setError(isConnectionFailure(err)
        ? connectionErrorMessage()
        : (err.message || 'Error al actualizar la contraseña.'));
    } finally {
      setLoading(false);
    }
  };

  if (mustChange) {
    return (
      <div className="login-container">
        <div className="login-card">
          <div className="login-header">
            <div className="login-icon password-change-icon">
              <KeyRound size={32} />
            </div>
            <h1 className="login-title">Actualizar Contraseña</h1>
            <p className="login-subtitle">
              Es necesario establecer una nueva contraseña permanente para continuar
            </p>
            <span className="ent-pill login-server">{resolveServerLabel()}</span>
          </div>

          <form onSubmit={handleChangePasswordSubmit} className="login-form">
            {error && <div className="login-error" role="alert">{error}</div>}

            <div className="login-field">
              <label className="login-label" htmlFor="login-new-password">Nueva contraseña</label>
              <div className="login-input-group">
                <div className="login-input-icon">
                  <Lock size={18} />
                </div>
                <input
                  id="login-new-password"
                  type={showNewPassword ? 'text' : 'password'}
                  className="login-input with-icon"
                  placeholder="Nueva Contraseña"
                  aria-label="Nueva contraseña"
                  aria-describedby="login-password-rules"
                  maxLength={128}
                  value={newPassword}
                  onChange={updateField(setNewPassword)}
                  disabled={loading}
                  autoComplete="new-password"
                  autoFocus
                />
                <button
                  type="button"
                  className="login-eye-btn"
                  onClick={() => setShowNewPassword(!showNewPassword)}
                  aria-label={showNewPassword ? 'Ocultar nueva contraseña' : 'Mostrar nueva contraseña'}
                  aria-pressed={showNewPassword}
                >
                  {showNewPassword ? <EyeOff size={18} /> : <Eye size={18} />}
                </button>
              </div>
              <p className="login-hint" id="login-password-rules">
                Mínimo 8 caracteres, con al menos una letra y un número.
              </p>
            </div>

            <div className="login-field">
              <label className="login-label" htmlFor="login-confirm-password">Confirmar contraseña</label>
              <div className="login-input-group">
                <div className="login-input-icon">
                  <Lock size={18} />
                </div>
                <input
                  id="login-confirm-password"
                  type={showNewPassword ? 'text' : 'password'}
                  className="login-input with-icon"
                  placeholder="Confirmar Contraseña"
                  aria-label="Confirmar contraseña"
                  maxLength={128}
                  value={confirmPassword}
                  onChange={updateField(setConfirmPassword)}
                  disabled={loading}
                  autoComplete="new-password"
                />
              </div>
            </div>

            <button type="submit" className="login-btn" disabled={loading}>
              {loading ? (
                <>
                  <Loader2 className="animate-spin" size={20} /> Guardando...
                </>
              ) : (
                <>
                  <CheckCircle2 size={20} /> Guardar y entrar
                </>
              )}
            </button>

            <button
              type="button"
              className="login-cancel-btn"
              onClick={() => {
                setMustChange(false);
                setPassword('');
                setError('');
              }}
              disabled={loading}
            >
              Cancelar
            </button>
          </form>
        </div>
      </div>
    );
  }

  return (
    <div className="login-container">
      <div className="login-card">
        <div className="login-header">
          <div className="login-icon">
            <UserCheck size={32} />
          </div>
          <span className="login-brand">CommandCenter POS</span>
          <h1 className="login-title">Inicio de Sesión</h1>
          <p className="login-subtitle">Ingrese sus credenciales de acceso para continuar</p>
          <span className="ent-pill login-server">{resolveServerLabel()}</span>
        </div>

        <form onSubmit={handleSubmit} className="login-form">
          {error && <div className="login-error" role="alert">{error}</div>}

          <div className="login-field">
            <label className="login-label" htmlFor="login-username">Usuario</label>
            <div className="login-input-group">
              <div className="login-input-icon">
                <UserCheck size={18} />
              </div>
              <input
                id="login-username"
                type="text"
                className="login-input with-icon"
                placeholder="Usuario (ej: admin o cajero)"
                aria-label="Usuario"
                maxLength={50}
                value={cedula}
                onChange={updateField(setCedula)}
                disabled={loading}
                autoComplete="username"
                autoFocus
              />
            </div>
          </div>

          <div className="login-field">
            <label className="login-label" htmlFor="login-password">Contraseña</label>
            <div className="login-input-group">
              <div className="login-input-icon">
                <Lock size={18} />
              </div>
              <input
                id="login-password"
                type={showPassword ? 'text' : 'password'}
                className="login-input with-icon"
                placeholder="Contraseña"
                aria-label="Contraseña"
                maxLength={128}
                value={password}
                onChange={updateField(setPassword)}
                disabled={loading}
                autoComplete="current-password"
              />
              <button
                type="button"
                className="login-eye-btn"
                onClick={() => setShowPassword(!showPassword)}
                aria-label={showPassword ? 'Ocultar contraseña' : 'Mostrar contraseña'}
                aria-pressed={showPassword}
              >
                {showPassword ? <EyeOff size={18} /> : <Eye size={18} />}
              </button>
            </div>
          </div>

          <button type="submit" className="login-btn" disabled={loading}>
            {loading ? (
              <>
                <Loader2 className="animate-spin" size={20} /> Validando...
              </>
            ) : (
              <>
                <LogIn size={20} /> Ingresar
              </>
            )}
          </button>
        </form>
      </div>
    </div>
  );
}
