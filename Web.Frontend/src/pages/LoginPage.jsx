import { useRef, useState } from 'react';
import { useAuth } from '../context/AuthContext';
import { UserCheck, KeyRound, Eye, EyeOff, Loader2, LogIn, CheckCircle2, Delete } from 'lucide-react';
import './LoginPage.css';

const MAX_USERNAME_LENGTH = 50;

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

  // El teclado en pantalla escribe en el último campo enfocado; por defecto, la contraseña.
  const [keypadTarget, setKeypadTarget] = useState('password');
  const cedulaRef = useRef(null);
  const passwordRef = useRef(null);

  const focusKeypadTarget = (field) => {
    const input = field === 'cedula' ? cedulaRef.current : passwordRef.current;
    input?.focus({ preventScroll: true });
  };

  const handleKeypadDigit = (digit) => {
    if (loading) return;

    if (keypadTarget === 'cedula') {
      setCedula((current) => (
        current.length >= MAX_USERNAME_LENGTH ? current : `${current}${digit}`
      ));
    } else {
      setPassword((current) => `${current}${digit}`);
    }

    focusKeypadTarget(keypadTarget);
  };

  const handleKeypadBackspace = () => {
    if (loading) return;

    if (keypadTarget === 'cedula') {
      setCedula((current) => current.slice(0, -1));
    } else {
      setPassword((current) => current.slice(0, -1));
    }

    focusKeypadTarget(keypadTarget);
  };

  const handleKeypadClear = () => {
    if (loading) return;

    if (keypadTarget === 'cedula') {
      setCedula('');
    } else {
      setPassword('');
    }

    setError('');
    focusKeypadTarget(keypadTarget);
  };

  // Evita que los botones del teclado roben el foco del campo activo.
  const keepInputFocus = (event) => event.preventDefault();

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
      } else {
        const msg = err.message || '';
        if (msg.includes('Failed to fetch') || msg.includes('NetworkError') || msg.includes('fetch')) {
          const isHttps = typeof window !== 'undefined' && window.location?.protocol === 'https:';
          if (isHttps) {
            setError('No se pudo conectar con el servidor seguro (HTTPS). Si es su primera vez en este dispositivo, asegúrese de haber aceptado la advertencia del certificado de seguridad en el navegador.');
          } else {
            setError('No se pudo conectar con el servidor POS. Verifique que el servidor backend esté en ejecución y en la misma red local.');
          }
        } else {
          setError(msg || 'Usuario o contraseña incorrectos.');
        }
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
      setError(err.message || 'Error al actualizar la contraseña.');
    } finally {
      setLoading(false);
    }
  };

  if (mustChange) {
    return (
      <div className="login-container">
        <div className="login-card">
          <div className="login-header">
            <div className="login-icon" aria-hidden="true">
              <KeyRound size={28} />
            </div>
            <h1 className="login-title">Actualizar Contraseña</h1>
            <p className="login-subtitle">
              Es necesario establecer una nueva contraseña permanente para continuar
            </p>
          </div>

          <form onSubmit={handleChangePasswordSubmit} className="login-form">
            {error && <div className="login-error" role="alert">{error}</div>}

            <div className="login-field">
              <label className="ent-field-label" htmlFor="login-new-password">Nueva Contraseña</label>
              <div className="login-password-wrap">
                <input
                  id="login-new-password"
                  type={showNewPassword ? 'text' : 'password'}
                  className="login-input has-eye"
                  value={newPassword}
                  onChange={(e) => setNewPassword(e.target.value)}
                  disabled={loading}
                  autoFocus
                />
                <button
                  type="button"
                  className="login-eye-btn"
                  onClick={() => setShowNewPassword(!showNewPassword)}
                  onMouseDown={keepInputFocus}
                  aria-label={showNewPassword ? 'Ocultar contraseña' : 'Mostrar contraseña'}
                  aria-pressed={showNewPassword}
                  title="Mostrar / Ocultar Contraseña"
                >
                  {showNewPassword ? <EyeOff size={20} /> : <Eye size={20} />}
                </button>
              </div>
            </div>

            <div className="login-field">
              <label className="ent-field-label" htmlFor="login-confirm-password">Confirmar Contraseña</label>
              <input
                id="login-confirm-password"
                type={showNewPassword ? 'text' : 'password'}
                className="login-input"
                value={confirmPassword}
                onChange={(e) => setConfirmPassword(e.target.value)}
                disabled={loading}
              />
            </div>

            <button type="submit" className="ent-btn ent-btn-primary login-submit" disabled={loading}>
              {loading ? (
                <>
                  <Loader2 className="animate-spin" size={20} /> Guardando...
                </>
              ) : (
                <>
                  <CheckCircle2 size={20} /> GUARDAR Y ENTRAR
                </>
              )}
            </button>

            <button
              type="button"
              className="ent-btn ent-btn-secondary login-cancel-btn"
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
          <div className="login-icon" aria-hidden="true">
            <UserCheck size={28} />
          </div>
          <h1 className="login-title">INICIO DE SESIÓN POS</h1>
          <p className="login-subtitle">Ingrese sus credenciales de acceso para continuar</p>
        </div>

        <form onSubmit={handleSubmit} className="login-form">
          {error && <div className="login-error" role="alert">{error}</div>}

          <div className="login-field">
            <label className="ent-field-label" htmlFor="login-username">Usuario</label>
            <input
              id="login-username"
              ref={cedulaRef}
              type="text"
              className="login-input"
              value={cedula}
              onChange={(e) => setCedula(e.target.value)}
              onFocus={() => setKeypadTarget('cedula')}
              disabled={loading}
              maxLength={MAX_USERNAME_LENGTH}
              autoComplete="username"
            />
          </div>

          <div className="login-field">
            <label className="ent-field-label" htmlFor="login-password">Contraseña</label>
            <div className="login-password-wrap">
              <input
                id="login-password"
                ref={passwordRef}
                type={showPassword ? 'text' : 'password'}
                className="login-input has-eye"
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                onFocus={() => setKeypadTarget('password')}
                disabled={loading}
                autoFocus
                autoComplete="current-password"
              />
              <button
                type="button"
                className="login-eye-btn"
                onClick={() => {
                  setShowPassword(!showPassword);
                  setKeypadTarget('password');
                }}
                onMouseDown={keepInputFocus}
                aria-label={showPassword ? 'Ocultar contraseña' : 'Mostrar contraseña'}
                aria-pressed={showPassword}
                title="Mostrar / Ocultar Contraseña"
              >
                {showPassword ? <EyeOff size={20} /> : <Eye size={20} />}
              </button>
            </div>
          </div>

          <div className="login-keypad" role="group" aria-label="Teclado numérico">
            {['1', '2', '3', '4', '5', '6', '7', '8', '9'].map((digit) => (
              <button
                key={digit}
                type="button"
                className="login-key"
                onClick={() => handleKeypadDigit(digit)}
                onMouseDown={keepInputFocus}
                disabled={loading}
                aria-label={`Dígito ${digit}`}
              >
                {digit}
              </button>
            ))}
            <button
              type="button"
              className="login-key is-function is-clear"
              onClick={handleKeypadClear}
              onMouseDown={keepInputFocus}
              disabled={loading}
              aria-label="Limpiar campo activo"
            >
              C
            </button>
            <button
              type="button"
              className="login-key"
              onClick={() => handleKeypadDigit('0')}
              onMouseDown={keepInputFocus}
              disabled={loading}
              aria-label="Dígito 0"
            >
              0
            </button>
            <button
              type="button"
              className="login-key is-function"
              onClick={handleKeypadBackspace}
              onMouseDown={keepInputFocus}
              disabled={loading}
              aria-label="Borrar último dígito"
            >
              <Delete size={20} aria-hidden="true" />
            </button>
          </div>

          <button type="submit" className="ent-btn ent-btn-primary login-submit" disabled={loading}>
            {loading ? (
              <>
                <Loader2 className="animate-spin" size={20} /> Validando...
              </>
            ) : (
              <>
                <LogIn size={18} /> INGRESAR AL SISTEMA
              </>
            )}
          </button>
        </form>
      </div>
    </div>
  );
}
