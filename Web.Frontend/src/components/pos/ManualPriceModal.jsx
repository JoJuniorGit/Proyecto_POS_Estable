import { useEffect, useMemo, useRef, useState } from 'react';
import { Pencil, X } from 'lucide-react';
import { getProductSuggestions } from '../../services/productsApi';
import { addItemToSale } from '../../services/salesApi';
import { createIdempotentAttemptHolder, generateIdempotencyKey } from '../../utils/idempotency';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import { displayCurrencyCode } from '../../utils/monetaryProfile';
import { useAuthorization } from '../authorization/AuthorizationProvider';
import { normalizeManualPriceAuthorizationContext } from '../../services/authorizationFlow.js';
import {
  coerceQuantityTextForProduct,
  computeManualPriceComparison,
  deriveManualPriceValues,
  sanitizeQuantityText,
  submitManualPriceItem,
  syncManualPriceOnLocalChange,
  syncManualPriceOnUsdChange,
  validateManualPriceQuantity,
} from './manualPriceLogic';
import { resolveUnitOfMeasureLabel } from '../../utils/unitOfMeasure';
import { sanitizeDecimalInput, sanitizeQuantityInput, QUANTITY_FRACTIONAL_MAX_LENGTH, QUANTITY_INTEGER_MAX_LENGTH } from '../../utils/inputSanitizers';
import './ManualPriceModal.css';

function formatAmount(value) {
  return Number(value || 0).toLocaleString('es-VE', {
    minimumFractionDigits: 2,
    maximumFractionDigits: 2,
  });
}

function formatVariationBadge(comparison, primarySymbol) {
  if (!comparison.hasDesired) {
    return { text: 'Ingrese un precio', tone: 'neutral' };
  }
  if (comparison.direction === 'same' || comparison.baseUsd <= 0) {
    return { text: 'Sin cambio', tone: 'neutral' };
  }
  const sign = comparison.direction === 'higher' ? '+' : '-';
  const absPct = Math.abs(comparison.deltaPct).toLocaleString('es-VE', {
    minimumFractionDigits: 1,
    maximumFractionDigits: 1,
  });
  const absUsd = formatAmount(Math.abs(comparison.deltaUsd));
  return {
    text: `${sign}${absPct}% · ${sign}${primarySymbol} ${absUsd}`,
    tone: comparison.direction,
  };
}

export default function ManualPriceModal({
  isOpen,
  onClose,
  currentSale,
  ensureSale,
  exchangeRate,
  initialProduct = null,
  onSaleUpdated,
}) {
  const monetary = useMonetaryProfile();
  const isSingleMode = monetary?.mode === 'Single';
  const primarySymbol = monetary?.primarySymbol || '$';
  const secondarySymbol = monetary?.secondarySymbol || 'Bs.S';
  const primaryCurrencyCodeLabel = displayCurrencyCode(monetary?.primaryCurrencyCode);
  const { startWait } = useAuthorization() || {};

  const effectiveRate = Number(exchangeRate) || Number(currentSale?.appliedRate) || 0;

  const [query, setQuery] = useState('');
  const [results, setResults] = useState([]);
  const [selectedProduct, setSelectedProduct] = useState(initialProduct);
  const [quantityText, setQuantityText] = useState('1');
  const [usdText, setUsdText] = useState('');
  const [localText, setLocalText] = useState('');
  const [lastEditedCurrency, setLastEditedCurrency] = useState(null);
  const [error, setError] = useState('');
  const [isSubmitting, setIsSubmitting] = useState(false);

  const submitLockRef = useRef(false);
  const idempotencyHolderRef = useRef(createIdempotentAttemptHolder(() => generateIdempotencyKey('sale-item')));
  const usdInputRef = useRef(null);
  const searchInputRef = useRef(null);

  useEffect(() => {
    if (!isOpen) return;
    setSelectedProduct(initialProduct || null);
    setQuery('');
    setResults([]);
    setQuantityText('1');
    setUsdText('');
    setLocalText('');
    setLastEditedCurrency(null);
    setError('');
    setIsSubmitting(false);
    submitLockRef.current = false;
    idempotencyHolderRef.current.reset();

    const timer = setTimeout(() => {
      if (initialProduct) {
        usdInputRef.current?.focus();
      } else {
        searchInputRef.current?.focus();
      }
    }, 20);
    return () => clearTimeout(timer);
  }, [isOpen, initialProduct]);

  useEffect(() => {
    if (!isOpen || selectedProduct || !query.trim()) {
      setResults([]);
      return undefined;
    }

    const controller = new AbortController();
    const timer = setTimeout(() => {
      getProductSuggestions(query.trim(), controller.signal)
        .then((list) => {
          if (controller.signal.aborted) return;
          const valid = (Array.isArray(list) ? list : []).filter(
            (p) => p?.id > 0 && !p.isGroupHeader && !p.isCashAdvance,
          );
          setResults(valid.slice(0, 8));
        })
        .catch(() => {
          if (!controller.signal.aborted) setResults([]);
        });
    }, 180);

    return () => {
      clearTimeout(timer);
      controller.abort();
    };
  }, [isOpen, selectedProduct, query]);

  const derived = useMemo(
    () =>
      deriveManualPriceValues({
        usdText,
        localText,
        exchangeRate: effectiveRate,
        isSingleMode,
        quantityText,
        isFractional: Boolean(selectedProduct?.isFractional),
        lastEditedCurrency,
      }),
    [usdText, localText, effectiveRate, isSingleMode, quantityText, selectedProduct?.isFractional, lastEditedCurrency],
  );

  const isFractionalProduct = Boolean(selectedProduct?.isFractional);
  const quantityValidation = useMemo(
    () => validateManualPriceQuantity(quantityText, isFractionalProduct),
    [quantityText, isFractionalProduct],
  );
  const trimmedQuantityText = String(quantityText ?? '').trim();
  const quantityErrorMessage = quantityValidation.ok
    || trimmedQuantityText === ''
    || /[.,]$/.test(trimmedQuantityText)
    ? ''
    : quantityValidation.error;
  const quantityUnitLabel = isFractionalProduct
    ? resolveUnitOfMeasureLabel(selectedProduct?.unitOfMeasure)
    : 'Und';

  const comparison = useMemo(
    () =>
      computeManualPriceComparison({
        product: selectedProduct,
        derived,
        exchangeRate: effectiveRate,
        isSingleMode,
      }),
    [selectedProduct, derived, effectiveRate, isSingleMode],
  );

  if (!isOpen) return null;

  // El contexto nace en manualPriceLogic; este wrapper agrega el catálogo (SKU, precio base)
  // y la comparativa ya calculada para que el modal de espera muestre base vs. solicitado.
  const startWaitWithManualPriceDetails = typeof startWait === 'function'
    ? ({ context, retry }) => startWait({
        context: normalizeManualPriceAuthorizationContext(context, {
          product: selectedProduct,
          basePriceUsd: comparison.baseUsd,
          basePriceLocal: comparison.baseLocal,
          newPriceUsd: derived.ok ? derived.unitPriceUsd : null,
          newPriceLocal: derived.ok ? derived.unitPriceLocal : null,
          exchangeRate: effectiveRate,
        }),
        retry,
      })
    : undefined;

  const variation = formatVariationBadge(comparison, primarySymbol);

  const handleUsdTextChange = (text) => {
    const next = syncManualPriceOnUsdChange(sanitizeDecimalInput(text, { maxDecimals: 4, maxLength: 17 }), {
      exchangeRate: effectiveRate,
      isSingleMode,
    });
    setUsdText(next.usdText);
    setLocalText(next.localText);
    setLastEditedCurrency(next.lastEditedCurrency);
    if (error) setError('');
  };

  const handleUsdChange = (e) => handleUsdTextChange(e.target.value);

  const handleLocalTextChange = (text) => {
    const next = syncManualPriceOnLocalChange(sanitizeDecimalInput(text, { allowLocalThousands: true }), {
      exchangeRate: effectiveRate,
    });
    setLocalText(next.localText);
    setUsdText(next.usdText);
    setLastEditedCurrency(next.lastEditedCurrency);
    if (error) setError('');
  };

  const handleLocalChange = (e) => handleLocalTextChange(e.target.value);

  const handleQuantityTextChange = (text) => {
    const next = sanitizeQuantityText(sanitizeQuantityInput(text, { allowDecimal: isFractionalProduct }), isFractionalProduct);
    if (next === null) return;
    setQuantityText(next);
    if (error) setError('');
  };

  const handleQuantityChange = (e) => handleQuantityTextChange(e.target.value);

  const handleSelectProduct = (product) => {
    setSelectedProduct(product);
    setResults([]);
    setQuantityText((current) => coerceQuantityTextForProduct(current, Boolean(product?.isFractional)));
    setTimeout(() => usdInputRef.current?.focus(), 10);
  };

  const handleSubmit = async (e) => {
    e.preventDefault();
    if (submitLockRef.current) return;
    setError('');

    if (!selectedProduct?.id) {
      setError('Seleccione un producto para fijar el precio manual.');
      return;
    }

    if (!derived.ok) {
      setError(derived.error);
      return;
    }

    submitLockRef.current = true;
    setIsSubmitting(true);
    try {
      let sale = currentSale;
      if (!sale?.id && typeof ensureSale === 'function') {
        sale = await ensureSale();
      }
      if (!sale?.id) {
        setError('No se pudo iniciar la venta activa.');
        return;
      }

      const outcome = await submitManualPriceItem({
        saleId: sale.id,
        product: selectedProduct,
        quantity: derived.quantity,
        unitPriceUsd: derived.unitPriceUsd,
        unitPriceLocal: derived.unitPriceLocal,
        exchangeRate: effectiveRate,
        idempotencyHolder: idempotencyHolderRef.current,
        addItemFn: addItemToSale,
        startWait: startWaitWithManualPriceDetails,
      });

      if (outcome.status === 'succeeded' && outcome.sale) {
        onSaleUpdated?.(outcome.sale);
        onClose?.();
      } else if (outcome.status === 'rejected') {
        setError(outcome.reason ? `Autorización rechazada: ${outcome.reason}` : 'Autorización rechazada por el supervisor.');
      } else if (outcome.status === 'expired') {
        setError('La solicitud de autorización expiró. Intente nuevamente.');
      }
    } catch (err) {
      setError(err?.message || 'No se pudo agregar el producto con precio manual.');
    } finally {
      submitLockRef.current = false;
      setIsSubmitting(false);
    }
  };

  const canSubmit = Boolean(selectedProduct?.id) && derived.ok && !isSubmitting;

  return (
    <div className="mp-overlay" role="dialog" aria-modal="true" aria-labelledby="mp-modal-title" data-testid="manual-price-modal">
      <div className="mp-modal">
        <div className="mp-header">
          <div className="mp-header-left">
            <span className="mp-icon-badge" aria-hidden="true">
              <Pencil size={17} />
            </span>
            <h3 id="mp-modal-title" className="mp-title">Precio Manual (F6)</h3>
          </div>
          <div className="mp-header-right">
            {!isSingleMode && effectiveRate > 0 && (
              <span className="mp-rate-chip" data-testid="manual-price-rate-chip">
                Tasa: {secondarySymbol} {formatAmount(effectiveRate)}
                {primaryCurrencyCodeLabel ? ` / ${primaryCurrencyCodeLabel}` : ''}
              </span>
            )}
            <button type="button" className="mp-close-btn" onClick={onClose} aria-label="Cerrar" disabled={isSubmitting}>
              <X size={18} />
            </button>
          </div>
        </div>

        <form onSubmit={handleSubmit}>
          <div className="mp-body">
            {selectedProduct ? (
              <div className="mp-selected-card" data-testid="manual-price-product-card">
                <div className="mp-selected-info">
                  <span className="mp-selected-name">{selectedProduct.name}</span>
                  {selectedProduct.sku && (
                    <span className="mp-selected-sku">SKU: {selectedProduct.sku}</span>
                  )}
                </div>
                <button
                  type="button"
                  className="mp-change-btn"
                  onClick={() => {
                    setSelectedProduct(null);
                    setQuantityText('1');
                    setUsdText('');
                    setLocalText('');
                    setLastEditedCurrency(null);
                  }}
                  disabled={isSubmitting}
                >
                  Cambiar
                </button>
              </div>
            ) : (
              <div className="mp-field">
                <label htmlFor="mp-product-search" className="mp-field-label">Producto *</label>
                <input
                  ref={searchInputRef}
                  id="mp-product-search"
                  className="mp-input"
                  type="text"
                  maxLength={120}
                  placeholder="Buscar producto por nombre o SKU..."
                  value={query}
                  onChange={(e) => setQuery(e.target.value)}
                  disabled={isSubmitting}
                />
                {results.length > 0 && (
                  <div className="mp-search-results">
                    {results.map((p) => (
                      <button
                        key={p.id}
                        type="button"
                        className="mp-search-item"
                        onClick={() => handleSelectProduct(p)}
                      >
                        <span>{p.name}</span>
                        <span>{primarySymbol} {formatAmount(p.priceUSD)}</span>
                      </button>
                    ))}
                  </div>
                )}
              </div>
            )}

            <div className="mp-field mp-qty-row">
              <label htmlFor="mp-qty" className="mp-field-label">
                <span>
                  Cantidad
                  <span className="mp-required" aria-hidden="true">*</span>
                </span>
                <span className="mp-field-hint">
                  {isFractionalProduct
                    ? `(peso / decimal${quantityUnitLabel !== 'Und' ? ` · ${quantityUnitLabel}` : ''})`
                    : '(entera)'}
                </span>
              </label>
              <input
                id="mp-qty"
                className="mp-input"
                type="text"
                inputMode={isFractionalProduct ? 'decimal' : 'numeric'}
                maxLength={isFractionalProduct ? QUANTITY_FRACTIONAL_MAX_LENGTH : QUANTITY_INTEGER_MAX_LENGTH}
                autoComplete="off"
                value={quantityText}
                onChange={handleQuantityChange}
                onPaste={(e) => {
                  e.preventDefault();
                  handleQuantityTextChange(e.clipboardData?.getData('text') ?? '');
                }}
                onKeyDown={(e) => {
                  if (!isFractionalProduct && (e.key === '.' || e.key === ',' || e.key === 'Decimal')) {
                    e.preventDefault();
                  }
                }}
                disabled={isSubmitting}
                data-testid="manual-price-qty"
              />
            </div>

            <div className={isSingleMode ? 'mp-grid-1' : 'mp-grid-2'}>
              <div className="mp-field">
                <label htmlFor="mp-usd" className="mp-field-label">
                  Precio unitario ({primarySymbol})
                </label>
                <div className="mp-currency-wrap">
                  <span className="mp-currency-prefix">{primarySymbol}</span>
                  <input
                    ref={usdInputRef}
                    id="mp-usd"
                    className="mp-currency-input"
                    type="text"
                    inputMode="decimal"
                    maxLength={17}
                    placeholder="0,00"
                    value={usdText}
                    onChange={handleUsdChange}
                    onPaste={(e) => {
                      e.preventDefault();
                      handleUsdTextChange(e.clipboardData?.getData('text') ?? '');
                    }}
                    disabled={isSubmitting}
                    data-testid="manual-price-usd-input"
                  />
                </div>
              </div>

              {!isSingleMode && (
                <div className="mp-field">
                  <label htmlFor="mp-local" className="mp-field-label">
                    Precio unitario ({secondarySymbol})
                  </label>
                  <div className="mp-currency-wrap">
                    <span className="mp-currency-prefix">{secondarySymbol}</span>
                    <input
                      id="mp-local"
                      className="mp-currency-input"
                      type="text"
                      inputMode="decimal"
                      maxLength={18}
                      placeholder="0,00"
                      value={localText}
                      onChange={handleLocalChange}
                      onPaste={(e) => {
                        e.preventDefault();
                        handleLocalTextChange(e.clipboardData?.getData('text') ?? '');
                      }}
                      disabled={isSubmitting}
                      data-testid="manual-price-local-input"
                    />
                  </div>
                </div>
              )}
            </div>

            {selectedProduct && (
              <div className="mp-compare-panel" data-testid="manual-price-comparison">
                <div className="mp-compare-grid">
                  <div className="mp-compare-col mp-compare-col--base">
                    <span className="mp-compare-heading">PRECIO BASE (CATÁLOGO)</span>
                    <span className="mp-compare-usd" data-testid="manual-price-base-usd">
                      {primarySymbol} {formatAmount(comparison.baseUsd)}
                    </span>
                    {!isSingleMode && (
                      <span className="mp-compare-local" data-testid="manual-price-base-local">
                        {secondarySymbol} {formatAmount(comparison.baseLocal)}
                      </span>
                    )}
                  </div>

                  <div className="mp-compare-col mp-compare-col--desired">
                    <span className="mp-compare-heading">PRECIO MANUAL DESEADO</span>
                    <span className="mp-compare-usd" data-testid="manual-price-desired-usd">
                      {comparison.hasDesired ? `${primarySymbol} ${formatAmount(comparison.desiredUsd)}` : '—'}
                    </span>
                    {!isSingleMode && (
                      <span className="mp-compare-local" data-testid="manual-price-desired-local">
                        {comparison.hasDesired ? `${secondarySymbol} ${formatAmount(comparison.desiredLocal)}` : '—'}
                      </span>
                    )}
                    <span
                      className={`mp-variation-badge mp-variation-badge--${variation.tone}`}
                      data-testid="manual-price-variation-badge"
                    >
                      {variation.text}
                    </span>
                  </div>
                </div>

                {comparison.hasDesired && (
                  <div
                    className={`mp-line-total-strip ${comparison.quantity > 1 ? 'mp-line-total-strip--highlight' : ''}`}
                    data-testid="manual-price-line-total"
                  >
                    <span>Total línea (Cant: {comparison.quantity})</span>
                    <span className="mp-line-total-values">
                      <span>{primarySymbol} {formatAmount(comparison.lineTotalUsd)}</span>
                      {!isSingleMode && (
                        <span>· {secondarySymbol} {formatAmount(comparison.lineTotalLocal)}</span>
                      )}
                    </span>
                  </div>
                )}
              </div>
            )}

            {(error || quantityErrorMessage) && (
              <p className="mp-error" role="alert" data-testid="manual-price-error">
                {error || quantityErrorMessage}
              </p>
            )}
          </div>

          <div className="mp-footer">
            <button type="button" className="mp-btn-cancel" onClick={onClose} disabled={isSubmitting}>
              Cancelar
            </button>
            <button
              type="submit"
              className="mp-btn-primary"
              disabled={!canSubmit}
              data-testid="manual-price-submit-btn"
            >
              {isSubmitting ? 'Aplicando...' : 'Agregar con precio manual'}
            </button>
          </div>
        </form>
      </div>
    </div>
  );
}
