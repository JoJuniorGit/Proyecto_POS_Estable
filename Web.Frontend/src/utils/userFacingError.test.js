import { describe, it } from 'node:test';
import assert from 'node:assert';
import { resolveUserFacingError } from './userFacingError.js';

describe('resolveUserFacingError', () => {
  it('1. Replaces browser network errors with the Spanish connection message', () => {
    for (const raw of ['Failed to fetch', 'NetworkError when attempting to fetch resource.', 'Load failed']) {
      assert.strictEqual(
        resolveUserFacingError(new Error(raw), 'fallback'),
        'No se pudo conectar con el servidor. Verifique la conexión e intente nuevamente.',
      );
    }
  });

  it('2. Keeps backend messages that explain the failure', () => {
    assert.strictEqual(
      resolveUserFacingError(new Error('No se pudo cargar la cartera.'), 'fallback'),
      'No se pudo cargar la cartera.',
    );
  });

  it('3. Falls back when the error carries no message', () => {
    assert.strictEqual(resolveUserFacingError(null, 'No se pudo cargar.'), 'No se pudo cargar.');
    assert.strictEqual(resolveUserFacingError(new Error(''), 'No se pudo cargar.'), 'No se pudo cargar.');
    assert.strictEqual(resolveUserFacingError('Failed to fetch', 'No se pudo cargar.'), 'No se pudo conectar con el servidor. Verifique la conexión e intente nuevamente.');
  });
});
