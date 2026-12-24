import React, { useCallback, useEffect, useRef, useState } from 'react';
import { ClipboardList, Loader2, RefreshCw } from 'lucide-react';
import RoleGuard from '../navigation/RoleGuard';
import EnterprisePageHeader from '../components/ui/enterprise/EnterprisePageHeader';
import { useMonetaryProfile } from '../context/MonetaryProfileContext';
import { getSalesAudit } from '../services/auditApi';
import './AuditPage.css';

export const AUDIT_GROUP_DEFS = Object.freeze([
  Object.freeze({ key: 'punto', label: 'Punto' }),
  Object.freeze({ key: 'biopago', label: 'Biopago' }),
  Object.freeze({ key: 'transferencia-pago-movil', label: 'Transferencia / Pago Móvil' }),
]);

function toNumber(value) {
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : 0;
}

/**
 * Garantiza las tres listas en orden (Punto, Biopago, Transferencia / Pago Móvil), con items
 * y totales numéricos aunque el backend omita un grupo o un total.
 * @param {Array<object>|undefined|null} rawGroups
 */
export function normalizeAuditGroups(rawGroups) {
  const source = Array.isArray(rawGroups) ? rawGroups : [];
  return AUDIT_GROUP_DEFS.map((definition) => {
    const found = source.find(
      (group) => String(group?.key ?? '').toLowerCase() === definition.key,
    );
    const items = Array.isArray(found?.items) ? found.items : [];
    const hasTotalUsd = found?.totalAmountUsd !== undefined && found?.totalAmountUsd !== null;
    const hasTotalBsS = found?.totalAmountBsS !== undefined && found?.totalAmountBsS !== null;
    return {
      key: definition.key,
      label: found?.label || definition.label,
      count: items.length,
      totalAmountUsd: hasTotalUsd
        ? toNumber(found.totalAmountUsd)
        : items.reduce((sum, item) => sum + toNumber(item?.amountUsd), 0),
      totalAmountBsS: hasTotalBsS
        ? toNumber(found.totalAmountBsS)
        : items.reduce((sum, item) => sum + toNumber(item?.amountBsS), 0),
      items,
    };
  });
}

/** Fecha/hora local de Venezuela `dd/MM/yyyy HH:mm` a partir del instante UTC del pago. */
export function formatAuditDateTime(value) {
  if (!value) return '—';
  const date = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(date.getTime())) return '—';

  try {
    const parts = new Intl.DateTimeFormat('es-VE', {
      timeZone: 'America/Caracas',
      day: '2-digit',
      month: '2-digit',
      year: 'numeric',
      hour: '2-digit',
      minute: '2-digit',
      hourCycle: 'h23',
    }).formatToParts(date);
    const pick = (type) => parts.find((part) => part.type === type)?.value ?? '';
    const day = pick('day');
    const month = pick('month');
    const year = pick('year');
    const hour = pick('hour');
    const minute = pick('minute');
    if (!day || !month || !year || !hour || !minute) return '—';
    return `${day}/${month}/${year} ${hour}:${minute}`;
  } catch {
    return '—';
  }
}

/** Día de negocio `yyyy-MM-dd` (o ISO) como `dd/MM/yyyy`. */
export function formatAuditBusinessDay(value) {
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(String(value ?? ''));
  return match ? `${match[3]}/${match[2]}/${match[1]}` : '—';
}

export function closureLabel(closure) {
  const day = formatAuditBusinessDay(closure?.businessDay);
  const closedAt = formatAuditDateTime(closure?.closedAtUtc);
  const cashier = String(closure?.cashierName ?? '').trim() || 'Cajero Activo';
  return `Caja ${day} · Cerrada ${closedAt} · ${cashier}`;
}

export function closureSummary(closure) {
  return `Caja del ${formatAuditBusinessDay(closure?.businessDay)} · Cerrada ${formatAuditDateTime(closure?.closedAtUtc)} · ${String(closure?.cashierName ?? '').trim() || 'Cajero Activo'}`;
}

export function auditPaymentDisplay(item) {
  const invoice = item?.invoiceNumber;
  if (invoice !== null && invoice !== undefined && String(invoice).trim() !== '') {
    return `Factura N° ${invoice}`;
  }
  return `Venta #${item?.saleId ?? ''}`;
}

export default function AuditPage() {
  return (
    <RoleGuard view="audit">
      <AuditPageContent />
    </RoleGuard>
  );
}

export function AuditPageContent() {
  const { formatPrimary, formatSecondary } = useMonetaryProfile();
  const [closures, setClosures] = useState([]);
  const [selectedId, setSelectedId] = useState(null);
  const [selectedClosure, setSelectedClosure] = useState(null);
  const [groups, setGroups] = useState(() => normalizeAuditGroups([]));
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(null);
  const requestRef = useRef(null);
  const selectedIdRef = useRef(null);

  const load = useCallback(async (closureId) => {
    if (typeof AbortController === 'function') {
      requestRef.current?.abort();
    }
    const controller = typeof AbortController === 'function' ? new AbortController() : null;
    requestRef.current = controller;

    setLoading(true);
    setError(null);
    try {
      const data = await getSalesAudit(closureId, controller?.signal);
      if (controller?.signal?.aborted) return;

      const nextClosures = Array.isArray(data?.closures) ? data.closures : [];
      const nextSelected = data?.selectedClosure ?? null;
      const nextSelectedId = nextSelected?.id ?? null;
      selectedIdRef.current = nextSelectedId;
      setClosures(nextClosures);
      setSelectedId(nextSelectedId);
      setSelectedClosure(nextSelected);
      setGroups(normalizeAuditGroups(data?.groups));
    } catch (err) {
      if (err?.name === 'AbortError' || controller?.signal?.aborted) return;
      setError(err?.message || 'No se pudo cargar la Auditoría.');
    } finally {
      if (!controller?.signal?.aborted) {
        setLoading(false);
      }
    }
  }, []);

  useEffect(() => {
    load(null);
    return () => {
      requestRef.current?.abort();
    };
  }, [load]);

  const handleClosureChange = (event) => {
    const nextId = Number(event.target.value);
    if (!Number.isFinite(nextId) || nextId <= 0) return;
    selectedIdRef.current = nextId;
    setSelectedId(nextId);
    load(nextId);
  };

  const handleRefresh = () => {
    load(selectedIdRef.current);
  };

  return (
    <div className="ent-page audit-page">
      <EnterprisePageHeader
        icon={ClipboardList}
        title="Auditoría"
        subtitle="Ventas de la última caja cerrada separadas por Punto, Biopago y Transferencia / Pago Móvil."
        actions={(
          <button
            type="button"
            className="ent-btn ent-btn-secondary ent-btn-sm"
            onClick={handleRefresh}
            disabled={loading}
          >
            <RefreshCw size={15} className={loading ? 'animate-spin' : ''} aria-hidden="true" />
            Actualizar
          </button>
        )}
      />

      <section className="ent-toolbar-card audit-toolbar" aria-label="Selector de caja cerrada">
        <div className="audit-toolbar-field">
          <label className="ent-field-label" htmlFor="audit-closure-select">Caja cerrada</label>
          <select
            id="audit-closure-select"
            className="ent-select audit-closure-select"
            value={selectedId ?? ''}
            onChange={handleClosureChange}
            disabled={loading || closures.length === 0}
          >
            {closures.length === 0
              ? <option value="">Sin cajas cerradas</option>
              : closures.map((closure) => (
                <option key={closure.id} value={closure.id}>{closureLabel(closure)}</option>
              ))}
          </select>
          <p className="audit-closure-summary">
            {selectedClosure ? closureSummary(selectedClosure) : 'Sin caja cerrada seleccionada.'}
          </p>
        </div>
        {loading ? (
          <span className="audit-loading" role="status">
            <Loader2 size={15} className="animate-spin" aria-hidden="true" />
            Cargando…
          </span>
        ) : null}
      </section>

      {error ? <div className="audit-alert" role="alert">{error}</div> : null}

      {!loading && !error && closures.length === 0 ? (
        <section className="ent-card audit-empty-state">
          <strong>No hay cajas cerradas registradas</strong>
          <span>Cierre una caja para revisar sus ventas por medio de pago.</span>
        </section>
      ) : null}

      {closures.length > 0 ? (
        <div className="audit-groups">
          {groups.map((group) => (
            <section key={group.key} className="ent-card audit-group" aria-label={group.label}>
              <header className="audit-group-head">
                <div>
                  <h2 className="audit-group-title">{group.label}</h2>
                  <p className="audit-group-count">{group.count === 1 ? '1 pago' : `${group.count} pagos`}</p>
                </div>
                <div className="audit-group-totals">
                  <span className="audit-group-total-local">{formatSecondary(group.totalAmountBsS)}</span>
                  <span className="audit-group-total-primary">{formatPrimary(group.totalAmountUsd)}</span>
                </div>
              </header>

              <div className="audit-group-list" tabIndex={0}>
                {group.items.length === 0 ? (
                  <p className="audit-empty-group">Sin pagos en esta caja.</p>
                ) : (
                  <ul className="audit-items">
                    {group.items.map((item, index) => (
                      <li
                        key={`${item.saleId}-${item.referenceNumber ?? 'noref'}-${index}`}
                        className="audit-item"
                      >
                        <div className="audit-item-top">
                          <span className="audit-item-sale">{auditPaymentDisplay(item)}</span>
                          <span className="audit-item-amount">{formatSecondary(item.amountBsS)}</span>
                        </div>
                        <p className="audit-item-meta">{formatAuditDateTime(item.paymentDateUtc)}</p>
                        <p className="audit-item-customer">{String(item.customerName ?? '').trim() || 'Consumidor Final'}</p>
                        <div className="audit-item-bottom">
                          <span className="audit-item-method">{item.paymentMethodName}</span>
                          <span className="audit-item-usd">{formatPrimary(item.amountUsd)}</span>
                        </div>
                        <div className="audit-item-ref">
                          <span>Ref: {String(item.referenceNumber ?? '').trim() || 'Sin referencia'}</span>
                          {item.isCashAdvance ? <span className="audit-advance-pill">Adelanto</span> : null}
                        </div>
                      </li>
                    ))}
                  </ul>
                )}
              </div>
            </section>
          ))}
        </div>
      ) : null}
    </div>
  );
}
