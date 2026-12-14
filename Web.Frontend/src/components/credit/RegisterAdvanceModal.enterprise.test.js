// Enterprise pass: el anticipo con cliente preseleccionado resuelve la tarjeta consolidada en el
// primer render (sin el estado de búsqueda) y no muestra un error de validación prematuro.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import RegisterAdvanceModal from './RegisterAdvanceModal.jsx';

const customer = {
  id: 1,
  name: 'María Rodríguez',
  cedulaOrRif: 'V-12.345.678',
  isActive: true,
};

// React intercala marcadores de comentario entre nodos de texto en SSR.
function visibleText(html) {
  return html.replace(/<!--[\s\S]*?-->/g, '');
}

function render(props = {}) {
  return visibleText(renderToString(
    React.createElement(RegisterAdvanceModal, {
      isOpen: true,
      onClose: () => {},
      onSuccess: () => {},
      preselectedCustomer: customer,
      ...props,
    })
  ));
}

describe('RegisterAdvanceModal enterprise layout', () => {
  it('1. renders the consolidated customer card without a premature validation error', () => {
    const html = render();

    assert.doesNotMatch(html, /regmod-alert--danger/);
    assert.doesNotMatch(html, /Ingrese un monto mayor a cero\./);
    assert.match(html, /Registrar anticipo de cliente/);
    assert.match(html, /Registrar anticipo<\/button>/);
    assert.match(html, /Cambiar<\/button>/);
    assert.match(html, /Vigencia ilimitada/);
    assert.ok(html.includes('V-12.345.678'));
    assert.strictEqual(html.split('María Rodríguez').length - 1, 1);
    assert.ok(html.includes('Ingrese un monto mayor a cero'));
  });
});
