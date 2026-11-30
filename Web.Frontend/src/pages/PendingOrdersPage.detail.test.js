// Pedidos Guardados Web: la tabla solo consulta y las tres acciones viven en el detalle.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const pageSource = fs.readFileSync(path.resolve(__dirname, './PendingOrdersPage.jsx'), 'utf-8');
const pageCss = fs.readFileSync(path.resolve(__dirname, './PendingOrdersPage.css'), 'utf-8');
const desktopRowSource = fs.readFileSync(path.resolve(__dirname, '../components/pending/PendingOrderDesktopRow.jsx'), 'utf-8');
const mobileCardSource = fs.readFileSync(path.resolve(__dirname, '../components/pending/PendingOrderMobileCard.jsx'), 'utf-8');

describe('PendingOrdersPage — detalle centralizado', () => {
  it('elimina la acción de anulación de la cabecera y la expansión inline', () => {
    assert.doesNotMatch(pageSource, /ppo-annul-btn/);
    assert.doesNotMatch(pageSource, /expandedSaleId/);
    assert.doesNotMatch(pageSource, /toggleExpand/);
    assert.doesNotMatch(pageSource, /RowActionsMenu/);
  });

  it('deja el ojo como único disparador en fila y card', () => {
    for (const source of [desktopRowSource, mobileCardSource]) {
      assert.match(source, /aria-label="Ver detalle del pedido"/);
      assert.match(source, /data-testid="PendingOrders_ViewDetailButton"/);
      assert.doesNotMatch(source, /Cobrar/);
      assert.doesNotMatch(source, /Editar pedido/);
      assert.doesNotMatch(source, /onToggle/);
      assert.doesNotMatch(source, /isExpanded/);
    }

    assert.doesNotMatch(
      desktopRowSource,
      /<tr\b[^>]*onClick=/,
      'la fila desktop no debe abrir el detalle'
    );
    assert.match(pageSource, /onViewDetail=\{handleViewDetail\}/);
  });

  it('mantiene contraste y hover del ojo en claro y oscuro', () => {
    assert.match(pageCss, /\.ppo-eye-btn:hover:not\(:disabled\)/);
    assert.match(pageCss, /:root\[data-theme="dark"\] \.ppo-eye-btn/);
    assert.match(pageCss, /\.ppo-detail-cancel-btn/);
    assert.match(pageCss, /:root\[data-theme="dark"\] \.ppo-detail-cancel-btn/);
  });

  it('centraliza Cobrar, Editar y Anular en el footer del detalle', () => {
    assert.match(pageSource, /footerActions=\{detailSale &&/);
    assert.match(pageSource, /data-testid="pending-detail-cancel"/);
    assert.match(pageSource, /data-testid="pending-detail-edit"/);
    assert.match(pageSource, /data-testid="pending-detail-checkout"/);
    assert.match(pageSource, /handleStartCheckout/);
    assert.match(pageSource, /handleEditSale/);
    assert.match(pageSource, /handleCancelRequest/);
  });

  it('cierra el detalle solo al completar cobro/anulación y lo refresca al editar', () => {
    assert.match(pageSource, /setDetailSaleId\(null\)/);
    assert.match(pageSource, /onSuccess=\{handleCreditCheckoutSuccess\}/);
    assert.match(pageSource, /onClose=\{handleCloseEdit\}/);
    assert.match(pageSource, /await loadPendingData\(\)/);
  });
});
