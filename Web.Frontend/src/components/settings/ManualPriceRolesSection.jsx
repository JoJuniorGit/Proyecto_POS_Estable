import { useCallback, useEffect, useState } from 'react';
import { ShieldCheck } from 'lucide-react';
import { api } from '../../services/api';

export function buildManualPriceRolesPayload({ managerAllowed, cashierAllowed }) {
  const roles = ['Admin'];
  if (managerAllowed) roles.push('Manager');
  if (cashierAllowed) roles.push('Cashier');
  return roles;
}

export default function ManualPriceRolesSection({ isAdmin }) {
  const [managerAllowed, setManagerAllowed] = useState(true);
  const [cashierAllowed, setCashierAllowed] = useState(false);
  const [busy, setBusy] = useState(false);
  const [status, setStatus] = useState('');
  const [error, setError] = useState('');

  const loadPolicy = useCallback(async (signal) => {
    if (!isAdmin) return;
    try {
      const data = await api.get('/api/settings/manual-price-override-roles', signal);
      const roles = Array.isArray(data?.allowedRoles) ? data.allowedRoles : ['Admin', 'Manager'];
      setManagerAllowed(roles.some((r) => String(r).toLowerCase() === 'manager'));
      setCashierAllowed(roles.some((r) => String(r).toLowerCase() === 'cashier'));
    } catch (err) {
      if (err?.name !== 'AbortError') {
        setError(err?.message || 'No se pudo cargar la política de precio manual.');
      }
    }
  }, [isAdmin]);

  useEffect(() => {
    const controller = new AbortController();
    loadPolicy(controller.signal);
    return () => controller.abort();
  }, [loadPolicy]);

  if (!isAdmin) return null;

  const saveRoles = async (nextManager, nextCashier) => {
    setBusy(true);
    setError('');
    setStatus('');
    const allowedRoles = buildManualPriceRolesPayload({
      managerAllowed: nextManager,
      cashierAllowed: nextCashier,
    });
    try {
      const updated = await api.put('/api/settings/manual-price-override-roles', { allowedRoles });
      const roles = Array.isArray(updated?.allowedRoles) ? updated.allowedRoles : allowedRoles;
      setManagerAllowed(roles.some((r) => String(r).toLowerCase() === 'manager'));
      setCashierAllowed(roles.some((r) => String(r).toLowerCase() === 'cashier'));
      setStatus('Guardado');
    } catch (err) {
      setError(err?.message || 'No se pudo guardar la política de precio manual.');
      await loadPolicy();
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="set-card" data-testid="settings-manual-price-roles-section" style={{ marginBottom: '16px' }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '12px', marginBottom: '12px' }}>
        <div className="set-critical-main">
          <span className="set-card-icon" aria-hidden="true">
            <ShieldCheck size={18} />
          </span>
          <div>
            <h3 className="set-card-title">Permisos de Precio Manual</h3>
            <p className="set-card-subtitle">
              Define qué roles pueden fijar precio manual directo en POS sin solicitar aprobación.
            </p>
          </div>
        </div>
        {status && (
          <span style={{ fontSize: '12px', fontWeight: 600, color: '#15803d' }} data-testid="manual-price-roles-status">
            {status}
          </span>
        )}
      </div>

      <div style={{ display: 'flex', flexWrap: 'wrap', gap: '18px', alignItems: 'center' }}>
        <label style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', fontSize: '13px', opacity: 0.75 }}>
          <input type="checkbox" checked disabled readOnly data-testid="manual-price-role-admin" />
          <span>Administrador (siempre activo)</span>
        </label>

        <label style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', fontSize: '13px', cursor: 'pointer' }}>
          <input
            type="checkbox"
            checked={managerAllowed}
            disabled={busy}
            data-testid="manual-price-role-manager"
            onChange={(e) => {
              const next = e.target.checked;
              setManagerAllowed(next);
              saveRoles(next, cashierAllowed);
            }}
          />
          <span>Supervisor / Gerente</span>
        </label>

        <label style={{ display: 'inline-flex', alignItems: 'center', gap: '8px', fontSize: '13px', cursor: 'pointer' }}>
          <input
            type="checkbox"
            checked={cashierAllowed}
            disabled={busy}
            data-testid="manual-price-role-cashier"
            onChange={(e) => {
              const next = e.target.checked;
              setCashierAllowed(next);
              saveRoles(managerAllowed, next);
            }}
          />
          <span>Cajero</span>
        </label>
      </div>

      {error && (
        <p role="alert" style={{ marginTop: '8px', marginBottom: 0, fontSize: '12.5px', color: '#dc2626' }}>
          {error}
        </p>
      )}
    </div>
  );
}
