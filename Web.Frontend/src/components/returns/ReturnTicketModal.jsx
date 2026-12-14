import { useState } from 'react';
import { Download, Loader2, ReceiptText, X } from 'lucide-react';
import Modal from '../ui/Modal';
import { getReturnReceiptPdf } from '../../services/salesReturnApi';
import { saveReceiptBlob } from '../credit/receipts';
import { formatDate, formatNumberEs, formatTime } from '../../utils/formatters';
import { roundBs } from '../../utils/money';
import '../register/RegisterModals.css';
import '../credit/credit-advances.css';
import './salesReturns.css';
import './ReturnTicketModal.css';

export function formatReturnTicketLines(ticket) {
  if (!ticket) return '';
  const lines = [
    ticket.companyName || 'COMMANDCENTER POS',
    ...(ticket.companyRif ? [`RIF: ${ticket.companyRif}`] : []),
    '========================================',
    `COMPROBANTE DE DEVOLUCIÓN: ${ticket.returnNumber || ''}`,
    ticket.originalInvoiceNumber
      ? `Factura origen N° ${String(ticket.originalInvoiceNumber).padStart(6, '0')}`
      : `Venta origen #${ticket.originalOrderId}`,
    ticket.createdAtUtc ? `Fecha: ${formatDate(ticket.createdAtUtc)}, ${formatTime(ticket.createdAtUtc)}` : null,
    `Cliente: ${ticket.customerName || 'CLIENTE GENERAL'} (${ticket.customerCedula || 'V-00000000'})`,
    `Operador: ${ticket.cashierName || 'Sistema'}`,
    ticket.authorizerName ? `Autorizado por: ${ticket.authorizerName}` : null,
    `Motivo: ${ticket.reasonLabel || ''}`,
    ticket.notes ? `Obs.: ${ticket.notes}` : null,
    '----------------------------------------',
  ].filter(Boolean);

  for (const item of ticket.items || []) {
    const qtyParts = [];
    if (Number(item.goodConditionQty) > 0) qtyParts.push(`Reing:${item.goodConditionQty}`);
    if (Number(item.damagedMermaQty) > 0) qtyParts.push(`Merma:${item.damagedMermaQty}`);
    if (Number(item.custodyReleasedQty) > 0) qtyParts.push(`Cust:${item.custodyReleasedQty}`);
    lines.push(`${item.productName} (${qtyParts.join(', ')})`);
    lines.push(`  Subtotal: Bs.S ${formatNumberEs(Number(item.lineTotalBsS || 0), 2, 'Venezuelan')}`);
  }

  lines.push('----------------------------------------');
  lines.push(`TOTAL DEVUELTO: Bs.S ${formatNumberEs(Number(ticket.totalReturnedBsS || 0), 2, 'Venezuelan')}`);
  if (Number(ticket.cxcDebtReducedUsd) > 0) {
    // Bs.S principal + equivalencia USD con la tasa congelada del ticket (local / USD).
    const cxcUsd = Number(ticket.cxcDebtReducedUsd) || 0;
    const totalUsd = Number(ticket.totalReturnedUsd) || 0;
    const rate = totalUsd > 0 ? (Number(ticket.totalReturnedBsS) || 0) / totalUsd : 0;
    const cxcLocal = rate > 0 ? roundBs(cxcUsd * rate) : 0;
    const localSymbol = ticket.localCurrencySymbol || 'Bs.S';

    lines.push(cxcLocal > 0
      ? `Abonado a deuda CxC: ${localSymbol} ${formatNumberEs(cxcLocal, 2, 'Venezuelan')} (USD ${formatNumberEs(cxcUsd, 2, 'Venezuelan')})`
      : `Abonado a deuda CxC: $ ${formatNumberEs(cxcUsd, 2, 'Venezuelan')}`);
  }
  if (Number(ticket.creditNoteGeneratedBsS) > 0) {
    lines.push(`Nota de Crédito VES: Bs.S ${formatNumberEs(Number(ticket.creditNoteGeneratedBsS), 2, 'Venezuelan')}`);
    if (ticket.creditLotReceiptNumber) {
      lines.push(`Recibo Billetera: ${ticket.creditLotReceiptNumber}`);
    }
  }
  if (ticket.exchangeInvoiceNumber) {
    lines.push(`Cambio Factura: N° ${String(ticket.exchangeInvoiceNumber).padStart(6, '0')}`);
  }
  lines.push(`Resolución: ${ticket.resolutionLabel || ''}`);
  lines.push('========================================');
  lines.push('Política: Cero reembolso en efectivo.');

  return lines.join('\n');
}

export default function ReturnTicketModal({ isOpen, onClose, ticket }) {
  const [downloading, setDownloading] = useState(false);
  const [downloadError, setDownloadError] = useState(null);

  const handleDownloadPdf = async () => {
    if (!ticket?.returnId || downloading) return;
    setDownloading(true);
    setDownloadError(null);
    try {
      const blob = await getReturnReceiptPdf(ticket.returnId);
      saveReceiptBlob(blob, `Devolucion_${ticket.returnNumber || ticket.returnId}.pdf`);
    } catch (err) {
      setDownloadError(err?.message || 'No se pudo descargar el PDF del comprobante.');
    } finally {
      setDownloading(false);
    }
  };

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      maxWidth="470px"
      className="rt-modal-shell"
      hideHeader
      ariaLabel="Comprobante de devolución"
      footer={(
        <>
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
            {downloading ? <><Loader2 size={15} className="animate-spin" /> Generando PDF...</> : <><Download size={15} /> Descargar PDF</>}
          </button>
        </>
      )}
    >
      <div className="rt-header">
        <div className="rt-header-left">
          <span className="rt-badge-icon" aria-hidden="true">
            <ReceiptText size={20} />
          </span>
          <div className="rt-title-row">
            <h2 className="rt-title">Comprobante de devolución</h2>
            {ticket?.returnNumber && (
              <span className="modal-header-pill">{ticket.returnNumber}</span>
            )}
          </div>
        </div>
        <button
          type="button"
          className="rt-close-btn"
          onClick={onClose}
          aria-label="Cerrar"
          title="Cerrar (Esc)"
        >
          <X size={17} />
        </button>
      </div>
      <div className="rt-body">
        {ticket && (
          <div>
            <pre className="adv-thermal-box">{formatReturnTicketLines(ticket)}</pre>
            {downloadError && <div className="alert alert-danger mt-2">{downloadError}</div>}
          </div>
        )}
      </div>
    </Modal>
  );
}
