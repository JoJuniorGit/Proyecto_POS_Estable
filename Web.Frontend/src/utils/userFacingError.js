/**
 * Traduce errores de red genéricos del navegador ("Failed to fetch") al mensaje
 * operativo en español que ya usan las vistas, sin ocultar errores del backend.
 */
const NETWORK_ERROR_PATTERNS = [
  /failed to fetch/i,
  /networkerror/i,
  /network request failed/i,
  /load failed/i,
];

export function resolveUserFacingError(error, fallback) {
  const raw = typeof error === 'string' ? error : error?.message;
  if (!raw) return fallback;
  if (NETWORK_ERROR_PATTERNS.some((pattern) => pattern.test(raw))) {
    return 'No se pudo conectar con el servidor. Verifique la conexión e intente nuevamente.';
  }
  return raw;
}
