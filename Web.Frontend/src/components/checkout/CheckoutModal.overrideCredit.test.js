// El cierre de un pedido guardado debe ofrecer Contado/Crédito igual que una venta nueva.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, './CheckoutModal.jsx'), 'utf-8');

describe('CheckoutModal — crédito al liquidar pedidos guardados', () => {
  it('no desactiva el modo Crédito cuando la venta es override', () => {
    assert.match(source, /const isCreditMode = paymentMode === 'credit';/);
    assert.doesNotMatch(source, /const isCreditMode = paymentMode === 'credit' && !overrideSale;/);
  });

  it('muestra el selector Contado/Crédito también en el checkout de un pedido guardado', () => {
    assert.match(source, /Crédito \(CxC\)/);
    assert.doesNotMatch(source, /\{!overrideSale && \(\s*<div className="checkout-section">/);
  });
});
