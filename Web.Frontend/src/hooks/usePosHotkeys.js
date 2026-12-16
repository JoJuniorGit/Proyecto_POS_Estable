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
 * `isAnyModalOpen` cubre diálogos locales (confirmar limpiar/salir) que no tienen ruta propia
 * en `activeModal`: bloquean atajos y dejan Escape a cargo del propio diálogo.
 * @param {{ key?: string, code?: string, activeModal?: string|null, isAnyModalOpen?: boolean, isEditingInput?: boolean, enabled?: boolean }} state
 * @returns {{ type: 'escape'|'function'|'cart', action: string } | null}
 */
export function resolvePosHotkey({
  key = '',
  code = '',
  activeModal = null,
  isAnyModalOpen = false,
  isEditingInput = false,
  enabled = true,
} = {}) {
  if (!enabled) return null;

  const anyModalOpen = Boolean(activeModal) || Boolean(isAnyModalOpen);

  if (key === 'Escape') {
    if (anyModalOpen && !activeModal) return null;
    return { type: 'escape', action: anyModalOpen ? 'closeActiveModal' : 'escapeBackground' };
  }

  const isFunctionKey =
    key.length >= 2 &&
    key.startsWith('F') &&
    !isNaN(Number(key.substring(1)));

  if (isFunctionKey) {
    if (anyModalOpen) return { type: 'function', action: 'blockedByModal' };
    return { type: 'function', action: FUNCTION_KEY_ACTIONS[key] || 'unmapped' };
  }

  if (!anyModalOpen && !isEditingInput) {
    if (key === 'Delete' || key === 'Del') return { type: 'cart', action: 'deleteItem' };
    if (key === '+' || key === 'Add' || code === 'NumpadAdd') return { type: 'cart', action: 'increaseQuantity' };
    if (key === '-' || key === 'Subtract' || code === 'NumpadSubtract') return { type: 'cart', action: 'decreaseQuantity' };
  }

  return null;
}

/**
 * Function keys claim the event so browser defaults and lower handlers cannot run behind a
 * modal. Escape only blocks the native default and keeps bubbling: a nested topmost dialog
 * (e.g. the checkout discard ConfirmModal) listens on window bubble to close itself.
 * @param {{ type?: string } | null} hotkey
 * @returns {boolean}
 */
export function shouldStopHotkeyPropagation(hotkey) {
  return hotkey?.type === 'function';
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
  isAnyModalOpen = Boolean(activeModal),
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
    isAnyModalOpen,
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
      isAnyModalOpen,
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
    isAnyModalOpen,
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
        isAnyModalOpen: h.isAnyModalOpen,
        isEditingInput,
        enabled: h.enabled,
      });
      if (!hotkey) return;

      // Las teclas de función bloquean el comportamiento nativo y no deben llegar a otros
      // listeners; ESCAPE solo bloquea el default para que un diálogo anidado (ConfirmModal de
      // descarte) reciba el evento en bubble y se cierre. Las de carrito solo hacen preventDefault.
      e.preventDefault();
      if (shouldStopHotkeyPropagation(hotkey)) {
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
