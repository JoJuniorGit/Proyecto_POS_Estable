import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import EnterprisePagination from './EnterprisePagination.jsx';

function render(props) {
  return renderToString(React.createElement(EnterprisePagination, props));
}

describe('EnterprisePagination pluralization', () => {
  it('1. uses the singular label for a single item', () => {
    const html = render({
      currentPage: 1,
      totalPages: 1,
      totalCount: 1,
      pageSize: 25,
      itemLabel: 'pedidos',
      itemLabelSingular: 'pedido',
    });

    assert.match(html, /Mostrando 1-1 de 1 pedido/);
    assert.doesNotMatch(html, /1 pedidos/);
  });

  it('2. keeps the plural label for multiple items', () => {
    const html = render({
      currentPage: 1,
      totalPages: 1,
      totalCount: 3,
      pageSize: 25,
      itemLabel: 'pedidos',
      itemLabelSingular: 'pedido',
    });

    assert.match(html, /Mostrando 1-3 de 3 pedidos/);
  });
});
