import { useCallback, useEffect, useRef, useState } from 'react';
import {
  executeIdempotentAttempt,
  getCustomerCreditDetail,
  getCustomerCredits,
  getCustomerAdvanceReceiptPdf,
  getCustomerAdvanceTicket,
  voidCustomerAdvance,
} from '../../services/customerCreditApi';
import { saveReceiptBlob } from './receipts';
import { formatDateVe, resolveCreditPocketProfile } from './creditLogic';
import { formatNumberEs } from '../../utils/formatters';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import {
  displayCurrencyCode,
  MONETARY_MODE_DUAL,
  normalizeCurrencyCode,
} from '../../utils/monetaryProfile';
import { createIdempotentAttemptHolder, generateIdempotencyKey } from '../../utils/idempotency';
import Modal from '../ui/Modal';
import EnterprisePagination from '../ui/enterprise/EnterprisePagination';
import RegisterAdvanceModal from './RegisterAdvanceModal';
import AdvanceCashRefundModal from './AdvanceCashRefundModal';
import AdvanceTicketModal from './AdvanceTicketModal';
import {
  AlertTriangle,
  Download,
  FileText,
  Loader2,
  Plus,
  Search,
  Trash2,
  Wallet,
  X,
} from 'lucide-react';
import './credit-advances.css';

const STATUS_OPTIONS = [
  { value: 'WithActiveBalance', label: 'Con saldo activo' },
  { value: 'ExpiringSoon', label: 'Próximos a vencer' },
  { value: 'Expired', label: 'Con lotes vencidos' },
  { value: 'Voided', label: 'Con anulaciones' },
  { value: 'All', label: 'Todos los clientes' },
];

// S1: aliases tolerantes del DTO real y de fixtures dev; la prioridad conserva el conteo del
// backend (`activeLotCount`) sin dejar la celda vacía cuando llega otra forma del payload.
export function resolveActiveLotCount(item) {
  if (!item || typeof item !== 'object') return 0;

  if (item.activeLotsCount != null) {
    const count = Number(item.activeLotsCount);
    if (Number.isFinite(count) && count >= 0) return Math.trunc(count);
  }

  if (Array.isArray(item.activeLots)) return item.activeLots.length;

  if (item.lotCount != null) {
    const count = Number(item.lotCount);
    if (Number.isFinite(count) && count >= 0) return Math.trunc(count);
  }

  if (item.activeLotCount != null) {
    const count = Number(item.activeLotCount);
    if (Number.isFinite(count) && count >= 0) return Math.trunc(count);
  }

  return 0;
}

export function formatActiveLotCount(count) {
  const value = Number(count);
  if (!Number.isFinite(value) || value <= 0) return '—';
  return value === 1 ? '1 lote' : `${value} lotes`;
}

export function resolveAdvanceStatus(item = {}) {
  const statusText = String(item.statusLabel ?? item.status ?? '').trim().toLowerCase();
  const balanceLocal = Number(item.balanceLocal);
  const balanceUsd = Number(item.balanceUsd);
  const hasMoney = (Number.isFinite(balanceLocal) && balanceLocal > 0)
    || (Number.isFinite(balanceUsd) && balanceUsd > 0);
  const textSaysActive = statusText.includes('activo') || statusText.includes('con saldo');
  // `hasActiveBalance` explícito manda sobre los aliases; sin él, cualquier señal de saldo activa
  // (incluido un lote próximo a vencer, que por definición sigue vigente).
  const hasActiveBalance = typeof item.hasActiveBalance === 'boolean'
    ? item.hasActiveBalance
    : item.hasExpiringSoon === true || resolveActiveLotCount(item) > 0 || hasMoney || textSaysActive;

  if (!hasActiveBalance) return { label: 'Sin saldo', tone: 'slate' };
  if (item.hasExpiringSoon === true || statusText.includes('por vencer')) {
    return { label: 'Por vencer', tone: 'amber' };
  }
  return { label: 'Activo', tone: 'emerald' };
}

/**
 * S3: en `Single` solo existe la moneda primaria. Si no es USD, la columna USD y el filtro de
 * monedas desaparecen y el saldo local se pinta con el bolsillo primario.
 */
export function resolveAdvanceCurrencyView(profile = {}) {
  const isDual = profile?.mode === MONETARY_MODE_DUAL;
  const primaryCode = displayCurrencyCode(profile?.primaryCurrencyCode) || 'USD';
  const singleCode = isDual ? null : primaryCode;
  const singleIsUsd = !isDual && primaryCode === 'USD';
  // El backend solo proyecta el bolsillo USD cuando la primaria es USD; el local cubre
  // la moneda secundaria en Dual. Así un Dual COP no pinta una columna USD en cero.
  const primaryIsUsd = primaryCode === 'USD';

  return {
    isDual,
    singleCode,
    singleIsUsd,
    showLocalColumn: isDual || !primaryIsUsd,
    showUsdColumn: primaryIsUsd,
    showCurrencyFilter: isDual,
  };
}

export function resolveAdvanceCurrencyFilterOptions(profile = {}) {
  const pocket = resolveCreditPocketProfile(null, profile);
  const primaryLabel = displayCurrencyCode(pocket.primaryCurrencyCode) || pocket.primaryCurrencyCode;
  return [
    { value: 'ALL', label: 'Todas las monedas' },
    { value: pocket.localCurrencyCode, label: `${pocket.localCurrencyLabel} (Local)` },
    { value: pocket.primaryCurrencyCode, label: `${primaryLabel} (${pocket.primaryCurrencySymbol})` },
  ];
}

export function buildVoidAdvanceSignature(lotId, reason) {
  return JSON.stringify({
    kind: 'void-advance',
    lotId: Number(lotId) || 0,
    reason: typeof reason === 'string' ? reason.trim() : '',
  });
}

export async function submitVoidAdvanceAttempt({
  holder,
  lotId,
  reason,
  submitFn = voidCustomerAdvance,
}) {
  const trimmedReason = typeof reason === 'string' ? reason.trim() : '';
  return await executeIdempotentAttempt({
    holder,
    signature: buildVoidAdvanceSignature(lotId, trimmedReason),
    submit: (idempotencyKey) => submitFn(lotId, trimmedReason, { idempotencyKey }),
  });
}

export default function CreditReceivablesAdvancesSection({
  isActive,
  isAdmin = false,
  isElevated = false,
  onKpisChange,
}) {
  const { profile: monetaryProfile, mode, primaryCurrencyCode } = useMonetaryProfile();
  const { isDual: isDualProfile, showLocalColumn, showUsdColumn, showCurrencyFilter } = resolveAdvanceCurrencyView({
    mode,
    primaryCurrencyCode,
  });
  const pocketProfile = resolveCreditPocketProfile(null, monetaryProfile);
  const primaryLabel = displayCurrencyCode(pocketProfile.primaryCurrencyCode) || pocketProfile.primaryCurrencyCode;
  const localLabel = pocketProfile.localCurrencyLabel;
  const primarySym = pocketProfile.primaryCurrencySymbol;
  const localSym = pocketProfile.localCurrencySymbol;
  // En Single el bolsillo local es la moneda primaria: encabezado y símbolo salen de ella.
  const localHeaderLabel = isDualProfile ? localLabel : primaryLabel;
  const localRowSymbol = isDualProfile ? localSym : primarySym;
  const currencyFilterOptions = resolveAdvanceCurrencyFilterOptions(monetaryProfile);

  const [items, setItems] = useState([]);
  const [totalCount, setTotalCount] = useState(0);
  const [page, setPage] = useState(1);
  const [pageSize] = useState(25);
  const [search, setSearch] = useState('');
  const [status, setStatus] = useState('WithActiveBalance');
  const [currencyFilter, setCurrencyFilter] = useState('ALL');
  const [isLoading, setIsLoading] = useState(false);
  const [error, setError] = useState(null);
  const [notice, setNotice] = useState(null);

  const [drawerDetail, setDrawerDetail] = useState(null);
  const [drawerLoading, setDrawerLoading] = useState(false);
  const [drawerTab, setDrawerTab] = useState('lots');

  const [registerModalOpen, setRegisterModalOpen] = useState(false);
  const [registerCustomer, setRegisterCustomer] = useState(null);
  const [refundCurrency, setRefundCurrency] = useState(null);
  const [ticketModalData, setTicketModalData] = useState(null);

  const [voidLot, setVoidLot] = useState(null);
  const [voidReason, setVoidReason] = useState('');
  const [isVoiding, setIsVoiding] = useState(false);
  const voidAttemptHolderRef = useRef(null);
  const voidLockRef = useRef(false);
  if (!voidAttemptHolderRef.current) {
    voidAttemptHolderRef.current = createIdempotentAttemptHolder(() => generateIdempotencyKey('adv-void'));
  }

  useEffect(() => {
    if (!voidLot) {
      voidAttemptHolderRef.current.reset();
    }
  }, [voidLot]);

  const loadAdvances = useCallback(async () => {
    setIsLoading(true);
    setError(null);
    try {
      const res = await getCustomerCredits({
        search: search.trim() || null,
        status,
        currency: currencyFilter,
        page,
        pageSize,
      });
      setItems(res?.items || []);
      setTotalCount(Number(res?.totalCount || 0));
      if (res?.kpis) onKpisChange?.(res.kpis);
    } catch (err) {
      setError(err?.message || 'Error al cargar los anticipos de clientes.');
    } finally {
      setIsLoading(false);
    }
  }, [search, status, currencyFilter, page, pageSize, onKpisChange]);

  useEffect(() => {
    if (isActive) loadAdvances();
  }, [isActive, loadAdvances]);

  const openDrawer = async (customerId) => {
    setDrawerLoading(true);
    setDrawerTab('lots');
    try {
      const detail = await getCustomerCreditDetail(customerId);
      setDrawerDetail(detail);
    } catch (err) {
      setError(err?.message || 'Error cargando billetera del cliente.');
    } finally {
      setDrawerLoading(false);
    }
  };

  const handleOpenTicket = async (lotId) => {
    try {
      const ticket = await getCustomerAdvanceTicket(lotId);
      setTicketModalData(ticket);
    } catch (err) {
      setError(err?.message || 'Error obteniendo ticket de anticipo.');
    }
  };

  const handleDownloadPdf = async (lotId, receiptNumber) => {
    try {
      const blob = await getCustomerAdvanceReceiptPdf(lotId);
      saveReceiptBlob(blob, `Comprobante_Anticipo_${receiptNumber || lotId}.pdf`);
    } catch (err) {
      setError(err?.message || 'Error descargando PDF.');
    }
  };

  const handleCloseVoidModal = () => {
    if (isVoiding) return;
    voidAttemptHolderRef.current.reset();
    setVoidLot(null);
    setVoidReason('');
  };

  const handleConfirmVoid = async () => {
    if (voidLockRef.current || !voidLot || voidReason.trim().length < 5 || isVoiding) return;
    voidLockRef.current = true;
    setIsVoiding(true);
    setError(null);
    try {
      const res = await submitVoidAdvanceAttempt({
        holder: voidAttemptHolderRef.current,
        lotId: voidLot.id,
        reason: voidReason.trim(),
      });
      setVoidLot(null);
      setVoidReason('');
      setNotice(res.revertedInOriginalShift
        ? `Anticipo ${res.lot?.receiptNumber} anulado en su turno original.`
        : `Anticipo ${res.lot?.receiptNumber} anulado con movimiento de corrección en el turno actual.`);
      if (drawerDetail?.customerId) await openDrawer(drawerDetail.customerId);
      await loadAdvances();
    } catch (err) {
      setError(err?.message || 'No se pudo anular el anticipo.');
    } finally {
      setIsVoiding(false);
      voidLockRef.current = false;
    }
  };

  if (!isActive) return null;

  const columnCount = 5 + (showLocalColumn ? 1 : 0) + (showUsdColumn ? 1 : 0);

  return (
    <div className="cxc-adv-section">
      {notice && (
        <div className="credit-alert-inline credit-alert-inline--success">
          <span>{notice}</span>
          <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={() => setNotice(null)}>Cerrar</button>
        </div>
      )}

      {error && (
        <div className="credit-alert-inline credit-alert-inline--error" role="alert">
          <span><AlertTriangle size={16} /> {error}</span>
        </div>
      )}

      <section className="ent-table-card cxc-table-card">
        <div className="cxc-table-toolbar cxc-toolbar">
          <div className="ent-search cxc-search">
            <Search size={16} className="ent-search-icon" />
            <input
              type="text"
              maxLength={120}
              placeholder="Buscar cliente, cédula o teléfono..."
              value={search}
              onChange={(e) => { setSearch(e.target.value); setPage(1); }}
            />
            {search && (
              <button type="button" className="ent-search-clear" onClick={() => { setSearch(''); setPage(1); }}>
                <X size={15} />
              </button>
            )}
          </div>

          <select
            className="ent-select cxc-status-select"
            value={status}
            onChange={(e) => { setStatus(e.target.value); setPage(1); }}
          >
            {STATUS_OPTIONS.map((o) => <option key={o.value} value={o.value}>{o.label}</option>)}
          </select>

          {showCurrencyFilter && (
            <select
              className="ent-select"
              value={currencyFilter}
              onChange={(e) => { setCurrencyFilter(e.target.value); setPage(1); }}
            >
              {currencyFilterOptions.map((option) => (
                <option key={option.value} value={option.value}>{option.label}</option>
              ))}
            </select>
          )}

          <div className="cxc-toolbar-actions">
            <button
              type="button"
              className="ent-btn ent-btn-primary"
              onClick={() => { setRegisterCustomer(null); setRegisterModalOpen(true); }}
            >
              <Plus size={15} /> Registrar Anticipo
            </button>
          </div>
        </div>

        <div className="ent-table-scroll cxc-adv-table-scroll">
          <table className="ent-table ent-table--caps cxc-adv-table">
            <thead>
              <tr>
                <th>Cliente</th>
                {showLocalColumn && <th className="is-right">Saldo {localHeaderLabel}</th>}
                {showUsdColumn && <th className="is-right">Saldo {primaryLabel}</th>}
                <th className="is-center">Lotes Activos</th>
                <th>Próx. Vencimiento</th>
                <th>Estado</th>
                <th className="is-right" />
              </tr>
            </thead>
            <tbody>
              {isLoading ? (
                <tr><td colSpan={columnCount} className="text-center py-4"><Loader2 className="animate-spin" size={18} /> Cargando anticipos...</td></tr>
              ) : items.length === 0 ? (
                <tr><td colSpan={columnCount} className="text-center py-4 text-muted">Sin clientes registrados bajo este filtro.</td></tr>
              ) : (
                items.map((item) => {
                  const activeLotCount = resolveActiveLotCount(item);
                  const statusPill = resolveAdvanceStatus(item);
                  return (
                    <tr key={item.customerId}>
                      <td>
                        <strong>{item.customerName}</strong>
                        <div className="text-xs text-muted">{item.cedulaOrRif} {item.phone ? `· ${item.phone}` : ''}</div>
                      </td>
                      {showLocalColumn && (
                        <td className="is-right">
                          <span className="cxc-adv-balance cxc-adv-balance--local">
                            {localRowSymbol} {formatNumberEs(item.balanceLocal)}
                          </span>
                        </td>
                      )}
                      {showUsdColumn && (
                        <td className="is-right">
                          <span className="cxc-adv-balance cxc-adv-balance--usd">
                            {primarySym} {formatNumberEs(item.balanceUsd)}
                          </span>
                        </td>
                      )}
                      <td className="is-center">{formatActiveLotCount(activeLotCount)}</td>
                      <td>{item.nextExpirationAtUtc ? formatDateVe(item.nextExpirationAtUtc) : 'Sin vencimiento'}</td>
                      <td>
                        <span className={`ent-pill cxc-adv-pill cxc-adv-pill--${statusPill.tone}`}>
                          • {statusPill.label}
                        </span>
                      </td>
                      <td className="is-right">
                        <div style={{ display: 'inline-flex', gap: '6px' }}>
                          <button
                            type="button"
                            className="ent-btn ent-btn-secondary ent-btn-sm"
                            onClick={() => {
                              setRegisterCustomer({ id: item.customerId, name: item.customerName, cedulaOrRif: item.cedulaOrRif });
                              setRegisterModalOpen(true);
                            }}
                          >
                            + Anticipo
                          </button>
                          <button
                            type="button"
                            className="ent-btn ent-btn-primary ent-btn-sm"
                            onClick={() => openDrawer(item.customerId)}
                          >
                            <Wallet size={14} /> Billetera
                          </button>
                        </div>
                      </td>
                    </tr>
                  );
                })
              )}
            </tbody>
          </table>
        </div>

        <EnterprisePagination
          currentPage={page}
          totalPages={Math.max(1, Math.ceil(totalCount / pageSize))}
          totalCount={totalCount}
          onPageChange={setPage}
          loading={isLoading}
          itemLabel="registros"
          itemLabelSingular="registro"
          pageSize={pageSize}
        />
      </section>

      {/* Modal Billetera (Lotes + Kardex + Devolución + Anulación) */}
      <Modal
        isOpen={Boolean(drawerDetail) || drawerLoading}
        onClose={() => setDrawerDetail(null)}
        title={`Billetera: ${drawerDetail?.customerName || ''}`}
        maxWidth="680px"
      >
        {drawerLoading && !drawerDetail ? (
          <div className="py-4 text-center"><Loader2 className="animate-spin" size={20} /> Cargando billetera...</div>
        ) : drawerDetail && (
          <div>
            <div className="adv-pocket-grid mb-3">
              {showLocalColumn && (
                <div className="adv-pocket-box">
                  <div className="adv-pocket-meta">
                    <span className="adv-pocket-label">Bolsillo {localHeaderLabel} (Local)</span>
                    <span className="adv-pocket-val" style={{ color: '#059669' }}>
                      {drawerDetail.localCurrencySymbol} {formatNumberEs(drawerDetail.balanceLocal)}
                    </span>
                  </div>
                  <button
                    type="button"
                    className="ent-btn ent-btn-secondary ent-btn-sm"
                    disabled={drawerDetail.balanceLocal <= 0}
                    onClick={() => setRefundCurrency(normalizeCurrencyCode(drawerDetail.localCurrencyCode) || pocketProfile.localCurrencyCode)}
                  >
                    Devolver Efec.
                  </button>
                </div>
              )}
              {showUsdColumn && (
                <div className="adv-pocket-box">
                  <div className="adv-pocket-meta">
                    <span className="adv-pocket-label">Bolsillo {primaryLabel}</span>
                    <span className="adv-pocket-val" style={{ color: '#6D28D9' }}>
                      {drawerDetail.primaryCurrencySymbol} {formatNumberEs(drawerDetail.balanceUsd)}
                    </span>
                  </div>
                  <button
                    type="button"
                    className="ent-btn ent-btn-secondary ent-btn-sm"
                    disabled={drawerDetail.balanceUsd <= 0}
                    onClick={() => setRefundCurrency(normalizeCurrencyCode(drawerDetail.primaryCurrencyCode) || pocketProfile.primaryCurrencyCode)}
                  >
                    Devolver Efec.
                  </button>
                </div>
              )}
            </div>

            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: '10px' }}>
              <span className="ent-tabs" role="tablist">
                <button type="button" className={`ent-tab${drawerTab === 'lots' ? ' is-active' : ''}`} onClick={() => setDrawerTab('lots')}>
                  Lotes ({(drawerDetail.lots || []).length})
                </button>
                <button type="button" className={`ent-tab${drawerTab === 'kardex' ? ' is-active' : ''}`} onClick={() => setDrawerTab('kardex')}>
                  Kardex ({(drawerDetail.movements || []).length})
                </button>
              </span>
              <button
                type="button"
                className="ent-btn ent-btn-primary ent-btn-sm"
                onClick={() => {
                  setRegisterCustomer({ id: drawerDetail.customerId, name: drawerDetail.customerName, cedulaOrRif: drawerDetail.cedulaOrRif });
                  setRegisterModalOpen(true);
                }}
              >
                <Plus size={14} /> Registrar Anticipo
              </button>
            </div>

            {drawerTab === 'lots' ? (
              <div style={{ maxHeight: '340px', overflowY: 'auto' }}>
                {(drawerDetail.lots || []).map((lot) => (
                  <div key={lot.id} className="adv-lot-card">
                    <div>
                      <div style={{ display: 'flex', gap: '8px', alignItems: 'center' }}>
                        <strong>{lot.receiptNumber}</strong>
                        <span className="ent-pill">{lot.statusLabel}</span>
                      </div>
                      <div className="text-xs text-muted mt-1">
                        Original: {lot.currencyDisplay} {formatNumberEs(lot.originalAmount)} · Disponible: <strong>{lot.currencyDisplay} {formatNumberEs(lot.remainingAmount)}</strong>
                      </div>
                      <div className="text-xs text-muted">
                        {lot.paymentMethodName || 'Saldo acreditado'} · Vence: {lot.expiresAtUtc ? formatDateVe(lot.expiresAtUtc) : 'Sin vencimiento'}
                      </div>
                    </div>
                    <div style={{ display: 'flex', gap: '4px' }}>
                      <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={() => handleOpenTicket(lot.id)} title="Ticket">
                        <FileText size={14} />
                      </button>
                      <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={() => handleDownloadPdf(lot.id, lot.receiptNumber)} title="PDF">
                        <Download size={14} />
                      </button>
                      {lot.canVoid && isElevated && (
                        <button type="button" className="ent-btn ent-btn-secondary ent-btn-sm" onClick={() => { setVoidReason(''); setVoidLot(lot); }} title="Anular">
                          <Trash2 size={14} color="#dc2626" />
                        </button>
                      )}
                    </div>
                  </div>
                ))}
              </div>
            ) : (
              <div style={{ maxHeight: '340px', overflowY: 'auto' }}>
                {(drawerDetail.movements || []).map((mov) => (
                  <div key={mov.id} className="adv-lot-card">
                    <div>
                      <strong>{mov.movementLabel}</strong> · <span className="text-xs text-muted">{mov.receiptNumber}</span>
                      <div className="text-xs text-muted">{formatDateVe(mov.createdAtUtc)} · {mov.userName}</div>
                      {mov.reason && <div className="text-xs">{mov.reason}</div>}
                    </div>
                    <div className="text-right">
                      <strong style={{ color: mov.amountSigned >= 0 ? '#059669' : '#dc2626' }}>
                        {mov.currencyDisplay} {mov.amountSigned >= 0 ? '+' : ''}{formatNumberEs(mov.amountSigned)}
                      </strong>
                      <div className="text-xs text-muted">
                        {formatNumberEs(mov.balanceBefore)} → {formatNumberEs(mov.balanceAfter)}
                      </div>
                    </div>
                  </div>
                ))}
              </div>
            )}
          </div>
        )}
      </Modal>

      <RegisterAdvanceModal
        isOpen={registerModalOpen}
        onClose={() => setRegisterModalOpen(false)}
        preselectedCustomer={registerCustomer}
        onSuccess={async (res) => {
          setRegisterModalOpen(false);
          setNotice(`Anticipo ${res?.lot?.receiptNumber} registrado (${res?.lot?.currencyDisplay} ${formatNumberEs(res?.lot?.originalAmount || 0)}).`);
          if (drawerDetail?.customerId === res?.lot?.customerId) await openDrawer(drawerDetail.customerId);
          await loadAdvances();
          if (res?.lot?.id) await handleOpenTicket(res.lot.id);
        }}
      />

      {Boolean(refundCurrency) && Boolean(drawerDetail) && (
        <AdvanceCashRefundModal
          isOpen
          onClose={() => setRefundCurrency(null)}
          detail={drawerDetail}
          initialCurrency={refundCurrency || normalizeCurrencyCode(drawerDetail?.localCurrencyCode) || pocketProfile.localCurrencyCode}
          isAdmin={isAdmin}
          onSuccess={async (res) => {
            setRefundCurrency(null);
            setNotice(`Devolución en efectivo procesada: ${res?.currencyDisplay} ${formatNumberEs(res?.refundedAmount || 0)}.`);
            if (drawerDetail?.customerId) await openDrawer(drawerDetail.customerId);
            await loadAdvances();
          }}
        />
      )}

      <AdvanceTicketModal
        isOpen={Boolean(ticketModalData)}
        onClose={() => setTicketModalData(null)}
        ticket={ticketModalData}
      />

      <Modal isOpen={Boolean(voidLot)} onClose={handleCloseVoidModal} title="Anular Anticipo" maxWidth="460px">
        <div className="form-group">
          <p className="text-sm mb-2">
            ¿Desea anular el anticipo <strong>{voidLot?.receiptNumber}</strong> ({voidLot?.currencyDisplay} {formatNumberEs(voidLot?.originalAmount || 0)})?
          </p>
          <label className="form-label">Motivo obligatorio (mínimo 5 caracteres) *</label>
          <textarea
            className="form-input"
            rows={2}
            maxLength={500}
            value={voidReason}
            onChange={(e) => setVoidReason(e.target.value)}
            disabled={isVoiding}
          />
        </div>
        <div className="credit-modal-actions mt-3">
          <button type="button" className="btn btn-outline" onClick={handleCloseVoidModal} disabled={isVoiding}>Cancelar</button>
          <button type="button" className="btn btn-danger" onClick={handleConfirmVoid} disabled={isVoiding || voidReason.trim().length < 5}>
            {isVoiding ? <Loader2 size={15} className="animate-spin" /> : <Trash2 size={15} />} Confirmar Anulación
          </button>
        </div>
      </Modal>
    </div>
  );
}
