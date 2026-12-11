// Rediseño 17: contrato de estructura del modal que el render SSR no puede verificar.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'CreditReturnModal.jsx'), 'utf-8');
const css = fs.readFileSync(path.resolve(__dirname, 'CreditReturnModal.css'), 'utf-8');

describe('CreditReturnModal — contrato del rediseño (17)', () => {
  it('1. usa el título, estado neutral, placeholder y nota del servidor exactos', () => {
    assert.match(source, /Devolución de venta a crédito/);
    assert.match(source, /Indique al menos 1 unidad para devolver\./);
    assert.match(source, /Detalle opcional para auditoría\.\.\./);
    assert.match(
      source,
      /El valor exacto y el reembolso del excedente los calcula el servidor sobre la base efectiva; stock y cupo se restituyen en la misma operación\./,
    );
  });

  it('2. deshabilita el CTA con submitDisabled y exige canSubmit', () => {
    assert.match(source, /data-testid="credit-return-submit"/);
    assert.match(source, /disabled=\{submitDisabled\}/);
    assert.match(source, /const submitDisabled = [^;]*!canSubmit/);
  });

  it('3. enfoca la primera cantidad y alterna inputMode/step según el producto', () => {
    assert.match(source, /data-autofocus=\{index === 0 \? '' : undefined\}/);
    assert.match(source, /ref=\{index === 0 \? firstQtyRef : undefined\}/);
    assert.match(source, /firstQtyRef\.current\?\.focus\(\)/);
    assert.match(source, /inputMode=\{fractional \? 'decimal' : 'numeric'\}/);
    assert.match(source, /step=\{fractional \? 'any' : '1'\}/);
  });

  it('4. cierra con aria-label Cerrar sin autofocus', () => {
    const closeButton = source.match(/<button[^>]*className="crm-close-btn"[\s\S]*?<\/button>/);
    assert.ok(closeButton, 'el botón de cierre debe existir');
    assert.match(closeButton[0], /aria-label="Cerrar"/);
    assert.doesNotMatch(closeButton[0], /autoFocus|data-autofocus/);
  });

  it('5. envía el payload del contrato con idempotencia y claimToken', () => {
    assert.match(source, /registerCreditReturn\(row\.saleId, \{[\s\S]{0,120}\}, idempotencyKey, \{ claimToken \}\)/);
    assert.match(source, /buildCreditReturnItems\(lines, quantities\)/);
  });

  it('6. pinta el badge 34×34 con tokens propios en ambos temas', () => {
    assert.match(
      css,
      /\.crm-icon-badge\s*\{[^}]*width:\s*34px;[^}]*height:\s*34px;[^}]*border:\s*1px solid var\(--crm-badge-border\);/,
    );
    assert.match(css, /--crm-badge-bg:\s*#F5F3FF;/);
    assert.match(css, /--crm-badge-border:\s*#DDD6FE;/);
    assert.match(css, /--crm-badge-text:\s*#6D28D9;/);
    assert.match(css, /--crm-badge-bg:\s*rgba\(124,\s*58,\s*237,\s*0\.15\);/);
    assert.match(css, /--crm-badge-border:\s*rgba\(139,\s*92,\s*246,\s*0\.30\);/);
    assert.match(css, /--crm-badge-text:\s*#C4B5FD;/);
  });
});
