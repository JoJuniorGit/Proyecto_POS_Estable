// 14B: gating de los atajos POS (modal abierto, foco en input, enabled) extraído como helper
// puro; el hook conserva el mismo comportamiento de listener.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import { resolvePosHotkey, shouldStopHotkeyPropagation } from './usePosHotkeys.js';

describe('usePosHotkeys gating [14B]', () => {
  it('1. resolves nothing when the hook is disabled', () => {
    assert.strictEqual(resolvePosHotkey({ key: 'F1', enabled: false }), null);
    assert.strictEqual(resolvePosHotkey({ key: 'Escape', enabled: false }), null);
  });

  it('2. routes Escape to the topmost modal, otherwise to the background', () => {
    assert.deepStrictEqual(
      resolvePosHotkey({ key: 'Escape', activeModal: 'checkout' }),
      { type: 'escape', action: 'closeActiveModal' }
    );
    assert.deepStrictEqual(
      resolvePosHotkey({ key: 'Escape' }),
      { type: 'escape', action: 'escapeBackground' }
    );
  });

  it('3. blocks function-key actions while a modal is open', () => {
    for (const key of ['F1', 'F2', 'F4', 'F5', 'F7', 'F8']) {
      assert.deepStrictEqual(
        resolvePosHotkey({ key, activeModal: 'scanner' }),
        { type: 'function', action: 'blockedByModal' },
        `${key} must be blocked by the modal`
      );
    }
    assert.deepStrictEqual(resolvePosHotkey({ key: 'F9' }), { type: 'function', action: 'unmapped' });
  });

  it('4. maps the POS function keys outside modals', () => {
    assert.strictEqual(resolvePosHotkey({ key: 'F1' }).action, 'checkout');
    assert.strictEqual(resolvePosHotkey({ key: 'F2' }).action, 'searchFocus');
    assert.strictEqual(resolvePosHotkey({ key: 'F3' }).action, 'changeCustomer');
    assert.strictEqual(resolvePosHotkey({ key: 'F4' }).action, 'hold');
    assert.strictEqual(resolvePosHotkey({ key: 'F5' }).action, 'syncRate');
    assert.strictEqual(resolvePosHotkey({ key: 'F6' }).action, 'manualPriceOrCashAdvance');
    assert.strictEqual(resolvePosHotkey({ key: 'F7' }).action, 'togglePriceList');
    assert.strictEqual(resolvePosHotkey({ key: 'F8' }).action, 'clearCart');
  });

  it('5. suppresses cart mutations inside inputs or with a modal open', () => {
    assert.strictEqual(resolvePosHotkey({ key: '+', isEditingInput: true }), null);
    assert.strictEqual(resolvePosHotkey({ key: 'Delete', isEditingInput: true }), null);
    assert.strictEqual(resolvePosHotkey({ key: '-', activeModal: 'customer' }), null);
    assert.strictEqual(resolvePosHotkey({ key: 'Add', code: 'NumpadAdd', activeModal: 'customer' }), null);
  });

  it('6. maps cart mutations and numpad codes outside inputs', () => {
    assert.strictEqual(resolvePosHotkey({ key: '+' }).action, 'increaseQuantity');
    assert.strictEqual(resolvePosHotkey({ key: 'Add', code: 'NumpadAdd' }).action, 'increaseQuantity');
    assert.strictEqual(resolvePosHotkey({ key: '-' }).action, 'decreaseQuantity');
    assert.strictEqual(resolvePosHotkey({ key: 'Subtract', code: 'NumpadSubtract' }).action, 'decreaseQuantity');
    assert.strictEqual(resolvePosHotkey({ key: 'Delete' }).action, 'deleteItem');
    assert.strictEqual(resolvePosHotkey({ key: 'Del' }).action, 'deleteItem');
  });

  it('7. leaves unrelated keys untouched', () => {
    assert.strictEqual(resolvePosHotkey({ key: 'a' }), null);
    assert.strictEqual(resolvePosHotkey({ key: 'Enter' }), null);
  });

  it('8. blocks function and destructive keys behind a local dialog without an activeModal route', () => {
    for (const key of ['F1', 'F4', 'F8']) {
      assert.deepStrictEqual(
        resolvePosHotkey({ key, isAnyModalOpen: true }),
        { type: 'function', action: 'blockedByModal' },
        `${key} must be blocked while a local confirmation is open`
      );
    }
    assert.strictEqual(resolvePosHotkey({ key: 'Delete', isAnyModalOpen: true }), null);
    assert.strictEqual(resolvePosHotkey({ key: '+', isAnyModalOpen: true }), null);
    assert.strictEqual(resolvePosHotkey({ key: '-', isAnyModalOpen: true }), null);
  });

  it('9. leaves Escape to the local dialog and keeps routing it for routeable modals', () => {
    assert.strictEqual(
      resolvePosHotkey({ key: 'Escape', isAnyModalOpen: true }),
      null,
      'the confirm dialog owns its Escape'
    );
    assert.deepStrictEqual(
      resolvePosHotkey({ key: 'Escape', activeModal: 'external', isAnyModalOpen: true }),
      { type: 'escape', action: 'closeActiveModal' }
    );
    assert.deepStrictEqual(
      resolvePosHotkey({ key: 'Escape', activeModal: 'checkout' }),
      { type: 'escape', action: 'closeActiveModal' }
    );
  });

  it('10. lets Escape propagate to nested dialogs while function keys still stop propagation', () => {
    const discardConfirmEscape = resolvePosHotkey({
      key: 'Escape',
      activeModal: 'external',
      isAnyModalOpen: true,
    });

    assert.deepStrictEqual(discardConfirmEscape, { type: 'escape', action: 'closeActiveModal' });
    assert.strictEqual(
      shouldStopHotkeyPropagation(discardConfirmEscape),
      false,
      'Escape must bubble so the topmost ConfirmModal can close itself'
    );
    assert.strictEqual(shouldStopHotkeyPropagation(resolvePosHotkey({ key: 'Escape' })), false);
    assert.strictEqual(
      shouldStopHotkeyPropagation(resolvePosHotkey({ key: 'F1', activeModal: 'external' })),
      true,
      'blocked function keys must still stop propagation'
    );
    assert.strictEqual(shouldStopHotkeyPropagation(resolvePosHotkey({ key: 'F8' })), true);
    assert.strictEqual(shouldStopHotkeyPropagation(resolvePosHotkey({ key: '+' })), false);
    assert.strictEqual(shouldStopHotkeyPropagation(null), false);
  });
});
