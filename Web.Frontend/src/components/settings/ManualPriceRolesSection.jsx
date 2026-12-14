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
    const allowedRoles = buildManualPriceRolesPayload({
      managerAllowed: nextManager,
      cashierAllowed: nextCashier,
    });
    try {
      const updated = await api.put('/api/settings/manual-price-override-roles', { allowedRoles });
      const roles = Array.isArray(updated?.allowedRoles) ? updated.allowedRoles : allowedRoles;
      setManagerAllowed(roles.some((r) => String(r).toLowerCase() === 'manager'));
      setCashierAllowed(roles.some((r) => String(r).toLowerCase() === 'cashier'));
    } catch (err) {
      setError(err?.message || 'No se pudo guardar la política de precio manual.');
      await loadPolicy();
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="set-card" data-testid="settings-manual-price-roles-section">
      <header className="set-card-head">
        <span className="set-card-icon" aria-hidden="true">
          <ShieldCheck size={18} />
        </span>
        <div className="set-card-heading">
          <h3 className="set-card-title">Permisos de Precio Manual</h3>
          <p className="set-card-subtitle">
            Define qué roles pueden fijar precio manual directo en POS sin solicitar aprobación.
          </p>
        </div>
        <div className="set-card-head-actions">
          <span className="ent-pill" data-testid="manual-price-roles-status">
            Autoguardado
          </span>
        </div>
      </header>

      <div className="set-check-row">
        <label className="set-check-label set-check-label--locked">
          <input
            type="checkbox"
            className="set-enterprise-checkbox"
            checked
            disabled
            readOnly
            data-testid="manual-price-role-admin"
          />
          <span>Administrador (siempre activo)</span>
        </label>

        <label className="set-check-label">
          <input
            type="checkbox"
            className="set-enterprise-checkbox"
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

        <label className="set-check-label">
          <input
            type="checkbox"
            className="set-enterprise-checkbox"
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
        <p className="set-callout set-callout--danger set-inline-error" role="alert">
          {error}
        </p>
      )}
    </div>
  );
}
