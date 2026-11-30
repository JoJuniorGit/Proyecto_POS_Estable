import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import { Package } from 'lucide-react';
import EnterprisePageHeader from './EnterprisePageHeader.jsx';
import EnterprisePagination from './EnterprisePagination.jsx';

// React SSR inserts comment nodes between adjacent text children.
function render(ui) {
  return renderToString(ui).replace(/<!-- -->/g, '');
}

describe('EnterprisePageHeader', () => {
  it('1. Renders the badge, title and subtitle of the enterprise header', () => {
    const html = render(
      <EnterprisePageHeader icon={Package} title="Pedidos Guardados" subtitle="Gestiona pedidos" />
    );

    assert.match(html, /class="ent-page-badge"/);
    assert.match(html, /<h1 class="ent-page-title">Pedidos Guardados<\/h1>/);
    assert.match(html, /<p class="ent-page-subtitle">Gestiona pedidos<\/p>/);
  });

  it('2. Omits the badge when no icon is provided and renders actions when present', () => {
    const html = render(
      <EnterprisePageHeader title="Sin icono" actions={<button type="button">Actualizar</button>} />
    );

    assert.doesNotMatch(html, /ent-page-badge/);
    assert.match(html, /class="ent-page-actions"/);
    assert.match(html, />Actualizar</);
  });

  it('3. Applies the compact badge and title variants used by CxC and settings', () => {
    const html = render(
      <EnterprisePageHeader icon={Package} title="Cuentas por Cobrar" badgeSize="sm" titleSize="sm" />
    );

    assert.match(html, /class="ent-page-badge is-sm"/);
    assert.match(html, /class="ent-page-title is-sm"/);
  });
});

describe('EnterprisePagination', () => {
  it('4. Renders the range summary and the active page from the enterprise footer', () => {
    const html = render(
      <EnterprisePagination currentPage={2} totalPages={5} totalCount={100} pageSize={25} itemLabel="pedidos" />
    );

    assert.match(html, /Mostrando 26-50 de 100 pedidos/);
    assert.match(html, /Página 2 de 5/);
    assert.match(html, /class="ent-pager-btn is-active" aria-current="page">2</);
    assert.match(html, /Mostrando 26-50/);
  });

  it('5. Disables the backward controls on the first page', () => {
    const html = render(
      <EnterprisePagination currentPage={1} totalPages={3} totalCount={60} pageSize={25} />
    );

    assert.match(html, /disabled="" title="Primera página"/);
    assert.match(html, /disabled="" title="Página anterior"/);
    assert.match(html, /Mostrando 1-25 de 60 registros/);
    assert.match(html, /Página 1 de 3/);
  });

  it('6. Renders the empty range and disables every pager control when there are no pages', () => {
    const html = render(
      <EnterprisePagination currentPage={1} totalPages={0} totalCount={0} itemLabel="registros" />
    );

    assert.match(html, /0 registros/);
    assert.match(html, /Página 1 de 0/);
    assert.strictEqual((html.match(/disabled=""/g) || []).length, 6);
  });
});
