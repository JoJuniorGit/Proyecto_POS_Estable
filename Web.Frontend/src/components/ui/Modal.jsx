import { useEffect, useId, useRef } from 'react';
import { X } from 'lucide-react';
import { registerOpenModal } from '../../utils/modalRegistry';

export default function Modal({
  isOpen,
  onClose,
  title,
  children,
  maxWidth = '500px',
  overflowVisible = false,
  hideHeader = false,
  className = '',
  ariaLabel = '',
}) {
  const modalRef = useRef(null);
  const registrationRef = useRef(null);
  const onCloseRef = useRef(onClose);
  const titleId = useId();

  // La identidad de onClose cambia con cada render del dueño; el efecto de foco no debe
  // re-suscribirse por eso o devolvería el foco al abridor en cada tecla.
  useEffect(() => {
    onCloseRef.current = onClose;
  }, [onClose]);

  useEffect(() => {
    if (!isOpen) return undefined;

    const registration = registerOpenModal();
    registrationRef.current = registration;
    return () => {
      registrationRef.current = null;
      registration();
    };
  }, [isOpen]);

  useEffect(() => {
    if (!isOpen) return;

    // W02: recordar el elemento que tenía el foco para restaurarlo al cerrar.
    const previouslyFocused = document.activeElement;

    function handleKeyDown(e) {
      if (e.key === 'Escape') {
        if (registrationRef.current?.isTopmost()) {
          onCloseRef.current?.();
        }
        return;
      }

      // Solo el modal que está encima captura foco y atajos.
      if (!registrationRef.current?.isTopmost()) return;

      if (e.key === 'Tab' && modalRef.current) {
        const focusableElements = modalRef.current.querySelectorAll(
          'button, [href], input, select, textarea, [tabindex]:not([tabindex="-1"])'
        );
        if (focusableElements.length === 0) return;

        const firstElement = focusableElements[0];
        const lastElement = focusableElements[focusableElements.length - 1];

        if (e.shiftKey) {
          if (document.activeElement === firstElement) {
            e.preventDefault();
            lastElement.focus();
          }
        } else {
          if (document.activeElement === lastElement) {
            e.preventDefault();
            firstElement.focus();
          }
        }
      }
    }

    const timer = setTimeout(() => {
      if (modalRef.current) {
        const autofocus = modalRef.current.querySelector('[data-autofocus]:not(:disabled)');
        const focusable = autofocus
          || modalRef.current.querySelector('button, [href], input, select, textarea, [tabindex]:not([tabindex="-1"])');
        if (focusable) focusable.focus();
      }
    }, 50);

    window.addEventListener('keydown', handleKeyDown);
    return () => {
      window.removeEventListener('keydown', handleKeyDown);
      clearTimeout(timer);
      // W02: restaurar el foco al elemento que abrió el modal.
      if (previouslyFocused && typeof previouslyFocused.focus === 'function') {
        previouslyFocused.focus();
      }
    };
  }, [isOpen]);

  if (!isOpen) return null;

  return (
    <div className="modal-overlay" onClick={onClose}>
      <div
        ref={modalRef}
        role="dialog"
        aria-modal="true"
        aria-labelledby={ariaLabel ? undefined : titleId}
        aria-label={ariaLabel || undefined}
        tabIndex={-1}
        className={`modal-container card${className ? ` ${className}` : ''}`}
        style={{ maxWidth, overflow: overflowVisible ? 'visible' : 'auto' }}
        onClick={(e) => e.stopPropagation()}
      >
        {!hideHeader && (
          <div className="modal-header">
            <h3 id={titleId} className="modal-title">{title}</h3>
            <button type="button" className="modal-close-btn" onClick={onClose} aria-label="Cerrar">
              <X size={18} />
            </button>
          </div>
        )}
        <div className="modal-body">
          {children}
        </div>
      </div>
    </div>
  );
}
