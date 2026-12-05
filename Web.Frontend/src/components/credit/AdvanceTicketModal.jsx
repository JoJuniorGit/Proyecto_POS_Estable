import { useState } from 'react';
import Modal from '../ui/Modal';
import { getCustomerAdvanceReceiptPdf } from '../../services/customerCreditApi';
import { saveReceiptBlob } from './receipts';
import { Download, Loader2 } from 'lucide-react';
import './credit-advances.css';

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

  return (
    <Modal isOpen={isOpen} onClose={onClose} title={`Comprobante ${ticket?.receiptNumber || ''}`} maxWidth="460px">
      {ticket && (
        <div>
          <pre className="adv-thermal-box">{(ticket.thermalLines || []).join('\n')}</pre>
          <p className="text-xs text-muted mt-2" style={{ textAlign: 'center' }}>{ticket.legalNotice}</p>
          <div className="credit-modal-actions mt-3">
            <button type="button" className="btn btn-outline" onClick={onClose}>Cerrar</button>
            <button type="button" className="btn btn-primary" onClick={handleDownloadPdf} disabled={downloading}>
              {downloading ? <><Loader2 size={15} className="animate-spin" /> Generando PDF...</> : <><Download size={15} /> Descargar PDF</>}
            </button>
          </div>
        </div>
      )}
    </Modal>
  );
}
