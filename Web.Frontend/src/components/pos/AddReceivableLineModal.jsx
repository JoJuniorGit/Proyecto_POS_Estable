import { useCallback, useEffect, useMemo, useState } from 'react';
import Modal from '../ui/Modal';
import { getCreditReceivables } from '../../services/creditApi';
import { useCart } from '../../context/CartContext';
import { useExchangeRate } from '../../context/ExchangeRateContext';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { Wallet, AlertTriangle, Loader2 } from 'lucide-react';
import './AddReceivableLineModal.css';

function isDefaultSaleCustomer(sale) {
  const name = (sale?.customerName || '').toLowerCase();
  return !sale?.customerId
    || sale?.customer?.isDefault
    || !name
    || name.includes('consumidor final')
    || name.includes('general');
}

function isOpenReceivable(row) {
  const status = String(row?.status || '').toLowerCase();
  const openStatus = status === 'vigente' || status === 'parcial' || status === 'vencida';
  return openStatus && Number(row?.balanceUSD || 0) > 0.005;
}

function debtLabel(row) {
  if (row?.invoiceNumber) return `Factura F${String(row.invoiceNumber).padStart(5, '0')}`;
  if (row?.origin && row.origin !== 'CreditSale') return `Deuda #${row.receivableId}`;
  return `Venta V${row?.saleId ?? ''}`;
}

function formatDueDate(value) {
  if (!value) return '—';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleDateString('es-VE');
}

/**
 * 8.254 (S4): elegir una deuda abierta del cliente de la venta (total o parcial) y agregarla
 * como línea cobrable del carrito. Al completar la venta se imputa a la obligación; la línea no
 * descuenta inventario y el cobro entra al historial como venta.
 */
export default function AddReceivableLineModal({ isOpen, onClose }) {
  const { currentSale, addReceivableLine } = useCart();
  const { exchangeRate } = useExchangeRate();
  const { formatPrimary, formatSecondary, mode } = useMonetaryProfile();
  const isDual = mode === 'dual';

  const [receivables, setReceivables] = useState([]);
  const [selectedId, setSelectedId] = useState(null);
  const [amountText, setAmountText] = useState('');
  const [isLoading, setIsLoading] = useState(false);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [error, setError] = useState(null);

  const customerBlocked = isDefaultSaleCustomer(currentSale);

  useEffect(() => {
    if (!isOpen) return undefined;
    setError(null);
    setReceivables([]);
    setSelectedId(null);
    setAmountText('');
    if (!currentSale?.id) return undefined;
    if (customerBlocked) {
      setError('Seleccione un cliente registrado en la venta para agregar una deuda.');
      return undefined;
    }

    let cancelled = false;
    setIsLoading(true);
    getCreditReceivables({ customerId: currentSale.customerId, page: 1, pageSize: 200 })
      .then((book) => {
        if (cancelled) return;
        const openRows = (book?.items || []).filter(isOpenReceivable);
        setReceivables(openRows);
        if (openRows.length === 0) {
          setError('El cliente no posee deudas abiertas con saldo pendiente.');
        } else {
          setSelectedId(openRows[0].receivableId);
          setAmountText(String(openRows[0].balanceUSD ?? ''));
        }
      })
      .catch((err) => {
        if (cancelled) return;
        console.error('[AddReceivableLineModal] Error al cargar deudas del cliente:', err);
        setError(err?.message || 'No se pudieron cargar las deudas del cliente.');
      })
      .finally(() => {
        if (!cancelled) setIsLoading(false);
      });

    return () => { cancelled = true; };
  }, [isOpen, currentSale?.id, currentSale?.customerId, customerBlocked]);

  const selected = useMemo(
    () => receivables.find((row) => row.receivableId === selectedId) || null,
    [receivables, selectedId]
  );

  const amount = useMemo(() => {
    const parsed = Number(String(amountText).replace(',', '.'));
    return Number.isFinite(parsed) ? parsed : 0;
  }, [amountText]);

  const amountError = useMemo(() => {
    if (!selected) return null;
    if (amount <= 0) return 'Ingrese un monto mayor a cero.';
    if (amount > Number(selected.balanceUSD || 0) + 0.005) {
      return `El monto excede el saldo pendiente (${formatPrimary(selected.balanceUSD)}).`;
    }
    return null;
  }, [selected, amount, formatPrimary]);

  const handleSelect = (row) => {
    setSelectedId(row.receivableId);
    setAmountText(String(row.balanceUSD ?? ''));
    setError(null);
  };

  const handleConfirm = useCallback(async () => {
    if (isSubmitting || !selected || amountError) return;
    setIsSubmitting(true);
    setError(null);
    try {
      await addReceivableLine(selected.receivableId, amount);
      onClose?.(true);
    } catch (err) {
      setError(err?.message || 'No se pudo agregar la deuda al carrito.');
    } finally {
      setIsSubmitting(false);
    }
  }, [isSubmitting, selected, amountError, addReceivableLine, amount, onClose]);

  const canConfirm = !isSubmitting && !isLoading && !!selected && !amountError;

  return (
    <Modal isOpen={isOpen} onClose={() => !isSubmitting && onClose?.(false)} title="Agregar deuda a la venta" maxWidth="560px">
      <div className="add-debt-modal">
        <p className="text-xs text-muted mb-2">
          Cliente: <strong>{currentSale?.customerName || 'Consumidor Final'}</strong>
          {currentSale?.customerCedula ? ` · ${currentSale.customerCedula}` : ''}
        </p>

        {isLoading ? (
          <div className="ent-loading" role="status">
            <Loader2 size={18} className="animate-spin" aria-hidden="true" /> Cargando deudas abiertas...
          </div>
        ) : receivables.length > 0 && (
          <div className="add-debt-list" role="radiogroup" aria-label="Deudas abiertas del cliente">
            {receivables.map((row) => {
              const active = row.receivableId === selectedId;
              return (
                <button
                  key={row.receivableId}
                  type="button"
                  role="radio"
                  aria-checked={active}
                  className={`add-debt-option${active ? ' is-active' : ''}`}
                  onClick={() => handleSelect(row)}
                  disabled={isSubmitting}
                >
                  <span className="add-debt-option-main">
                    <strong>{debtLabel(row)}</strong>
                    {row.concept ? ` · ${row.concept}` : ''}
                  </span>
                  <span className="add-debt-option-meta">
                    Vence: {formatDueDate(row.dueDateUtc)} · {row.isOverdue ? 'En mora' : row.status}
                  </span>
                  <span className="add-debt-option-balance">{formatPrimary(row.balanceUSD)}</span>
                </button>
              );
            })}
          </div>
        )}

        {selected && (
          <>
            <div className="form-group mt-3">
              <label htmlFor="add-debt-amount">Monto a cobrar en esta venta (USD)</label>
              <input
                id="add-debt-amount"
                type="number"
                min="0.01"
                step="0.01"
                className="form-control"
                value={amountText}
                onChange={(e) => { setAmountText(e.target.value); setError(null); }}
                disabled={isSubmitting}
              />
              <small className="text-muted">
                {amountError || (amount >= Number(selected.balanceUSD || 0) - 0.005
                  ? 'Cobrará la deuda completa con esta venta.'
                  : `Saldo restante: ${formatPrimary(Math.max(0, Number(selected.balanceUSD || 0) - amount))}`)}
                {!amountError && exchangeRate > 0 && isDual && (
                  <> · {formatSecondary(Math.round(amount * exchangeRate * 100) / 100)}</>
                )}
              </small>
            </div>
          </>
        )}

        {error && (
          <div className="alert alert-danger mb-3 chk-alert-note" role="alert">
            <AlertTriangle size={16} /> {error}
          </div>
        )}

        <div className="add-debt-actions">
          <button type="button" className="btn btn-outline" onClick={() => onClose?.(false)} disabled={isSubmitting}>
            Cancelar
          </button>
          <button type="button" className="btn btn-primary" onClick={handleConfirm} disabled={!canConfirm}>
            {isSubmitting ? <Loader2 size={16} className="animate-spin" /> : <Wallet size={16} />} Agregar al carrito
          </button>
        </div>
      </div>
    </Modal>
  );
}
