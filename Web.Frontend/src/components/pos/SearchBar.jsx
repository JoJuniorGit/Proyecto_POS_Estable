import { useState, useEffect, useRef, forwardRef, useImperativeHandle, useId } from 'react';
import { Search, X } from 'lucide-react';
import { getProductSuggestions } from '../../services/productsApi';
import SuggestionList from './SuggestionList';
import { useExchangeRate } from '../../context/ExchangeRateContext';
import { useDebounce } from '../../hooks/useDebounce';
import { shouldRefetchOnRateChange } from '../../utils/formatters';

/**
 * 8.186-T7 (S1, refactor H3): decisión del ÚNICO efecto de búsqueda para un commit de React.
 * El efecto corre una vez por commit cuando cambia [exchangeRate, debouncedQuery];
 * esta función fusiona los dos efectos de 8.186-T2 en UNA acción: 'clear' sin búsqueda activa,
 * 'skip' cuando el cambio no amerita petición (transición inicial 0 → tasa o repeticiones, vía
 * shouldRefetchOnRateChange) y 'fetch' cuando cambió la consulta o la tasa real.
 * Tasa y consulta en el mismo commit producen un solo 'fetch' (elimina la duplicación H3).
 * @param {{rate: number, query: string}} previousTrigger
 * @param {{rate: number, query: string}} nextTrigger
 * @returns {'clear'|'skip'|'fetch'}
 */
export function resolveSuggestionFetchMode(previousTrigger, nextTrigger) {
  const previous = previousTrigger || {};
  const next = nextTrigger || {};
  if (!String(next.query || '').trim()) return 'clear';

  if (previous.query !== next.query) return 'fetch';

  return shouldRefetchOnRateChange(previous.rate, next.rate) ? 'fetch' : 'skip';
}

/**
 * Traduce una tecla del buscador a una acción del desplegable (lógica pura, testeable).
 * Reutiliza el contrato de HoldSaleModal: flechas con wrap-around y Enter sobre la activa.
 */
export function resolveSuggestionKeyAction(key, { isOpen, activeIndex, resultCount }) {
  if (key === 'Escape') return { type: isOpen ? 'close' : 'none' };
  if (!isOpen || resultCount <= 0) return { type: 'none' };

  if (key === 'ArrowDown') {
    return { type: 'move', index: activeIndex < resultCount - 1 ? activeIndex + 1 : 0 };
  }
  if (key === 'ArrowUp') {
    return { type: 'move', index: activeIndex > 0 ? activeIndex - 1 : resultCount - 1 };
  }
  if (key === 'Enter') {
    return { type: 'select', index: activeIndex >= 0 && activeIndex < resultCount ? activeIndex : 0 };
  }
  return { type: 'none' };
}

const SearchBar = forwardRef(function SearchBar({ onSelectProduct, ariaLabel }, ref) {
  const [query, setQuery] = useState('');
  const [suggestions, setSuggestions] = useState([]);
  const [loading, setLoading] = useState(false);
  const [isOpen, setIsOpen] = useState(false);
  const [activeIndex, setActiveIndex] = useState(-1);
  const searchRef = useRef(null);
  const inputRef = useRef(null);
  const listId = useId();
  const { exchangeRate } = useExchangeRate();

  const debouncedQuery = useDebounce(query, 300);

  // 8.186-T7 (S1, H3): UN solo camino de fetch de sugerencias. El efecto corre una vez por commit
  // cuando cambia [exchangeRate, debouncedQuery] y `resolveSuggestionFetchMode` decide:
  // consulta cambiada → fetch; tasa real distinta (SignalR) → refetch para reproyectar el
  // efectivo; transición inicial 0 → tasa o repeticiones → skip (el fetch ya usó la proyección del
  // servidor); sin consulta activa → clear. Tasa y consulta en el mismo commit → un único fetch.
  const previousTriggerRef = useRef({ rate: exchangeRate, query: debouncedQuery });
  const fetchControllerRef = useRef(null);

  useEffect(() => {
    const previousTrigger = previousTriggerRef.current;
    const nextTrigger = { rate: exchangeRate, query: debouncedQuery };
    previousTriggerRef.current = nextTrigger;

    const mode = resolveSuggestionFetchMode(previousTrigger, nextTrigger);

    if (mode === 'clear') {
      fetchControllerRef.current?.abort();
      fetchControllerRef.current = null;
      setSuggestions([]);
      setIsOpen(false);
      setLoading(false);
      setActiveIndex(-1);
      return;
    }
    if (mode === 'skip') return;

    // Cada nuevo disparo aborta la petición anterior; sólo la petición vigente cierra el loading.
    fetchControllerRef.current?.abort();
    const controller = new AbortController();
    fetchControllerRef.current = controller;
    setLoading(true);

    getProductSuggestions(debouncedQuery, controller.signal)
      .then((results) => {
        if (controller.signal.aborted) return;
        setSuggestions(results || []);
        setActiveIndex(-1);
        setIsOpen(true);
      })
      .catch((err) => {
        if (err.name !== 'AbortError') {
          console.error('[SearchBar] Error en búsqueda:', err);
          setSuggestions([]);
        }
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false);
      });
  }, [exchangeRate, debouncedQuery]);

  // El fetch en vuelo se aborta al desmontar (abortar sin petición es no-op, StrictMode-safe).
  useEffect(() => () => {
    fetchControllerRef.current?.abort();
    fetchControllerRef.current = null;
  }, []);

  // Permite que la página POS limpie el buscador o le dé foco con F2.
  useImperativeHandle(ref, () => ({
    setQuery: (text) => {
      setQuery(text);
    },
    focus: () => {
      inputRef.current?.focus();
      inputRef.current?.select();
    },
    clear: () => {
      setQuery('');
      setSuggestions([]);
      setIsOpen(false);
      setActiveIndex(-1);
    },
    isDropdownOpen: () => isOpen,
  }));

  // Handle outside click to close dropdown
  useEffect(() => {
    function handleClickOutside(event) {
      if (searchRef.current && !searchRef.current.contains(event.target)) {
        setIsOpen(false);
        setActiveIndex(-1);
      }
    }
    document.addEventListener('mousedown', handleClickOutside);
    return () => document.removeEventListener('mousedown', handleClickOutside);
  }, []);

  const handleSelect = (product) => {
    onSelectProduct(product);
    setQuery('');
    setSuggestions([]);
    setIsOpen(false);
    setActiveIndex(-1);

    // Re-enfocar el campo de búsqueda inmediatamente sólo si no hay un modal abriéndose/abierto
    if (!document.querySelector('.modal-backdrop, .modal, [role="dialog"]')) {
      inputRef.current?.focus();
    }
  };

  const handleKeyDown = (e) => {
    const action = resolveSuggestionKeyAction(e.key, {
      isOpen,
      activeIndex,
      resultCount: suggestions.length,
    });

    if (action.type === 'move') {
      e.preventDefault();
      setActiveIndex(action.index);
      return;
    }
    if (action.type === 'select') {
      e.preventDefault();
      handleSelect(suggestions[action.index]);
      return;
    }
    if (action.type === 'close') {
      e.preventDefault();
      setIsOpen(false);
      setActiveIndex(-1);
    }
  };

  return (
    <div className="search-bar-container" ref={searchRef}>
      <div className="search-input-wrapper">
        <Search className="search-icon" size={18} />
        <input
          ref={inputRef}
          type="text"
          maxLength={120}
          className="search-input pos-search-input"
          data-scanner-trap="true"
          role="combobox"
          aria-expanded={isOpen}
          aria-controls={listId}
          aria-autocomplete="list"
          aria-activedescendant={activeIndex >= 0 ? `${listId}-option-${activeIndex}` : undefined}
          aria-label={ariaLabel || undefined}
          placeholder="Buscar producto por nombre o código (F2)..."
          value={query}
          onChange={(e) => {
            setQuery(e.target.value);
            setActiveIndex(-1);
          }}
          onFocus={() => {
            setActiveIndex(-1);
            if (query.trim()) setIsOpen(true);
          }}
          onKeyDown={handleKeyDown}
        />
        {query && (
          <button
            type="button"
            className="search-clear-btn"
            onClick={() => {
              setQuery('');
              setSuggestions([]);
              setIsOpen(false);
              setActiveIndex(-1);
            }}
          >
            <X size={16} />
          </button>
        )}
      </div>

      {isOpen && (
        <SuggestionList
          listId={listId}
          suggestions={suggestions}
          isLoading={loading}
          activeIndex={activeIndex}
          onActiveIndexChange={setActiveIndex}
          onSelectSuggestion={handleSelect}
          onClose={() => {
            setIsOpen(false);
            setActiveIndex(-1);
          }}
          exchangeRate={exchangeRate}
        />
      )}
    </div>
  );
});

export default SearchBar;
