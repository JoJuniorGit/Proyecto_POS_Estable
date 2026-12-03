import { useState } from 'react';
import { ReceiptText } from 'lucide-react';
import { useAuth } from '../context/AuthContext';
import { useInvoicingEnabled } from '../context/InvoicingContext';
import { normalizeRole } from '../navigation/roleViews';

export default function SettingsInvoicing({ setMessage }) {
  const { user } = useAuth();
  const { enabled, loading, setEnabled } = useInvoicingEnabled();
  const [saving, setSaving] = useState(false);
  const canManage = normalizeRole(user?.role) === 'Admin';

  const handleToggle = async (event) => {
    const next = event.target.checked;
    setSaving(true);
    try {
      await setEnabled(next);
      setMessage?.({
        type: 'success',
        text: next
          ? 'Facturación activada: el comprobante se rotula "Factura" y el cierre usa la hora actual.'
          : 'Facturación desactivada: el comprobante se rotula "Comprobante" y el cierre permite elegir la hora de corte.',
      });
    } catch (err) {
      setMessage?.({
        type: 'danger',
        text: err?.message || 'No se pudo guardar la configuración de facturación.',
      });
    } finally {
      setSaving(false);
    }
  };

  return (
    <section className="set-card">
      <header className="set-card-head">
        <span className="set-card-icon" aria-hidden="true">
          <ReceiptText size={18} />
        </span>
        <div className="set-card-heading">
          <h3 className="set-card-title">Ventas y Facturación</h3>
          <p className="set-card-subtitle">
            Defina si el punto de venta emite factura propia o un comprobante interno no fiscal.
          </p>
        </div>
        <div className="set-card-head-actions">
          <span className="ent-pill">{canManage ? 'Solo Admin' : 'Solo lectura'}</span>
        </div>
      </header>

      <div className="set-check-field">
        <label className="set-check-label" title={canManage ? 'Activar o desactivar la facturación propia' : 'Requiere rol Admin'}>
          <input
            type="checkbox"
            checked={enabled}
            onChange={handleToggle}
            disabled={!canManage || loading || saving}
            aria-describedby="settings-invoicing-help"
          />
          <span>Emitir factura propia</span>
        </label>
      </div>

      <p id="settings-invoicing-help" className="set-card-subtitle">
        {enabled
          ? 'Encendida: se emite "Factura N°" y el cierre de caja usa la hora actual.'
          : 'Apagada: se emite "Comprobante" y el cierre de caja permite elegir la hora de corte; las ventas posteriores pasan al día de negocio siguiente.'}
      </p>
    </section>
  );
}
