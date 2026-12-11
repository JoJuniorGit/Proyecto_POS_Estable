import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react';
import Modal from '../ui/Modal';
import { getSale } from '../../services/salesApi';
import { registerCreditReturn } from '../../services/creditApi';
import { createIdempotentAttemptHolder } from '../../utils/idempotency.js';
import { isClaimConflictError } from '../../utils/resourceLock';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../../utils/monetaryProfile';
import { resolveLocalCurrencyProfile } from '../register/registerFormLogic';
import { AlertCircle, Loader2, Undo2, X } from 'lucide-react';
import {
  buildCreditReturnItems,
  clampCreditReturnQty,
  computeCreditReturnSummary,
  formatCreditReturnInputValue,
  formatCreditReturnQty,
  formatCreditReturnUnits,
  isCreditReturnFractional,
  parseCreditReturnQty,
  sanitizeCreditReturnQty,
  stepCreditReturnQty,
} from './creditReturnLogic';
import './CreditReturnModal.css';

const EMPTY_LINES = Object.freeze([]);
const BLOCKED_KEYS_DECIMAL = ['e', 'E', '-', '+'];
const BLOCKED_KEYS_INTEGER = ['.', ',', ...BLOCKED_KEYS_DECIMAL];
const NEUTRAL_FOOTER_MESSAGE = 'Indique al menos 1 unidad para devolver.';

/**
 * 8.211-T4b2b2b (S9): etiquetas del perfil monetario activo para la devolución a crédito.
 * @param {{ mode?: string, primaryCurrencyCode?: string, secondaryCurrencyCode?: string }} profile
 */
export function resolveCreditReturnCurrencyLabels(profile) {
  const local = resolveLocalCurrencyProfile(profile);
  return {
    isDual: local.isDual,
    primaryLabel: displayCurrencyCode(profile?.primaryCurrencyCode) || 'USD',
    localLabel: local.label || 'Bs.S',
  };
}

/**
 * 8.187-T5 (S5/S7): modal de devolución de una venta a crédito (solo Admin/Manager en la UI).
 * Las cantidades se validan contra lo vendido; el valor por línea y el reembolso del overpago
 * los calcula el servidor sobre la base efectiva (el excedente pagado lo devuelve la caja).
 */
export default function CreditReturnModal({ isOpen, onClose, row, claimToken = null, onSuccess, onClaimConflict = null }) {
  const uid = useId();
  const { profile: monetaryProfile, formatPrimary } = useMonetaryProfile();
  const { primaryLabel } = resolveCreditReturnCurrencyLabels(monetaryProfile);
  const [sale, setSale] = useState(null);
  const [quantities, setQuantities] = useState({});
  const [reason, setReason] = useState('');
  const [isLoading, setIsLoading] = useState(false);
  const [loadError, setLoadError] = useState(null);
  const [isProcessing, setIsProcessing] = useState(false);
  const [submitError, setSubmitError] = useState(null);
  const attemptHolderRef = useRef(null);
  const submitLockRef = useRef(false);
  const firstQtyRef = useRef(null);
  if (!attemptHolderRef.current) {
    attemptHolderRef.current = createIdempotentAttemptHolder();
  }

  const loadSale = useCallback(async (saleId) => {
    setIsLoading(true);
    setLoadError(null);
    try {
      const data = await getSale(saleId);
      setSale(data);
      setQuantities({});
    } catch (err) {
      setSale(null);
      setLoadError(err?.message || 'No se pudo cargar la venta a devolver.');
    } finally {
      setIsLoading(false);
    }
  }, []);

  useEffect(() => {
    if (!isOpen) {
      attemptHolderRef.current.reset();
      return;
    }
    setSale(null);
    setQuantities({});
    setReason('');
    setSubmitError(null);
    setIsProcessing(false);
    if (row?.saleId) loadSale(row.saleId);
  }, [isOpen, row?.saleId, loadSale]);

  // El autofocus compartido corre a los 50ms; si la venta aún no llegó, no hay input que
  // enfocar. Este efecto repite el foco cuando las líneas ya están renderizadas.
  useEffect(() => {
    if (!isOpen || !sale) return;
    firstQtyRef.current?.focus();
  }, [isOpen, sale]);

  const lines = sale?.items || EMPTY_LINES;
  const summary = useMemo(() => computeCreditReturnSummary(lines, quantities), [lines, quantities]);
  const { totalQuantity, estimatedPrimary, canSubmit } = summary;

  const setQtyValue = (item, nextValue) => {
    const fractional = isCreditReturnFractional(item);
    setQuantities((prev) => ({
      ...prev,
      [item.id]: formatCreditReturnInputValue(nextValue, fractional),
    }));
    setSubmitError(null);
  };

  const setQtyFromInput = (item, rawValue) => {
    const fractional = isCreditReturnFractional(item);
    setQuantities((prev) => ({
      ...prev,
      [item.id]: sanitizeCreditReturnQty(rawValue, fractional),
    }));
    setSubmitError(null);
  };

  const handleQtyKeyDown = (item, event) => {
    const fractional = isCreditReturnFractional(item);
    const blocked = fractional ? BLOCKED_KEYS_DECIMAL : BLOCKED_KEYS_INTEGER;
    if (blocked.includes(event.key)) event.preventDefault();
  };

  const handleQtyPaste = (item, event) => {
    event.preventDefault();
    setQtyFromInput(item, event.clipboardData?.getData('text') ?? '');
  };

  const handleQtyBlur = (item) => {
    const fractional = isCreditReturnFractional(item);
    const clamped = clampCreditReturnQty(
      parseCreditReturnQty(quantities[item.id], fractional),
      item.quantity,
      fractional
    );
    setQtyValue(item, clamped);
  };

  const stepQty = (item, direction) => {
    const fractional = isCreditReturnFractional(item);
    const next = clampCreditReturnQty(
      parseCreditReturnQty(quantities[item.id], fractional) + direction * stepCreditReturnQty(fractional),
      item.quantity,
      fractional
    );
    setQtyValue(item, next);
  };

  const fillLineMax = (item) => {
    const fractional = isCreditReturnFractional(item);
    setQtyValue(item, clampCreditReturnQty(item.quantity, item.quantity, fractional));
  };

  const fillAllMax = () => {
    if (isLoading || isProcessing || lines.length === 0) return;
    const next = {};
    for (const item of lines) {
      const fractional = isCreditReturnFractional(item);
      next[item.id] = formatCreditReturnInputValue(
        clampCreditReturnQty(item.quantity, item.quantity, fractional),
        fractional
      );
    }
    setQuantities(next);
    setSubmitError(null);
  };

  const handleSubmit = async () => {
    if (submitLockRef.current) return;
    submitLockRef.current = true;

    try {
      if (isProcessing) return;

      const items = buildCreditReturnItems(lines, quantities);
      if (items.length === 0) {
        setSubmitError(NEUTRAL_FOOTER_MESSAGE);
        return;
      }

      const overflow = lines.find((item) => (
        parseCreditReturnQty(quantities[item.id], isCreditReturnFractional(item)) > Number(item.quantity)
      ));
      if (overflow) {
        setSubmitError(
          `La cantidad a devolver de '${overflow.productName}' excede la cantidad vendida (${formatCreditReturnQty(overflow.quantity, isCreditReturnFractional(overflow))}).`
        );
        return;
      }

      if (reason.trim().length > 500) {
        setSubmitError('El motivo de la devolución no puede exceder 500 caracteres.');
        return;
      }

      const reasonValue = reason.trim() || null;

      setIsProcessing(true);
      setSubmitError(null);
      try {
        const idempotencyKey = attemptHolderRef.current.getKey(JSON.stringify({
          kind: 'credit-return',
          saleId: row?.saleId,
          items,
          reason: reasonValue,
        }));
        const result = await registerCreditReturn(row.saleId, {
          items,
          reason: reasonValue,
        }, idempotencyKey, { claimToken });
        attemptHolderRef.current.reset();
        onSuccess?.(result);
      } catch (err) {
        if (isClaimConflictError(err) && onClaimConflict) {
          onClaimConflict(err);
          return;
        }
        setSubmitError(err?.message || 'No se pudo registrar la devolución.');
      } finally {
        setIsProcessing(false);
      }
    } finally {
      submitLockRef.current = false;
    }
  };

  const footerError = submitError || loadError;
  const footerStatus = footerError
    ? { tone: 'error', message: footerError }
    : totalQuantity > 0
      ? { tone: 'ok', message: `${formatCreditReturnUnits(totalQuantity)} · ${formatPrimary(estimatedPrimary)}` }
      : { tone: 'neutral', message: NEUTRAL_FOOTER_MESSAGE };
  const submitDisabled = !sale || Boolean(loadError) || isLoading || isProcessing || !canSubmit;

  return (
    <Modal
      isOpen={isOpen}
      onClose={onClose}
      hideHeader
      ariaLabel="Devolución de venta a crédito"
      maxWidth="720px"
      className="crm-modal"
    >
      <header className="crm-header">
        <div className="crm-header-lead">
          <span className="crm-icon-badge" aria-hidden="true">
            <Undo2 size={18} />
          </span>
          <div className="crm-header-text">
            <h2 className="crm-title">Devolución de venta a crédito</h2>
            <div className="crm-chips">
              <span className="crm-chip">Factura {row?.invoiceDisplay || `V${row?.saleId}`}</span>
              <span className="crm-chip crm-chip--customer" title={row?.customerName || 'Cliente'}>
                <span className="crm-chip-text">{row?.customerName || 'Cliente'}</span>
              </span>
              <span className="crm-chip crm-chip--balance">
                Saldo vigente: {formatPrimary(row?.balanceUSD || 0)}
              </span>
            </div>
          </div>
        </div>
        <div className="crm-header-actions">
          <button
            type="button"
            className="crm-ghost-btn"
            onClick={fillAllMax}
            disabled={isLoading || isProcessing || lines.length === 0}
          >
            Devolver todo
          </button>
          <button
            type="button"
            className="crm-close-btn"
            onClick={onClose}
            aria-label="Cerrar"
          >
            <X size={18} aria-hidden="true" />
          </button>
        </div>
      </header>

      <div className="crm-main">
        {loadError ? (
          <div className="crm-alert" role="alert">
            <AlertCircle size={16} aria-hidden="true" /> {loadError}
            <button
              type="button"
              className="crm-retry-btn"
              onClick={() => row?.saleId && loadSale(row.saleId)}
            >
              Reintentar
            </button>
          </div>
        ) : isLoading ? (
          <p className="crm-state" role="status">
            <Loader2 size={18} className="animate-spin" aria-hidden="true" /> Cargando venta...
          </p>
        ) : sale ? (
          <>
            <section className="crm-section" aria-label="Líneas a devolver">
              <h3 className="crm-section-title">Líneas a devolver</h3>
              <div className="crm-table-wrap">
                <table className="crm-table">
                  <thead>
                    <tr>
                      <th scope="col">Producto</th>
                      <th scope="col" className="crm-col-center">Vendido</th>
                      <th scope="col" className="crm-col-right">Precio {primaryLabel}</th>
                      <th scope="col" className="crm-col-center">Cantidad a devolver</th>
                      <th scope="col" className="crm-col-right">Subtotal</th>
                    </tr>
                  </thead>
                  <tbody>
                    {lines.map((item, index) => {
                      const fractional = isCreditReturnFractional(item);
                      const rawQty = quantities[item.id] ?? '';
                      const qty = parseCreditReturnQty(rawQty, fractional);
                      const active = qty > 0;
                      return (
                        <tr key={item.id} className={`crm-row${active ? ' crm-row--active' : ''}`}>
                          <td>
                            <span className="crm-product-name" title={item.productName}>
                              {item.productName}
                            </span>
                          </td>
                          <td className="crm-col-center crm-qty-display">
                            {formatCreditReturnQty(item.quantity, fractional)}
                          </td>
                          <td className="crm-col-right crm-money crm-price">
                            {formatPrimary(item.unitPrice)}
                          </td>
                          <td className="crm-col-center">
                            <div className="crm-qty-control">
                              <button
                                type="button"
                                className="crm-step-btn"
                                onClick={() => stepQty(item, -1)}
                                disabled={isProcessing}
                                aria-label={`Disminuir cantidad de ${item.productName}`}
                              >
                                −
                              </button>
                              <input
                                id={`${uid}-qty-${item.id}`}
                                ref={index === 0 ? firstQtyRef : undefined}
                                data-autofocus={index === 0 ? '' : undefined}
                                data-testid={`credit-return-qty-${item.id}`}
                                type="text"
                                inputMode={fractional ? 'decimal' : 'numeric'}
                                step={fractional ? 'any' : '1'}
                                className="crm-qty-input"
                                placeholder="0"
                                aria-label={`Cantidad a devolver de ${item.productName}`}
                                value={formatCreditReturnInputValue(rawQty, fractional)}
                                onChange={(event) => setQtyFromInput(item, event.target.value)}
                                onKeyDown={(event) => handleQtyKeyDown(item, event)}
                                onPaste={(event) => handleQtyPaste(item, event)}
                                onBlur={() => handleQtyBlur(item)}
                                disabled={isProcessing}
                                autoComplete="off"
                              />
                              <button
                                type="button"
                                className="crm-step-btn"
                                onClick={() => stepQty(item, 1)}
                                disabled={isProcessing}
                                aria-label={`Aumentar cantidad de ${item.productName}`}
                              >
                                +
                              </button>
                              <button
                                type="button"
                                className="crm-max-btn"
                                onClick={() => fillLineMax(item)}
                                disabled={isProcessing}
                              >
                                Máx
                              </button>
                            </div>
                          </td>
                          <td className="crm-col-right crm-money">
                            {qty > 0 ? formatPrimary(qty * (Number(item.unitPrice) || 0)) : '—'}
                          </td>
                        </tr>
                      );
                    })}
                  </tbody>
                </table>
              </div>
            </section>

            <section className="crm-summary" aria-label="Resumen de la devolución">
              <div className="crm-summary-row">
                <span className="crm-summary-label">Valor estimado a devolver</span>
                <strong
                  className={`crm-summary-value${totalQuantity > 0 ? ' is-active' : ''}`}
                  data-testid="credit-return-estimated"
                >
                  {formatPrimary(estimatedPrimary)}
                </strong>
              </div>
              <p className="crm-summary-note">
                El valor exacto y el reembolso del excedente los calcula el servidor sobre la base efectiva; stock y cupo se restituyen en la misma operación.
              </p>
            </section>

            <div className="crm-field">
              <div className="crm-field-head">
                <span className="crm-field-label-wrap">
                  <label className="crm-field-label" htmlFor={`${uid}-reason`}>Motivo de la devolución</label>
                  <span className="crm-optional-pill">Opcional</span>
                </span>
                <span className="crm-counter">{reason.length} / 500</span>
              </div>
              <textarea
                id={`${uid}-reason`}
                data-testid="credit-return-reason"
                className="crm-textarea"
                rows={2}
                maxLength={500}
                placeholder="Detalle opcional para auditoría..."
                value={reason}
                onChange={(event) => {
                  setReason(event.target.value);
                  setSubmitError(null);
                }}
                disabled={isProcessing}
              />
            </div>
          </>
        ) : null}
      </div>

      <footer className="crm-footer">
        <p
          className={`crm-status crm-status--${footerStatus.tone}`}
          role={footerStatus.tone === 'error' ? 'alert' : 'status'}
          title={footerStatus.message}
        >
          <span className="crm-status-dot" aria-hidden="true" />
          <span className="crm-status-text">{footerStatus.message}</span>
        </p>
        <div className="crm-footer-actions">
          <button
            type="button"
            className="crm-btn crm-btn--secondary"
            onClick={onClose}
            disabled={isProcessing}
          >
            Cancelar
          </button>
          <button
            type="button"
            className="crm-btn crm-btn--primary"
            onClick={handleSubmit}
            disabled={submitDisabled}
            data-testid="credit-return-submit"
          >
            {isProcessing ? (
              <>
                <Loader2 size={15} className="animate-spin" aria-hidden="true" /> Registrando...
              </>
            ) : 'Registrar devolución'}
          </button>
        </div>
      </footer>
    </Modal>
  );
}
