import { useEffect } from 'react';
import { CheckCircle2, Clock, Check } from 'lucide-react';
import '../ui/SuccessScreen.css';

export default function SuccessScreen({ 
  invoiceNumber, 
  title = "¡Venta Completada!",
  badgeText,
  message = "La transacción fue registrada exitosamente en el sistema.",
  buttonText = "Aceptar",
  type = "checkout",
  onClose 
}) {
  useEffect(() => {
    const timer = setTimeout(() => {
      onClose();
    }, 4500);

    const handleKeyDown = (e) => {
      if (e.key === 'Enter' || e.key === 'Escape') {
        e.preventDefault();
        onClose();
      }
    };
    window.addEventListener('keydown', handleKeyDown);

    return () => {
      clearTimeout(timer);
      window.removeEventListener('keydown', handleKeyDown);
    };
  }, [onClose]);

  const displayBadge = badgeText || (invoiceNumber ? `Factura N° ${invoiceNumber.toString().padStart(6, '0')}` : null);

  return (
    <div className="success-overlay" onClick={onClose}>
      <div className="success-modal card text-center" onClick={(e) => e.stopPropagation()}>
        <div className="success-icon-wrapper">
          {type === 'hold' ? (
            <Clock size={72} className="success-icon animate-bounce-short ss-icon-accent" />
          ) : (
            <CheckCircle2 size={72} className="success-icon animate-bounce-short ss-icon-success" />
          )}
        </div>
        <h2 className="success-title">{title}</h2>
        {displayBadge && (
          <div className="success-invoice-badge">
            {displayBadge}
          </div>
        )}
        <p className="success-text mt-2">
          {message}
        </p>

        <button
          type="button"
          className="btn btn-primary btn-block ss-actions-btn"
          onClick={onClose}
          autoFocus
        >
          <Check size={18} aria-hidden="true" />
          {buttonText}
        </button>

        <p className="ss-enter-hint">Enter para continuar</p>
      </div>
    </div>
  );
}
