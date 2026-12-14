// Frente 1 (rediseño bimonetario): el provider es el punto único donde el contexto de precio
// manual se normaliza antes de viajar al hub y antes de quedar visible en el modal de espera.
// El efecto React no es ejercitable sin DOM, por lo que se fija el contrato de cableado sobre la
// fuente (misma convención que AuthorizationProvider.polling.test.js).
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'AuthorizationProvider.jsx'), 'utf-8');

describe('AuthorizationProvider — manual price bimonetary context wiring', () => {
  it('1. normalizes the context before creating the request and before staging the wait', () => {
    assert.match(source, /normalizeManualPriceAuthorizationContext/);
    assert.match(source, /const normalizedContext = normalizeManualPriceAuthorizationContext\(context\);/);
    assert.match(source, /requestAuthorization\(buildAuthorizationRequestPayload\(normalizedContext\)\)/);
    assert.match(source, /context: normalizedContext/);
    assert.match(source, /pendingRef\.current = \{ resolve, context: normalizedContext, retry, settled: false \};/);
  });
});
