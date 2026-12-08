import { useEffect, useRef } from 'react';

const FUNCTION_KEY_ACTIONS = Object.freeze({
  F1: 'checkout',
  F2: 'searchFocus',
  F3: 'changeCustomer',
  F4: 'hold',
  F5: 'syncRate',
  F6: 'manualPriceOrCashAdvance',
  F7: 'togglePriceList',
  F8: 'clearCart',
});

/**
 * 14B: resolución pura del atajo POS (sin DOM) para poder probar el gating de modales,
 * inputs y `enabled`. `type` decide preventDefault/stopPropagation en el listener.
 * @param {{ key?: string, code?: string, activeModal?: string|null, isEditingInput?: boolean, enabled?: boolean }} state
 * @returns {{ type: 'escape'|'function'|'cart', action: string } | null}
 */
export function resolvePosHotkey({
  key = '',
  code = '',
  activeModal = null,
  isEditingInput = false,
  enabled = true,
} = {}) {
  if (!enabled) return null;

  const isAnyModalOpen = Boolean(activeModal);

  if (key === 'Escape') {
    return { type: 'escape', action: isAnyModalOpen ? 'closeActiveModal' : 'escapeBackground' };
  }

  const isFunctionKey =
    key.length >= 2 &&
    key.startsWith('F') &&
    !isNaN(Number(key.substring(1)));

  if (isFunctionKey) {
    if (isAnyModalOpen) return { type: 'function', action: 'blockedByModal' };
    return { type: 'function', action: FUNCTION_KEY_ACTIONS[key] || 'unmapped' };
  }

  if (!isAnyModalOpen && !isEditingInput) {
    if (key === 'Delete' || key === 'Del') return { type: 'cart', action: 'deleteItem' };
    if (key === '+' || key === 'Add' || code === 'NumpadAdd') return { type: 'cart', action: 'increaseQuantity' };
    if (key === '-' || key === 'Subtract' || code === 'NumpadSubtract') return { type: 'cart', action: 'decreaseQuantity' };
  }

  return null;
}

/**
 * Hook global para manejo y homologación de atajos de teclado POS estándar.
 *
 * Características:
 * 1. Intercepta y bloquea atajos predeterminados del navegador (F1 Ayuda, F3 Buscar, F5 Recargar, etc.).
 * 2. Aplica gating estricto si hay un modal activo (`activeModal` / `isAnyModalOpen`).
 * 3. Protege las teclas de manipulación de carrito (+, -, Delete) cuando el foco está en un campo de texto editable.
 * 4. Soporta teclas numéricas estándar y del teclado numérico (NumpadAdd, NumpadSubtract).
 */
export function usePosHotkeys({
  activeModal = null,
  onCloseActiveModal,
  onEscapeBackground,
  onCheckout,
  onSearchFocus,
  onChangeCustomer,
  onHold,
  onSyncRate,
  onManualPrice,
  onCashAdvance,
  onTogglePriceList,
  onClearCart,
  onDeleteItem,
  onIncreaseQuantity,
  onDecreaseQuantity,
  enabled = true,
}) {
  // Mantener referencias actualizadas para evitar recrear listeners innecesariamente
  const handlersRef = useRef({
    activeModal,
    onCloseActiveModal,
    onEscapeBackground,
    onCheckout,
    onSearchFocus,
    onChangeCustomer,
    onHold,
    onSyncRate,
    onManualPrice,
    onCashAdvance,
    onTogglePriceList,
    onClearCart,
    onDeleteItem,
    onIncreaseQuantity,
    onDecreaseQuantity,
    enabled,
  });

  useEffect(() => {
    handlersRef.current = {
      activeModal,
      onCloseActiveModal,
      onEscapeBackground,
      onCheckout,
      onSearchFocus,
      onChangeCustomer,
      onHold,
      onSyncRate,
      onManualPrice,
      onCashAdvance,
      onTogglePriceList,
      onClearCart,
      onDeleteItem,
      onIncreaseQuantity,
      onDecreaseQuantity,
      enabled,
    };
  }, [
    activeModal,
    onCloseActiveModal,
    onEscapeBackground,
    onCheckout,
    onSearchFocus,
    onChangeCustomer,
    onHold,
    onSyncRate,
    onManualPrice,
    onCashAdvance,
    onTogglePriceList,
    onClearCart,
    onDeleteItem,
    onIncreaseQuantity,
    onDecreaseQuantity,
    enabled,
  ]);

  useEffect(() => {
    const handleKeyDown = (e) => {
      const h = handlersRef.current;
      const activeTag = document.activeElement?.tagName;
      const isEditingInput =
        ['INPUT', 'TEXTAREA', 'SELECT'].includes(activeTag) ||
        Boolean(document.activeElement?.isContentEditable);

      // 1-3. Gating único y testeable (modal/input/enabled) en resolvePosHotkey.
      const hotkey = resolvePosHotkey({
        key: e.key,
        code: e.code,
        activeModal: h.activeModal,
        isEditingInput,
        enabled: h.enabled,
      });
      if (!hotkey) return;

      // Teclas de función y ESCAPE siempre bloquean el comportamiento nativo; las de
      // carrito conservan el preventDefault sin stopPropagation del contrato original.
      e.preventDefault();
      if (hotkey.type === 'escape' || hotkey.type === 'function') {
        e.stopPropagation();
      }

      switch (hotkey.action) {
        case 'closeActiveModal':
          h.onCloseActiveModal?.();
          return;
        case 'escapeBackground':
          h.onEscapeBackground?.();
          return;
        case 'blockedByModal':
        case 'unmapped':
          return;
        case 'checkout':
          h.onCheckout?.();
          return;
        case 'searchFocus':
          h.onSearchFocus?.();
          return;
        case 'changeCustomer':
          h.onChangeCustomer?.();
          return;
        case 'hold':
          h.onHold?.();
          return;
        case 'syncRate':
          h.onSyncRate?.();
          return;
        case 'manualPriceOrCashAdvance':
          (h.onManualPrice ?? h.onCashAdvance)?.();
          return;
        case 'togglePriceList':
          h.onTogglePriceList?.();
          return;
        case 'clearCart':
          h.onClearCart?.();
          return;
        case 'deleteItem':
          h.onDeleteItem?.();
          return;
        case 'increaseQuantity':
          h.onIncreaseQuantity?.();
          return;
        case 'decreaseQuantity':
          h.onDecreaseQuantity?.();
          return;
        default:
          return;
      }
    };

    // Usar 'capture: true' para interceptar antes de que el navegador o componentes hijos capturen el evento
    window.addEventListener('keydown', handleKeyDown, true);
    return () => window.removeEventListener('keydown', handleKeyDown, true);
  }, []);
}
