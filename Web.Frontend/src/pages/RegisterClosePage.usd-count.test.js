import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

/**
 * Residual 8.187-8.188: el cierre ciego web ofrece el conteo fisico USD opcional y, tras
 * registrar el cierre, muestra el esperado/diferencia USD a cualquier rol (el formulario previo
 * sigue sin revelar montos del sistema).
 */
const __dirname = path.dirname(fileURLToPath(import.meta.url));
const pagePath = path.resolve(__dirname, '../../src/pages/RegisterClosePage.jsx');
const source = fs.readFileSync(pagePath, 'utf-8');

describe('RegisterClosePage - conteo USD opcional', () => {
  it('renders the optional USD count field as an independent physical count', () => {
    assert.match(source, /Arqueo físico/);
    assert.match(source, /actualClosingBalanceUsd/);
  });

  it('sends the optional USD count through closeShift', () => {
    assert.match(source, /closeShift\(\s*payloadAmounts\s*,\s*actualClosingBalanceUsd\s*,\s*[A-Za-z0-9_.]+\s*,\s*nextOpeningFunds\s*\)/);
  });

  it('shows expected/difference USD to every role after the closure', () => {
    assert.ok(!source.includes('canViewUsdReconciliation'));
    assert.match(source, /expectedClosingBalanceUsd/);
    assert.match(source, /differenceUsd/);
  });

  it('S3: removes the duplicate standalone USD input and derives actualClosingBalanceUsd from physical USD rows', () => {
    assert.match(source, /const actualClosingBalanceUsd = derivedPhysicalUsd/);
    assert.match(source, /derivePhysicalUsdTotal/);
    assert.doesNotMatch(source, /usdCountText/);
    assert.doesNotMatch(source, /conteo independiente/);
  });
});
