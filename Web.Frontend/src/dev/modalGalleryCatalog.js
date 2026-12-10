/**
 * Catálogo único de modales web. Lo consumen la galería dev y el spec de Playwright,
 * para que agregar un modal nuevo sea una sola entrada.
 */
export const MODAL_GALLERY_ITEMS = [
  { slug: 'checkout', title: 'Finalizar Cobro' },
  { slug: 'customer', title: 'Seleccionar / Crear Cliente' },
  { slug: 'hold-sale', title: 'Guardar Pedido en Espera' },
  { slug: 'manual-price', title: 'Precio Manual' },
  { slug: 'barcode-scanner', title: 'Escáner de Código de Barras' },
  { slug: 'variant-selector', title: 'Seleccionar Variante' },
  { slug: 'sale-recovery', title: 'Recuperar Venta' },
  { slug: 'success-screen', title: 'Venta Completada' },
  { slug: 'authorization-wait', title: 'Espera de Autorización' },
  { slug: 'confirm', title: 'Confirmación' },
  { slug: 'partial-delivery', title: 'Registrar Retiro Parcial' },
  { slug: 'order-detail', title: 'Detalle de Pedido' },
  { slug: 'edit-sale', title: 'Editar Venta' },
  { slug: 'register-return', title: 'Registrar Devolución' },
  { slug: 'return-ticket', title: 'Comprobante de Devolución' },
  { slug: 'credit-payment', title: 'Registrar Abono CxC' },
  { slug: 'credit-return', title: 'Devolución de Venta a Crédito' },
  { slug: 'credit-statement', title: 'Estado de Cuenta' },
  { slug: 'register-advance', title: 'Registrar Anticipo' },
  { slug: 'advance-refund', title: 'Devolución de Saldo a Favor' },
  { slug: 'advance-ticket', title: 'Comprobante de Anticipo' },
  { slug: 'cash-drawer-open', title: 'Apertura de Caja' },
  { slug: 'cash-drawer-close', title: 'Cierre de Caja' },
  { slug: 'cash-in', title: 'Ingreso de Caja' },
  { slug: 'cash-out', title: 'Egreso de Caja' },
  { slug: 'cash-advance', title: 'Avance de Caja' },
  { slug: 'petty-cash-expense', title: 'Gasto de Caja Chica' },
  { slug: 'petty-cash-cancel', title: 'Anular Gasto de Caja Chica' },
  { slug: 'product-picker', title: 'Selector de Productos' },
  { slug: 'inventory-promotion', title: 'Promoción de Stock Muerto' },
];

export const MODAL_GALLERY_OVERLAY_SELECTOR =
  '.modal-overlay, .success-overlay, .srm-overlay, .an-panel, .modal-backdrop';
