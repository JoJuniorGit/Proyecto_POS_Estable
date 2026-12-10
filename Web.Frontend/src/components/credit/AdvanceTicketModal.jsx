import { useState } from 'react';
import Modal from '../ui/Modal';
import { getCustomerAdvanceReceiptPdf } from '../../services/customerCreditApi';
import { saveReceiptBlob } from './receipts';
import { formatNumberEs } from '../../utils/formatters';
import { Download, Loader2, ReceiptText } from 'lucide-react';
import '../register/RegisterModals.css';
import './credit-advances.css';

const DEFAULT_LEGAL_NOTICE = 'Este documento acredita saldo a favor para consumos futuros; no constituye factura fiscal.';

function isPresent(value) {
  return value !== undefined && value !== null && String(value).trim() !== '';
}

function hasStructuredReceipt(ticket) {
  if (!ticket) return false;
  return isPresent(ticket.businessName)
    || isPresent(ticket.businessRif)
    || isPresent(ticket.createdAtLocalFormatted)
    || isPresent(ticket.cashierName);
}

function hasNumber(value) {
  return value !== undefined && value !== null && value !== '';
}

function TicketRow({ label, value }) {
  if (!isPresent(value)) return null;
  return (
    <div className="adv-ticket-row">
      <span>{label}</span>
      <span>{value}</span>
    </div>
  );
}

export default function AdvanceTicketModal({ isOpen, onClose, ticket }) {
  const [downloading, setDownloading] = useState(false);

  const handleDownloadPdf = async () => {
    if (!ticket?.lotId || downloading) return;
    setDownloading(true);
    try {
      const blob = await getCustomerAdvanceReceiptPdf(ticket.lotId);
      saveReceiptBlob(blob, `Comprobante_Anticipo_${ticket.receiptNumber || ticket.lotId}.pdf`);
    } finally {
      setDownloading(false);
    }
  };

  const currencySymbol = ticket?.currencySymbol || ticket?.currency || '';
  const paymentLine = [ticket?.paymentMethodName, ticket?.paymentReference]
    .filter(isPresent)
    .join(' · ');

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      title="Comprobante de anticipo"
      maxWidth="460px"
      icon={<ReceiptText size={17} />}
      iconTone="primary"
      headerExtra={isPresent(ticket?.receiptNumber) ? (
        <span className="modal-header-pill">{ticket.receiptNumber}</span>
      ) : null}
      footer={(
        <div className="adv-footer-content">
          <div className="adv-footer-actions">
            <button type="button" className="regmod-btn regmod-btn--secondary" onClick={onClose}>
              Cerrar
            </button>
            <button
              type="button"
              className="regmod-btn regmod-btn--primary"
              onClick={handleDownloadPdf}
              disabled={downloading}
              data-autofocus=""
            >
              {downloading ? <Loader2 size={15} className="animate-spin" /> : <Download size={15} />}
              {downloading ? 'Generando PDF...' : 'Descargar PDF'}
            </button>
          </div>
        </div>
      )}
    >
      {ticket && (
        <div className="adv-ticket-body">
          {hasStructuredReceipt(ticket) ? (
            <div className="adv-ticket-card" data-testid="advance-ticket-card">
              <div className="adv-ticket-business">
                <span className="adv-ticket-business-name">{ticket.businessName}</span>
                {isPresent(ticket.businessRif) && (
                  <span className="adv-ticket-business-meta">{`RIF: ${ticket.businessRif}`}</span>
                )}
                {(isPresent(ticket.businessAddress) || isPresent(ticket.businessPhone)) && (
                  <span className="adv-ticket-business-meta">
                    {[ticket.businessAddress, ticket.businessPhone].filter(isPresent).join(' · ')}
                  </span>
                )}
              </div>

              <div className="adv-ticket-divider" />

              <TicketRow label="Comprobante" value={ticket.receiptNumber} />
              <TicketRow label="Fecha" value={ticket.createdAtLocalFormatted} />
              <TicketRow label="Cajero" value={ticket.cashierName} />
              <TicketRow label="Cliente" value={ticket.customerName} />
              <TicketRow label="Documento" value={ticket.customerCedulaOrRif} />
              <TicketRow label="Método de pago" value={paymentLine} />
              <TicketRow label="Moneda" value={ticket.currencySymbol || ticket.currency} />

              {hasNumber(ticket.amountReceived) && (
                <div className="adv-ticket-total">
                  <span>Monto recibido</span>
                  <strong>{`${currencySymbol} ${formatNumberEs(ticket.amountReceived)}`}</strong>
                </div>
              )}

              {hasNumber(ticket.balanceBefore) && (
                <TicketRow label="Saldo anterior" value={`${currencySymbol} ${formatNumberEs(ticket.balanceBefore)}`} />
              )}
              {hasNumber(ticket.balanceAfter) && (
                <TicketRow label="Saldo nuevo" value={`${currencySymbol} ${formatNumberEs(ticket.balanceAfter)}`} />
              )}
              <TicketRow label="Vigencia" value={ticket.expirationLabel} />
              <TicketRow label="Estado" value={ticket.statusLabel} />
            </div>
          ) : (
            <pre className="adv-thermal-box">{(ticket.thermalLines || []).join('\n')}</pre>
          )}

          <p className="regmod-note adv-ticket-legal">
            {ticket.legalNotice || DEFAULT_LEGAL_NOTICE}
          </p>
        </div>
      )}
    </Modal>
  );
}
