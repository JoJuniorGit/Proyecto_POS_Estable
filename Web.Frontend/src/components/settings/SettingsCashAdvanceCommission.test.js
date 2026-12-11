// Bloque 6 — 17 configuración de pagos (S7/S9): Guardar comisiones es neutro y queda
// deshabilitado sin cambios; la comparación normaliza números y strings.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import SettingsCashAdvanceCommission, {
  isCashAdvanceCommissionDirty,
} from './SettingsCashAdvanceCommission.jsx';

function renderCommissionCard() {
  return renderToString(
    React.createElement(SettingsCashAdvanceCommission, {
      isAdmin: true,
      setMessage: () => {},
    })
  );
}

describe('Bloque 6 — 17 comisiones de adelanto (S7/S9)', () => {
  it('detecta cambios comparando los valores como strings', () => {
    const saved = { transferCommissionPct: '5', cashCommissionPct: '7' };

    assert.strictEqual(
      isCashAdvanceCommissionDirty({ transferCommissionPct: '5', cashCommissionPct: '7' }, saved),
      false
    );
    assert.strictEqual(
      isCashAdvanceCommissionDirty({ transferCommissionPct: '6', cashCommissionPct: '7' }, saved),
      true
    );
    assert.strictEqual(
      isCashAdvanceCommissionDirty({ transferCommissionPct: '5', cashCommissionPct: '8' }, saved),
      true
    );
    assert.strictEqual(
      isCashAdvanceCommissionDirty({ transferCommissionPct: 5, cashCommissionPct: 7 }, saved),
      false
    );
  });

  it('renderiza Guardar comisiones en btn-outline y deshabilitado sin cambios', () => {
    const html = renderCommissionCard();

    assert.match(html, /Guardar comisiones/);

    const submitButton = html.match(
      /<button[^>]*class="btn btn-outline set-submit"[^>]*>/
    )?.[0] ?? '';
    assert.ok(submitButton, 'debe renderizar el submit neutro');
    assert.match(submitButton, /disabled/);
  });
});
