import { CheckCircle2, ChevronLeft, ChevronRight, Loader2, ReceiptText, X } from 'lucide-react';
import Modal from '../ui/Modal';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import { formatQuantity } from '../../utils/formatters';
import './OrderDetailModal.css';

/**
 * Modal centrado de detalle de pedido (plantilla unificada con WPF OrderDetailSlideOverControl).
 * Reutilizado en Pedidos Guardados, Retiros Pendientes y Cuentas por Cobrar.
 */
export default function OrderDetailModal({
  isOpen,
  onClose,
  detail,
  onPrevious,
  onNext,
  canGoPrevious = false,
  canGoNext = false,
  footerActions = null,
  lockBanner = null,
  onOpenReturnTicket = null,
  ariaLabel = '',
}) {
  const { profile, formatPrimary, formatSecondary } = useMonetaryProfile();
  const local = resolveLocalCurrencyProfile(profile);
  const { isDual } = local;
  const primaryCode = displayCurrencyCode(profile.primaryCurrencyCode) || 'USD';
  const localLabel = local.label || 'Bs.S';

  if (!isOpen || !detail) {
    return null;
  }

  const items = Array.isArray(detail.items) ? detail.items : [];
  const payments = Array.isArray(detail.payments) ? detail.payments : [];
  const returns = Array.isArray(detail.salesReturns) ? detail.salesReturns : [];
  const isCredit = Boolean(detail.isCredit || detail.creditBadgeLabel);
  const roundingAdjustment = isCredit ? 0 : (Number(detail.roundingAdjustment) || 0);
  const hasRoundingAdjustment = !isCredit && (detail.hasRoundingAdjustment === true || roundingAdjustment !== 0);
  const finalPaidAmountBsS = Number(detail.finalPaidAmountBsS) || 0;
  const formatSignedLocal = (value) => {
    const numeric = Number(value) || 0;
    if (numeric === 0) return formatSecondary(0);
    return `${numeric < 0 ? '-' : '+'}${formatSecondary(Math.abs(numeric))}`;
  };
  const detailTitle = detail.title || 'Detalle de pedido';
  const itemCountLabel = `${items.length} ${items.length === 1 ? 'ítem' : 'ítems'}`;
  const showNav = Boolean(onPrevious || onNext);
  const showDeliveryProgress = Boolean(detail.showDeliveryProgress);
  const statusTone = detail.statusTone || 'info';

  const resolveUnitPrice = (item) => {
    if (isDual) {
      if (Number.isFinite(Number(item.unitPriceLocal)) && Number(item.unitPriceLocal) > 0) {
        return formatSecondary(item.unitPriceLocal);
      }
      if (Number.isFinite(Number(item.unitPricePrimary)) && Number(detail.rateValue) > 0) {
        return formatSecondary(Number(item.unitPricePrimary) * Number(detail.rateValue));
      }
      return formatSecondary(0);
    }
    return formatPrimary(item.unitPricePrimary ?? item.unitPriceLocal ?? 0);
  };

  const resolveSubtotal = (item) => {
    if (isDual) {
      if (Number.isFinite(Number(item.subtotalLocal)) && Number(item.subtotalLocal) > 0) {
        return formatSecondary(item.subtotalLocal);
      }
      if (Number.isFinite(Number(item.subtotalPrimary)) && Number(detail.rateValue) > 0) {
        return formatSecondary(Number(item.subtotalPrimary) * Number(detail.rateValue));
      }
      const qty = Number(item.quantity) || 0;
      const unitLocal = Number(item.unitPriceLocal) || ((Number(item.unitPricePrimary) || 0) * (Number(detail.rateValue) || 0));
      return formatSecondary(qty * unitLocal);
    }
    return formatPrimary(item.subtotalPrimary ?? item.subtotalLocal ?? 0);
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      maxWidth="660px"
      hideHeader
      className="odm-modal"
      ariaLabel={ariaLabel || detailTitle}
    >
      {/* Header Band */}
      <div className="odm-header">
        <div className="odm-header-left">
          <span className="odm-badge-icon" aria-hidden="true">
            <ReceiptText size={20} />
          </span>
          <div className="odm-title-block">
            <div className="odm-title-row">
              <h2 className="odm-title">{detailTitle}</h2>
              {detail.documentLabel && (
                <span className="odm-document-pill">{detail.documentLabel}</span>
              )}
              {detail.statusLabel && (
                <span className={`odm-status-pill is-${statusTone}`}>
                  {statusTone === 'success' && <CheckCircle2 size={13} aria-hidden="true" />}
                  {detail.statusLabel}
                </span>
              )}
              {detail.returnBadgeLabel && (
                <span className="odm-status-pill is-info" title="Trazabilidad de devoluciones">
                  {detail.returnBadgeLabel}
                </span>
              )}
              {detail.creditBadgeLabel && (
                <span className="odm-status-pill is-credit" title="Condición de la venta">
                  Crédito
                </span>
              )}
            </div>
            {detail.subtitle && <p className="odm-subtitle">{detail.subtitle}</p>}
            {detail.creditStatusLabel && (
              <p className="odm-credit-summary">
                {detail.creditStatusLabel}
                {detail.creditBalanceLocal > 0 && (
                  <span className="odm-credit-balance">
                    {' · Saldo '}
                    {isDual
                      ? formatSecondary(detail.creditBalanceLocal)
                      : formatPrimary(detail.creditBalancePrimary)}
                  </span>
                )}
              </p>
            )}
          </div>
        </div>

        <div className="odm-header-controls">
          {showNav && (
            <>
              <button
                type="button"
                className="odm-icon-btn"
                onClick={onPrevious}
                disabled={!canGoPrevious}
                aria-label="Pedido anterior"
                title="Anterior"
              >
                <ChevronLeft size={17} />
              </button>
              <button
                type="button"
                className="odm-icon-btn"
                onClick={onNext}
                disabled={!canGoNext}
                aria-label="Pedido siguiente"
                title="Siguiente"
              >
                <ChevronRight size={17} />
              </button>
            </>
          )}
          <button
            type="button"
            className="odm-icon-btn odm-icon-btn--ghost"
            onClick={onClose}
            aria-label="Cerrar detalle"
            title="Cerrar (Esc)"
          >
            <X size={17} />
          </button>
        </div>
      </div>

      {/* Body */}
      <div className="odm-body">
        {lockBanner}
        <div className="odm-context-card">
          <div className="odm-context-col">
            <span className="odm-context-label">CLIENTE</span>
            <span className="odm-context-value" title={detail.customerName || 'Consumidor Final'}>
              {detail.customerName || 'Consumidor Final'}
            </span>
            {detail.customerDocument && (
              <span className="odm-context-sub">{detail.customerDocument}</span>
            )}
            {detail.customerPhone && (
              <span className="odm-context-sub">{detail.customerPhone}</span>
            )}
          </div>
          <div className="odm-context-col">
            <span className="odm-context-label">CAJERO</span>
            <span className="odm-context-value" title={detail.operatorName || 'Usuario Desconocido'}>
              {detail.operatorName || 'Usuario Desconocido'}
            </span>
          </div>
        </div>

        <div className="odm-section-head">
          <h3 className="odm-section-title">Artículos</h3>
          <span className="odm-items-pill">{itemCountLabel}</span>
        </div>

        {detail.isLoading ? (
          <div className="odm-state-box" role="status">
            <Loader2 size={18} className="animate-spin" aria-hidden="true" />
            <span>{detail.loadingMessage || 'Obteniendo datos...'}</span>
          </div>
        ) : detail.errorMessage ? (
          <div className="odm-state-box is-error" role="alert">
            <span>{detail.errorMessage}</span>
          </div>
        ) : items.length === 0 ? (
          <div className="odm-state-box">
            <span>Este pedido no registra artículos visibles.</span>
          </div>
        ) : (
          <div className="odm-table-wrap">
            <table className="odm-table">
              <thead>
                <tr>
                  <th>PRODUCTO</th>
                  <th className="is-center">CANT.</th>
                  {showDeliveryProgress && <th className="is-center">ENTREG.</th>}
                  {showDeliveryProgress && <th className="is-center">PEND.</th>}
                  <th className="is-right">P. UNIT.</th>
                  <th className="is-right">SUBTOTAL</th>
                </tr>
              </thead>
              <tbody>
                {items.map((item, idx) => {
                  const pendingQuantity = Number(item.pendingQuantity) || 0;

                  return (
                    <tr key={item.id ?? `${item.productName}-${idx}`}>
                      <td className="odm-item-name">{item.productName}</td>
                      <td className="is-center odm-num">
                        {formatQuantity(item.quantity)}
                        {item.unitLabel && <span className="odm-qty-unit">{item.unitLabel}</span>}
                      </td>
                      {showDeliveryProgress && (
                        <td className="is-center odm-num">{formatQuantity(item.deliveredQuantity ?? 0)}</td>
                      )}
                      {showDeliveryProgress && (
                        <td
                          className={`is-center odm-num ${pendingQuantity > 0 ? 'odm-num-pending' : 'odm-num-complete'}`}
                        >
                          {formatQuantity(pendingQuantity)}
                        </td>
                      )}
                      <td className="is-right odm-num odm-num-muted">{resolveUnitPrice(item)}</td>
                      <td className="is-right odm-num odm-num-strong">{resolveSubtotal(item)}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}

        {payments.length > 0 && (
          <section className="odm-payments">
            <div className="odm-section-head">
              <h3 className="odm-section-title">Pagos / Abonos</h3>
              <span className="odm-items-pill">
                {payments.length} {payments.length === 1 ? 'pago' : 'pagos'}
              </span>
            </div>
            <div className="odm-table-wrap">
              <table className="odm-table">
                <thead>
                  <tr>
                    <th>FECHA</th>
                    <th>MÉTODO</th>
                    <th className="is-right">{isDual ? `MONTO ${localLabel}` : 'MONTO'}</th>
                    {isDual && <th className="is-right">{`MONTO ${primaryCode}`}</th>}
                  </tr>
                </thead>
                <tbody>
                  {payments.map((payment, idx) => (
                    <tr key={payment.id ?? `payment-${idx}`}>
                      <td className="odm-num">
                        {payment.date ? new Date(payment.date).toLocaleDateString() : '—'}
                      </td>
                      <td>
                        <span className="odm-item-name">{payment.methodName || 'Método de pago'}</span>
                        {payment.reference && (
                          <span className="odm-payment-reference">Ref: {payment.reference}</span>
                        )}
                      </td>
                      <td className="is-right odm-num">{formatSecondary(payment.amountLocal || 0)}</td>
                      {isDual && (
                        <td className="is-right odm-num">{formatPrimary(payment.amountPrimary || 0)}</td>
                      )}
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </section>
        )}

        {returns.length > 0 && (
          <section className="odm-payments">
            <div className="odm-section-head">
              <h3 className="odm-section-title">Devoluciones y Notas de Crédito</h3>
              <span className="odm-items-pill">{returns.length}</span>
            </div>
            <div className="odm-returns-list">
              {returns.map((ret) => (
                <div className="odm-return-card" key={ret.id}>
                  <div>
                    <div className="odm-return-title">
                      <strong>{ret.returnNumber}</strong> · {ret.resolutionLabel}
                    </div>
                    <div className="odm-return-sub">
                      {ret.createdAtUtc ? new Date(ret.createdAtUtc).toLocaleString() : ''}
                      {ret.exchangeInvoiceNumber ? ` · Cambio Fac. N° ${String(ret.exchangeInvoiceNumber).padStart(6, '0')}` : ''}
                    </div>
                  </div>
                  <div className="odm-return-right">
                    <span className="odm-num odm-num-strong">{formatSecondary(ret.totalReturnedBsS || 0)}</span>
                    {typeof onOpenReturnTicket === 'function' && (
                      <button
                        type="button"
                        className="ent-btn ent-btn-secondary ent-btn-xs"
                        onClick={() => onOpenReturnTicket(ret.id)}
                      >
                        Ver Comprobante
                      </button>
                    )}
                  </div>
                </div>
              ))}
            </div>
          </section>
        )}
      </div>

      {/* Footer Band */}
      <div className="odm-footer">
        {hasRoundingAdjustment && (
          <div className="odm-rounding-group" data-testid="order-detail-rounding-summary">
            <div className="odm-total-row">
              <span className="odm-total-label">{detail.roundingAdjustmentLabel || 'Ajuste de redondeo'}</span>
              <span className="odm-total-values">
                <span className="odm-total-value">{formatSignedLocal(roundingAdjustment)}</span>
              </span>
            </div>
            <div className="odm-total-row">
              <span className="odm-total-label">{detail.finalPaidAmountLabel || 'Pago final'}</span>
              <span className="odm-total-values">
                <span className="odm-total-value">{formatSecondary(finalPaidAmountBsS)}</span>
              </span>
            </div>
          </div>
        )}
        <div className="odm-total-row">
          <span className="odm-total-label">{detail.primaryTotalLabel || 'Total Factura'}</span>
          <span className="odm-total-values">
            {isDual && (
              <span className="odm-total-secondary">{formatPrimary(detail.primaryTotal || 0)}</span>
            )}
            <span className="odm-total-value">
              {isDual
                ? formatSecondary(detail.localTotal || 0)
                : formatPrimary(detail.primaryTotal || detail.localTotal || 0)}
            </span>
          </span>
        </div>

        <div className="odm-footer-actions">
          <span className="odm-footer-hint">Esc para cerrar</span>
          <div className="odm-footer-action-group">
            <button type="button" className="ent-btn ent-btn-secondary" onClick={onClose}>
              Cerrar
            </button>
            {footerActions && <div className="odm-footer-primary-actions">{footerActions}</div>}
          </div>
        </div>
      </div>
    </Modal>
  );
}
