import { useId, useMemo, useState } from 'react';
import { ChevronDown, ChevronUp } from 'lucide-react';
import { useCurrencyFormat } from '../../context/CurrencyFormatContext';
import { displayCurrencyCode, normalizeCurrencyCode } from '../../utils/monetaryProfile';
import './DenominationCalculator.css';

/**
 * S3: UI-only bill/coin calculator for the Cashier blind closure. Denominations are common
 * USD/VES values; quantities never persist and only feed the row's declared native amount.
 */
export const DENOMINATION_CATALOGS = Object.freeze({
  USD: Object.freeze([
    { id: 'usd-100', value: 100, kind: 'bill' },
    { id: 'usd-50', value: 50, kind: 'bill' },
    { id: 'usd-20', value: 20, kind: 'bill' },
    { id: 'usd-10', value: 10, kind: 'bill' },
    { id: 'usd-5', value: 5, kind: 'bill' },
    { id: 'usd-2', value: 2, kind: 'bill' },
    { id: 'usd-1', value: 1, kind: 'bill' },
    { id: 'usd-0.5', value: 0.5, kind: 'coin' },
    { id: 'usd-0.25', value: 0.25, kind: 'coin' },
    { id: 'usd-0.1', value: 0.1, kind: 'coin' },
    { id: 'usd-0.05', value: 0.05, kind: 'coin' },
    { id: 'usd-0.01', value: 0.01, kind: 'coin' },
  ]),
  VES: Object.freeze([
    { id: 'ves-1000', value: 1000, kind: 'bill' },
    { id: 'ves-500', value: 500, kind: 'bill' },
    { id: 'ves-200', value: 200, kind: 'bill' },
    { id: 'ves-100', value: 100, kind: 'bill' },
    { id: 'ves-50', value: 50, kind: 'bill' },
    { id: 'ves-20', value: 20, kind: 'bill' },
    { id: 'ves-10', value: 10, kind: 'bill' },
    { id: 'ves-5', value: 5, kind: 'bill' },
    { id: 'ves-2', value: 2, kind: 'bill' },
    { id: 'ves-1', value: 1, kind: 'bill' },
    { id: 'ves-0.5', value: 0.5, kind: 'coin' },
  ]),
});

export function getDenominationCatalog(currency) {
  const canonical = normalizeCurrencyCode(currency);
  if (!canonical) return [];
  return DENOMINATION_CATALOGS[canonical] || [];
}

export function normalizeDenominationQuantities(quantities = {}) {
  if (!quantities || typeof quantities !== 'object') return {};
  const normalized = {};
  for (const [key, rawValue] of Object.entries(quantities)) {
    const value = Number(rawValue);
    if (Number.isFinite(value) && value > 0) {
      normalized[key] = Math.floor(value);
    }
  }
  return normalized;
}

/**
 * Sums denomination quantities (keyed by catalog id or denomination value) into a 2-decimal
 * native total. Pure helper exported for tests.
 */
export function calculateDenominationTotal(catalogOrCurrency, quantities = {}) {
  const catalog = Array.isArray(catalogOrCurrency)
    ? catalogOrCurrency
    : getDenominationCatalog(catalogOrCurrency);
  const normalized = normalizeDenominationQuantities(quantities);
  const total = catalog.reduce((sum, denomination) => {
    const quantity = normalized[denomination.id] ?? normalized[String(denomination.value)] ?? 0;
    return sum + (Number(denomination.value) || 0) * quantity;
  }, 0);
  return Math.round((total + Number.EPSILON) * 100) / 100;
}

export default function DenominationCalculator({ currency, onApply, disabled = false }) {
  const { formatAmount } = useCurrencyFormat();
  const [isOpen, setIsOpen] = useState(false);
  const [quantities, setQuantities] = useState({});
  const catalog = useMemo(() => getDenominationCatalog(currency), [currency]);
  const panelId = useId();
  const currencyLabel = displayCurrencyCode(currency) || String(currency || '').trim().toUpperCase();

  if (catalog.length === 0) return null;

  const total = calculateDenominationTotal(catalog, quantities);

  const handleQuantityChange = (denominationId, rawValue) => {
    const digits = String(rawValue ?? '').replace(/[^\d]/g, '').slice(0, 6);
    const nextQuantities = {
      ...quantities,
      [denominationId]: digits === '' ? '' : digits,
    };
    setQuantities(nextQuantities);
    if (onApply) {
      onApply(calculateDenominationTotal(catalog, nextQuantities));
    }
  };

  return (
    <div className="denom-calc">
      <button
        type="button"
        className="denom-toggle"
        aria-expanded={isOpen}
        aria-controls={panelId}
        onClick={() => setIsOpen((previous) => !previous)}
        disabled={disabled}
      >
        <span>{isOpen ? <ChevronUp size={15} aria-hidden="true" /> : <ChevronDown size={15} aria-hidden="true" />}</span>
        <span>Calculadora de billetes</span>
      </button>

      {isOpen && (
        <div id={panelId} className="denom-panel">
          <p className="denom-note">
            Ingrese la cantidad de billetes y monedas; el total se aplica directamente al monto declarado de este método.
          </p>
          <div className="denom-grid">
            {catalog.map((denomination) => {
              const formattedValue = formatAmount(denomination.value, 2);
              const kindLabel = denomination.kind === 'bill' ? 'Billete' : 'Moneda';
              return (
                <label key={denomination.id} className="denom-item">
                  <span className="denom-item-label">
                    {kindLabel} {currencyLabel} {formattedValue}
                  </span>
                  <input
                    type="text"
                    inputMode="numeric"
                    className="denom-qty"
                    value={quantities[denomination.id] ?? ''}
                    onChange={(event) => handleQuantityChange(denomination.id, event.target.value)}
                    aria-label={`Cantidad de ${denomination.kind === 'bill' ? 'billetes' : 'monedas'} de ${currencyLabel} ${formattedValue}`}
                    data-denomination-value={String(denomination.value)}
                    disabled={disabled}
                  />
                </label>
              );
            })}
          </div>
          <div className="denom-total" aria-live="polite">
            <span>Total calculado</span>
            <strong>{currencyLabel} {formatAmount(total, 2)}</strong>
          </div>
        </div>
      )}
    </div>
  );
}
