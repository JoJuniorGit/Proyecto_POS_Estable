import React, { useCallback, useEffect, useRef, useState } from 'react';
import { CheckCircle, ChevronDown, Info, Loader2, PackageCheck, X } from 'lucide-react';
import { buildDeliveryPayload, clampQuantity, isConfirmEnabled } from '../../utils/deliveryProgress';
import { formatQuantity } from '../../utils/formatters';
import { createCheckoutKeyHolder } from '../../utils/idempotency.js';
import Modal from '../ui/Modal';
import './PartialDeliveryModal.css';

export const NOTES_MAX_LENGTH = 300;

function quantityOrZero(value) {
  const quantity = Number(value);
  return Number.isFinite(quantity) && quantity > 0 ? quantity : 0;
}

function roundQuantity(value) {
  const rounded = Math.round((Number(value) + Number.EPSILON) * 1000) / 1000;
  return Object.is(rounded, -0) ? 0 : rounded;
}

function deriveAllowsDecimals(totalQuantity, deliveredQuantity, pendingQuantity) {
  return [totalQuantity, deliveredQuantity, pendingQuantity]
    .some((quantity) => !Number.isInteger(quantity));
}

function stripFraction(value) {
  const raw = String(value ?? '');
  const separator = raw.search(/[.,]/);
  return separator === -1 ? raw : raw.slice(0, separator);
}

export function createDeliveryRows(items = [], prefillPending = false) {
  return (Array.isArray(items) ? items : []).map((item) => {
    const totalQuantity = quantityOrZero(item.totalQuantity ?? item.quantity);
    const deliveredQuantity = quantityOrZero(item.deliveredQuantity);
    const pendingQuantity = quantityOrZero(item.pendingQuantity ?? Math.max(0, totalQuantity - deliveredQuantity));
    const saleItemId = item.saleItemId ?? item.id;

    return {
      saleItemId,
      productName: item.displayProductName || item.productName || 'Producto',
      totalQuantity,
      deliveredQuantity,
      pendingQuantity,
      allowsDecimals: deriveAllowsDecimals(totalQuantity, deliveredQuantity, pendingQuantity),
      quantity: prefillPending ? pendingQuantity : 0,
      isInvalid: false,
    };
  });
}

export function reconcileDeliveryRows(items, previousRows, prefillPending) {
  const previousById = new Map(previousRows.map((row) => [row.saleItemId, row]));
  return createDeliveryRows(items, prefillPending).map((row) => {
    const previous = previousById.get(row.saleItemId);
    if (!previous) return row;

    const clamped = clampQuantity(previous.quantity, row.pendingQuantity);
    return {
      ...row,
      quantity: clamped.value,
      isInvalid: clamped.isInvalid,
    };
  });
}

export function fillAllWithPending(rows = []) {
  return rows.map((row) => (
    quantityOrZero(row.pendingQuantity) > 0
      ? { ...row, quantity: roundQuantity(quantityOrZero(row.pendingQuantity)), isInvalid: false }
      : { ...row, quantity: 0, isInvalid: false }
  ));
}

export function clearAllQuantities(rows = []) {
  return rows.map((row) => ({ ...row, quantity: 0, isInvalid: false }));
}

export function fillRowWithPending(rows = [], saleItemId) {
  return rows.map((row) => (row.saleItemId === saleItemId && quantityOrZero(row.pendingQuantity) > 0
    ? { ...row, quantity: roundQuantity(quantityOrZero(row.pendingQuantity)), isInvalid: false }
    : row));
}

export function partitionDeliveryRows(rows = []) {
  const pendingItems = [];
  const completedItems = [];
  for (const row of Array.isArray(rows) ? rows : []) {
    if (quantityOrZero(row?.pendingQuantity) > 0) {
      pendingItems.push(row);
    } else {
      completedItems.push(row);
    }
  }
  return { pendingItems, completedItems };
}

export function formatProgressSummary(pendingCount, completedCount) {
  const totalCount = pendingCount + completedCount;
  if (totalCount === 0) return '';

  const deliveredWord = completedCount === 1 ? 'entregado' : 'entregados';
  const pendingWord = pendingCount === 1 ? 'pendiente' : 'pendientes';

  if (completedCount > 0 && pendingCount > 0) {
    return `${completedCount} de ${totalCount} ${deliveredWord} · ${pendingCount} ${pendingWord}`;
  }

  if (completedCount === 0) {
    return `${pendingCount} ${pendingWord} por entregar`;
  }

  return `${completedCount} de ${totalCount} ${deliveredWord} · 0 pendientes`;
}

export function calculateRemaining(row) {
  const pending = roundQuantity(quantityOrZero(row?.pendingQuantity));
  const quantity = roundQuantity(quantityOrZero(row?.quantity));
  const remaining = roundQuantity(Math.max(0, pending - quantity));

  if (remaining === 0) {
    return { kind: 'complete', remaining, label: '✓ Completa hoy' };
  }

  if (quantity > 0) {
    return { kind: 'partial', remaining, label: `${formatQuantity(remaining)} pend.` };
  }

  return { kind: 'pending', remaining, label: `${formatQuantity(remaining)} pend.` };
}

export function calculateDispatchSummary(rows = []) {
  const pendingRows = (Array.isArray(rows) ? rows : []).filter((row) => quantityOrZero(row?.pendingQuantity) > 0);
  const totalPending = roundQuantity(pendingRows.reduce((sum, row) => sum + quantityOrZero(row.pendingQuantity), 0));
  const totalDelivering = roundQuantity(pendingRows.reduce((sum, row) => sum + quantityOrZero(row.quantity), 0));
  const deliveringProductsCount = pendingRows.filter((row) => quantityOrZero(row.quantity) > 0).length;
  const isFull = totalPending > 0 && totalDelivering >= totalPending;
  const kind = totalDelivering <= 0 ? 'empty' : isFull ? 'full' : 'partial';
  const unitLabel = totalDelivering === 1 ? 'unidad' : 'unidades';
  const productLabel = deliveringProductsCount === 1 ? 'producto' : 'productos';
  const text = kind === 'empty'
    ? 'Indique al menos 1 unidad para confirmar el retiro'
    : `Entregando ${formatQuantity(totalDelivering)} ${unitLabel} en ${deliveringProductsCount} ${productLabel}`;

  return { totalPending, totalDelivering, deliveringProductsCount, isFull, kind, text };
}

export function clampNotes(value) {
  return String(value ?? '').slice(0, NOTES_MAX_LENGTH);
}

function formatInvoiceNumber(pickup) {
  const numeric = Number(pickup?.invoiceNumber);
  if (Number.isFinite(numeric) && numeric > 0) {
    return String(Math.trunc(numeric)).padStart(6, '0');
  }

  const raw = pickup?.invoiceNumber != null ? String(pickup.invoiceNumber).trim() : '';
  return raw || String(pickup?.saleId ?? '—');
}

export function getInvoiceContextLabel(pickup) {
  return `Factura N° ${formatInvoiceNumber(pickup)} · ${pickup?.customerName || 'Consumidor Final'}`;
}

export default function PartialDeliveryModal({ pickup, onClose, onConfirm, onRejected, prefillPending = false }) {
  const [rows, setRows] = useState(() => createDeliveryRows(pickup?.items, prefillPending));
  const [notes, setNotes] = useState('');
  const [requestError, setRequestError] = useState(null);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [isCompletedExpanded, setIsCompletedExpanded] = useState(() => {
    const initialRows = createDeliveryRows(pickup?.items, prefillPending);
    return partitionDeliveryRows(initialRows).pendingItems.length === 0;
  });
  const idempotencyKeyHolderRef = useRef(null);
  const isSubmittingRef = useRef(false);

  if (!idempotencyKeyHolderRef.current) {
    idempotencyKeyHolderRef.current = createCheckoutKeyHolder();
  }

  useEffect(() => {
    setRows((previousRows) => reconcileDeliveryRows(pickup?.items, previousRows, prefillPending));
  }, [pickup, prefillPending]);

  const { pendingItems, completedItems } = partitionDeliveryRows(rows);

  useEffect(() => {
    setIsCompletedExpanded(pendingItems.length === 0);
  }, [pickup?.saleId, pendingItems.length]);

  const handleClose = useCallback(() => {
    if (!isSubmittingRef.current) onClose?.();
  }, [onClose]);

  const handleQuantityChange = (saleItemId, value) => {
    setRequestError(null);
    setRows((currentRows) => currentRows.map((row) => {
      if (row.saleItemId !== saleItemId) return row;
      const safeValue = row.allowsDecimals ? value : stripFraction(value);
      const clamped = clampQuantity(safeValue, row.pendingQuantity);
      return { ...row, quantity: clamped.value, isInvalid: clamped.isInvalid };
    }));
  };

  const handleQuantityKeyDown = (event, allowDecimals) => {
    const blockedKeys = ['e', 'E', '+', '-'];
    if (!allowDecimals) blockedKeys.push('.', ',');
    if (blockedKeys.includes(event.key)) {
      event.preventDefault();
    }
  };

  const handleFillAll = () => {
    setRequestError(null);
    setRows((currentRows) => fillAllWithPending(currentRows));
  };

  const handleClearAll = () => {
    setRequestError(null);
    setRows((currentRows) => clearAllQuantities(currentRows));
  };

  const handleRowMax = (saleItemId) => {
    setRequestError(null);
    setRows((currentRows) => fillRowWithPending(currentRows, saleItemId));
  };

  const handleNotesChange = (event) => {
    setNotes(clampNotes(event.target.value));
    setRequestError(null);
  };

  const handleSubmit = async (event) => {
    event.preventDefault();
    if (isSubmitting || !isConfirmEnabled(rows)) return;

    setRequestError(null);
    setIsSubmitting(true);
    isSubmittingRef.current = true;

    try {
      const items = buildDeliveryPayload(rows);
      await onConfirm({
        saleId: pickup.saleId,
        items,
        notes: notes.trim() || null,
        idempotencyKey: idempotencyKeyHolderRef.current.getOrCreateKey(),
      });
      idempotencyKeyHolderRef.current.reset();
      isSubmittingRef.current = false;
      onClose?.();
    } catch (error) {
      setRequestError(error?.message || 'No se pudo registrar el retiro. Revise los datos e intente de nuevo.');
      setIsSubmitting(false);
      isSubmittingRef.current = false;

      if ([400, 409].includes(error?.status)) {
        try {
          await onRejected?.(error, pickup.saleId);
        } catch (refreshError) {
          console.error('[PartialDeliveryModal] Error al actualizar retiros pendientes:', refreshError);
        }
      }
    }
  };

  const summary = calculateDispatchSummary(rows);
  const progressLabel = formatProgressSummary(pendingItems.length, completedItems.length);
  const confirmEnabled = isConfirmEnabled(rows);
  const notesId = `partial-delivery-notes-${pickup.saleId}`;

  return (
    <Modal
      isOpen
      onClose={handleClose}
      maxWidth="740px"
      hideHeader
      className="ppd-modal"
      ariaLabel="Registrar Retiro"
    >
      <form className="ppd-form" onSubmit={handleSubmit}>
        <header className="ppd-header">
          <div className="ppd-header-main">
            <span className="ppd-badge" aria-hidden="true">
              <PackageCheck size={18} />
            </span>
            <div className="ppd-heading-text">
              <h2 className="ppd-title">Registrar Retiro</h2>
              <p className="ppd-subtitle">Indique las cantidades físicas que se entregan hoy al cliente.</p>
              <div className="ppd-meta-row">
                <span className="ppd-invoice-pill" title={getInvoiceContextLabel(pickup)}>
                  {getInvoiceContextLabel(pickup)}
                </span>
                {progressLabel && (
                  <span className="ppd-progress-pill">{progressLabel}</span>
                )}
              </div>
            </div>
          </div>
          <button
            type="button"
            className="modal-close-btn ppd-close"
            onClick={handleClose}
            disabled={isSubmitting}
            aria-label="Cerrar"
          >
            <X size={18} aria-hidden="true" />
          </button>
        </header>

        <div className="ppd-body">
          <div className="ppd-toolbar">
            <p className="ppd-guide">
              <Info size={14} aria-hidden="true" />
              <span>Las cantidades no pueden superar lo pendiente por producto.</span>
            </p>
            <div className="ppd-quick-actions">
              <button
                type="button"
                className="ppd-quick-btn is-accent"
                onClick={handleFillAll}
                disabled={isSubmitting || pendingItems.length === 0 || summary.totalPending <= 0}
              >
                Entregar todo
              </button>
              <button
                type="button"
                className="ppd-quick-btn is-neutral"
                onClick={handleClearAll}
                disabled={isSubmitting || summary.totalDelivering <= 0}
              >
                Poner en 0
              </button>
            </div>
          </div>

          {pendingItems.length > 0 && (
            <section className="ppd-pending-section">
              {completedItems.length > 0 && (
                <h3 className="ppd-section-heading">{`Pendientes por entregar (${pendingItems.length})`}</h3>
              )}
              <div className="ppd-table" role="table" aria-label="Productos pendientes de despacho">
                <div className="ppd-table-head" role="row">
                  <span className="ppd-col-product" role="columnheader">PRODUCTO</span>
                  <span className="ppd-col-pending" role="columnheader">PENDIENTE</span>
                  <span className="ppd-col-deliver" role="columnheader">ENTREGAR HOY</span>
                  <span className="ppd-col-remaining" role="columnheader">QUEDARÍA</span>
                </div>

                <div className="ppd-table-body" role="rowgroup">
                  {pendingItems.map((row, index) => {
                    const inputId = `partial-delivery-quantity-${pickup.saleId}-${row.saleItemId ?? index}`;
                    const pendingId = `${inputId}-pending`;
                    const errorId = `${inputId}-error`;
                    const remaining = calculateRemaining(row);
                    const rowStateClass = row.quantity > 0
                      ? (remaining.kind === 'complete' ? ' is-complete' : ' is-partial')
                      : '';

                    return (
                      <div className={`ppd-row${rowStateClass}`} role="row" key={row.saleItemId ?? index}>
                        <div className="ppd-cell ppd-cell-product" role="cell">
                          <span className="ppd-product-name" title={row.productName}>
                            {row.productName}
                          </span>
                          {row.allowsDecimals && <span className="ppd-unit-badge">Fraccionado</span>}
                        </div>

                        <div className="ppd-cell ppd-cell-pending" role="cell">
                          <span id={pendingId} className="ppd-visually-hidden">
                            Pendiente: {formatQuantity(row.pendingQuantity)}
                          </span>
                          <span className="ppd-pending-pill" aria-hidden="true">
                            {formatQuantity(row.pendingQuantity)}
                          </span>
                        </div>

                        <div className="ppd-cell ppd-cell-deliver" role="cell">
                          <label htmlFor={inputId} className="ppd-visually-hidden">Cantidad a retirar hoy</label>
                          <div className="ppd-quantity-control">
                            <input
                              id={inputId}
                              className="input-field ppd-quantity-input"
                              data-autofocus={index === 0 ? 'true' : undefined}
                              type="number"
                              min="0"
                              max={row.pendingQuantity}
                              step={row.allowsDecimals ? 'any' : '1'}
                              value={row.quantity}
                              aria-invalid={row.isInvalid}
                              aria-describedby={`${pendingId}${row.isInvalid ? ` ${errorId}` : ''}`}
                              disabled={isSubmitting || row.pendingQuantity <= 0}
                              onFocus={(event) => event.target.select()}
                              onKeyDown={(event) => handleQuantityKeyDown(event, row.allowsDecimals)}
                              onChange={(event) => handleQuantityChange(row.saleItemId, event.target.value)}
                            />
                            <button
                              type="button"
                              className="ppd-max-btn"
                              onClick={() => handleRowMax(row.saleItemId)}
                              disabled={isSubmitting || row.pendingQuantity <= 0}
                              title="Asignar toda la cantidad pendiente"
                            >
                              Máx
                            </button>
                          </div>
                          {row.isInvalid && (
                            <span id={errorId} className="ppd-field-error" role="alert">
                              La cantidad debe estar entre 0 y {formatQuantity(row.pendingQuantity)}.
                            </span>
                          )}
                        </div>

                        <div className="ppd-cell ppd-cell-remaining" role="cell">
                          <span className={`ppd-remaining is-${remaining.kind}`}>
                            {remaining.label}
                          </span>
                        </div>
                      </div>
                    );
                  })}
                </div>
              </div>
            </section>
          )}

          {completedItems.length > 0 && (
            <section className="ppd-completed-section" aria-label="Productos ya entregados anteriormente">
              <button
                type="button"
                className="ppd-completed-toggle"
                aria-expanded={isCompletedExpanded}
                onClick={() => setIsCompletedExpanded((prev) => !prev)}
              >
                <span className="ppd-completed-toggle-left">
                  <CheckCircle size={15} className="ppd-completed-icon" aria-hidden="true" />
                  <span>{`Ya entregados anteriormente (${completedItems.length})`}</span>
                </span>
                <span className="ppd-completed-toggle-right">
                  <span>{isCompletedExpanded ? 'Ocultar' : 'Mostrar'}</span>
                  <ChevronDown
                    size={15}
                    className={`ppd-chevron${isCompletedExpanded ? ' is-expanded' : ''}`}
                    aria-hidden="true"
                  />
                </span>
              </button>

              {isCompletedExpanded && (
                <div className="ppd-completed-list" role="list">
                  {completedItems.map((row, index) => {
                    const historicalQty = row.deliveredQuantity > 0 ? row.deliveredQuantity : row.totalQuantity;
                    return (
                      <div className="ppd-completed-row" role="listitem" key={row.saleItemId ?? index}>
                        <div className="ppd-completed-info">
                          <CheckCircle size={14} className="ppd-completed-row-icon" aria-hidden="true" />
                          <span className="ppd-completed-name" title={row.productName}>
                            {row.productName}
                          </span>
                        </div>
                        <div className="ppd-completed-meta">
                          {historicalQty > 0 && (
                            <span className="ppd-completed-qty">{`${formatQuantity(historicalQty)} und.`}</span>
                          )}
                          <span className="ppd-completed-pill">Entregado anteriormente</span>
                        </div>
                      </div>
                    );
                  })}
                </div>
              )}
            </section>
          )}
        </div>

        <div className="ppd-notes-bar">
          <div className="ppd-notes">
            <div className="ppd-notes-head">
              <label htmlFor={notesId}>Notas (opcional)</label>
              <span className="ppd-notes-count">{`${notes.length} / ${NOTES_MAX_LENGTH}`}</span>
            </div>
            <textarea
              id={notesId}
              className="input-field ppd-notes-input"
              rows={2}
              maxLength={NOTES_MAX_LENGTH}
              value={notes}
              disabled={isSubmitting}
              placeholder="Ej. Retira un tercero autorizado, entrega parcial en empaque..."
              onChange={handleNotesChange}
            />
          </div>

          {requestError && (
            <p className="ppd-request-error" role="alert" aria-live="assertive">
              {requestError}
            </p>
          )}
        </div>

        <footer className="ppd-footer">
          <div className={`ppd-summary is-${summary.kind}`}>
            {summary.kind === 'empty' ? (
              <span className="ppd-summary-dot" aria-hidden="true" />
            ) : (
              <CheckCircle size={15} className="ppd-summary-check" aria-hidden="true" />
            )}
            <span className="ppd-summary-text">{summary.text}</span>
          </div>
          <div className="ppd-footer-actions">
            <button
              type="button"
              className="ppd-btn ppd-btn-secondary"
              onClick={handleClose}
              disabled={isSubmitting}
            >
              Cancelar
            </button>
            <button
              type="submit"
              className="ppd-btn ppd-btn-primary"
              disabled={isSubmitting || !confirmEnabled}
            >
              {isSubmitting ? (
                <>
                  <Loader2 className="animate-spin" size={16} aria-hidden="true" /> Procesando...
                </>
              ) : (
                <>
                  <CheckCircle size={16} aria-hidden="true" /> Confirmar Retiro
                </>
              )}
            </button>
          </div>
        </footer>
      </form>
    </Modal>
  );
}
