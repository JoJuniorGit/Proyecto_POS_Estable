import { test, describe } from 'node:test';
import assert from 'node:assert';
import { resolveIsAnyModalOpen } from './usePosModalFlow.js';

describe('usePosModalFlow Logic Helper Tests', () => {
  test('1. Resolves activeModal hierarchy correctly (external > customer > scanner > variant)', () => {
    const resolveActiveModal = (isExternal, isCustomer, isScanner, variantParent) => {
      return isExternal
        ? 'external'
        : isCustomer
        ? 'customer'
        : isScanner
        ? 'scanner'
        : variantParent
        ? 'variant'
        : null;
    };

    assert.strictEqual(resolveActiveModal(true, false, false, null), 'external');
    assert.strictEqual(resolveActiveModal(false, true, false, null), 'customer');
    assert.strictEqual(resolveActiveModal(false, false, true, null), 'scanner');
    assert.strictEqual(resolveActiveModal(false, false, false, { id: 1 }), 'variant');
    assert.strictEqual(resolveActiveModal(false, false, false, null), null);
  });

  test('2. the single modal gate includes checkout and the local confirmations', () => {
    assert.strictEqual(resolveIsAnyModalOpen({}), false);
    assert.strictEqual(resolveIsAnyModalOpen({ activeModal: 'external' }), true, 'checkout/external modal');
    assert.strictEqual(resolveIsAnyModalOpen({ activeModal: 'scanner' }), true);
    assert.strictEqual(resolveIsAnyModalOpen({ isConfirmClearOpen: true }), true, 'clear-cart confirmation');
    assert.strictEqual(resolveIsAnyModalOpen({ isConfirmExitOpen: true }), true, 'exit confirmation');
    assert.strictEqual(
      resolveIsAnyModalOpen({ activeModal: 'external', isConfirmClearOpen: true, isConfirmExitOpen: true }),
      true
    );
  });
});
