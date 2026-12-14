import { useState, useEffect } from 'react';
import { X, Loader2, Package, ArrowRight, AlertCircle, Link2 } from 'lucide-react';
import { api } from '../../services/api';
import { resolveBsSPrice, resolveEffectiveBsS } from '../../utils/formatters';
import { useMonetaryProfile } from '../../context/MonetaryProfileContext';
import './VariantSelectorModal.css';

function formatVariantTitle(variantName, parentName) {
  if (!variantName) return '';
  if (!parentName) return variantName;

  const pTrim = parentName.trim();
  const vTrim = variantName.trim();
  const pLower = pTrim.toLowerCase();
  const vLower = vTrim.toLowerCase();

  // 1. Eliminación de prefijo directo idéntico (case-insensitive)
  if (vLower.startsWith(pLower)) {
    const remainder = vTrim.slice(pTrim.length).replace(/^[\s\-–—/:]+/, '').trim();
    if (remainder.length >= 2) return remainder;
  }

  // 2. Eliminación de palabras redundantes compartidas con el padre al inicio
  const parentWords = pLower.split(/\s+/).filter((w) => w.length > 2);
  const words = vTrim.split(/\s+/);
  let startIdx = 0;
  while (startIdx < words.length - 1) {
    const wLower = words[startIdx].toLowerCase();
    if (parentWords.includes(wLower) || ['bebida', 'refresco', 'galleta', 'producto'].includes(wLower)) {
      startIdx++;
    } else {
      break;
    }
  }

  if (startIdx > 0) {
    const simplified = words.slice(startIdx).join(' ').replace(/^[\s\-–—/:]+/, '').trim();
    if (simplified.length >= 2) return simplified;
  }

  return variantName;
}

/**
 * 8.186-T2 (S1/S3): Bs.S mostrado en cada tarjeta de variante. Prioriza el EFECTIVO proyectado
 * por el servidor (`effectivePriceBsS`, motor único + tasa vigente); el canónico (retail USD de la
 * variante o del padre × tasa, 8.143) queda solo como fallback documentado si el campo falta o
 * viene <= 0.
 */
export function resolveVariantDisplayBsS(variant, basePriceUSD, exchangeRate) {
  return resolveEffectiveBsS(
    variant.effectivePriceBsS,
    resolveBsSPrice(variant.priceRetailUSD || basePriceUSD, variant.priceBsS, exchangeRate)
  );
}

export function VariantGrid({ variants, parentProduct, exchangeRate, onSelect }) {
  const { mode, formatPrimary, formatSecondary } = useMonetaryProfile();
  const isDual = mode === 'Dual';
  const basePriceUSD = parentProduct.priceRetailUSD || parentProduct.priceUSD || 0;

  return (
    <div className="vs-grid">
      {variants.map((v) => {
        const displayName = formatVariantTitle(v.name, parentProduct.name);
        const stock = v.availableQuantity ?? v.stockQuantity;
        const isOutOfStock = stock <= 0;
        const stockTone = isOutOfStock ? 'out' : stock <= 5 ? 'low' : '';
        // 8.186-T2 (S1/S3): el servidor proyecta el Bs.S efectivo; el canónico queda
        // solo como fallback documentado dentro del resolvedor.
        const displayBsS = resolveVariantDisplayBsS(v, basePriceUSD, exchangeRate);

        return (
          <button
            key={v.id}
            className="vs-card"
            onClick={() => onSelect(v)}
            disabled={isOutOfStock}
            type="button"
          >
            <div className="vs-card-top">
              <div className="vs-card-id">
                <span className="vs-name" title={v.name}>{displayName}</span>
                <span className="vs-sku">SKU: {v.sku || '-'}</span>
              </div>
              <div className="vs-price">
                <span className="vs-price-main">
                  {displayBsS > 0 ? formatSecondary(displayBsS) : ''}
                </span>
                {isDual && (
                  <span className="vs-price-ref">Ref: {formatPrimary(v.priceRetailUSD || basePriceUSD)}</span>
                )}
              </div>
            </div>
            <div className="vs-card-bottom">
              <span
                className={`vs-stock ${stockTone}`}
                title={v.isStockShared ? 'Inventario compartido' : undefined}
              >
                {v.isStockShared && <Link2 size={12} />}
                {isOutOfStock ? 'Agotado' : `${stock} disponibles`}
              </span>
              {!isOutOfStock && (
                <span className="vs-cta">Seleccionar <ArrowRight size={14} aria-hidden="true" /></span>
              )}
            </div>
          </button>
        );
      })}
    </div>
  );
}

export default function VariantSelectorModal({ isOpen, onClose, parentProduct, onSelectVariant, exchangeRate }) {
  const [variants, setVariants] = useState([]);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');

  useEffect(() => {
    if (!isOpen || !parentProduct?.id) {
      setVariants([]);
      setError('');
      return;
    }

    let isMounted = true;
    const fetchVariants = async () => {
      setLoading(true);
      setError('');
      try {
        const data = await api.get(`/api/products/${parentProduct.id}/variants`);
        if (isMounted) {
          setVariants(Array.isArray(data) ? data : []);
        }
      } catch (err) {
        if (isMounted) {
          console.error('[VariantSelectorModal] Error al obtener variantes:', err);
          setError('No se pudieron cargar las variantes del producto.');
        }
      } finally {
        if (isMounted) {
          setLoading(false);
        }
      }
    };

    fetchVariants();

    return () => {
      isMounted = false;
    };
  }, [isOpen, parentProduct]);

  useEffect(() => {
    if (!isOpen) return undefined;
    const onKey = (e) => { if (e.key === 'Escape') onClose(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [isOpen, onClose]);

  if (!isOpen || !parentProduct) return null;

  const handleSelect = (variant) => {
    onSelectVariant(variant);
    onClose();
  };

  return (
    <div className="modal-overlay" onClick={onClose}>
      <div
        className="vs-modal variant-selector-modal"
        role="dialog"
        aria-modal="true"
        aria-labelledby="vs-modal-title"
        onClick={(e) => e.stopPropagation()}
      >
        <div className="vs-header">
          <span className="vs-badge" aria-hidden="true"><Package size={18} /></span>
          <div className="vs-heading">
            <h3 id="vs-modal-title" className="vs-title">{parentProduct.name}</h3>
            <p className="vs-subtitle">Seleccione la variante para agregar a la venta</p>
          </div>
          <button type="button" className="vs-close" onClick={onClose} aria-label="Cerrar modal">
            <X size={18} />
          </button>
        </div>

        <div className="vs-body">
          {loading && (
            <div className="vs-state">
              <Loader2 className="animate-spin" size={32} />
              <span>Cargando sabores y presentaciones...</span>
            </div>
          )}

          {error && (
            <div className="vs-state vs-error" role="alert">
              <AlertCircle size={20} />
              <span>{error}</span>
            </div>
          )}

          {!loading && !error && variants.length === 0 && (
            <div className="vs-state">
              <p>Este producto no tiene presentaciones activas registradas.</p>
            </div>
          )}

          {!loading && variants.length > 0 && (
            <VariantGrid variants={variants} parentProduct={parentProduct} exchangeRate={exchangeRate} onSelect={handleSelect} />
          )}
        </div>

        <div className="vs-footer">
          <span className="vs-hint">Esc para cancelar</span>
          <button type="button" className="vs-btn-cancel" onClick={onClose}>
            Cancelar
          </button>
        </div>
      </div>
    </div>
  );
}
