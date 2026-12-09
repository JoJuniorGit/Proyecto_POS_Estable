import { describe, it, afterEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { resolvePosHotkey } from '../hooks/usePosHotkeys.js';
import { resolveIsAnyModalOpen } from '../hooks/usePosModalFlow.js';
import { togglePriceListSafely } from './PosPage.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const posPageSource = fs.readFileSync(path.resolve(__dirname, 'PosPage.jsx'), 'utf-8');

describe('PosPage F7 price-list hotkey error handling', () => {
  const originalConsoleError = console.error;

  afterEach(() => {
    console.error = originalConsoleError;
  });

  it('1. maps F7 to togglePriceList outside modals and blocks it when a modal is open', () => {
    assert.deepStrictEqual(resolvePosHotkey({ key: 'F7' }), {
      type: 'function',
      action: 'togglePriceList',
    });
    assert.deepStrictEqual(resolvePosHotkey({ key: 'F7', activeModal: 'checkout' }), {
      type: 'function',
      action: 'blockedByModal',
    });
  });

  it('2. toggles Retail <-> Wholesale and returns the updated sale on success', async () => {
    const calls = [];
    const errors = [];
    const updated = { id: 12, priceListType: 'Wholesale' };

    const resultRetailToWholesale = await togglePriceListSafely({
      currentSale: { id: 12, priceListType: 'Retail' },
      changePriceList: async (nextType) => {
        calls.push(nextType);
        return updated;
      },
      setError: (msg) => errors.push(msg),
    });

    assert.deepStrictEqual(calls, ['Wholesale']);
    assert.deepStrictEqual(resultRetailToWholesale, updated);
    assert.deepStrictEqual(errors, []);

    await togglePriceListSafely({
      currentSale: { id: 12, priceListType: 'Wholesale' },
      changePriceList: async (nextType) => {
        calls.push(nextType);
        return { id: 12, priceListType: 'Retail' };
      },
      setError: (msg) => errors.push(msg),
    });

    assert.deepStrictEqual(calls, ['Wholesale', 'Retail']);
    assert.deepStrictEqual(errors, []);
  });

  it('3. catches rejected promises from F7 fire-and-forget calls without unhandledRejection', async () => {
    const unhandled = [];
    const onUnhandled = (reason) => unhandled.push(reason);
    process.on('unhandledRejection', onUnhandled);

    const logged = [];
    const errors = [];
    console.error = (...args) => logged.push(args);

    try {
      // Simulate usePosHotkeys invoking onTogglePriceList?.() without awaiting it.
      const pending = togglePriceListSafely({
        currentSale: { id: 42, priceListType: 'Retail' },
        changePriceList: () => Promise.reject(new Error('No autorizado para lista mayorista')),
        setError: (msg) => errors.push(msg),
      });

      const result = await pending;
      await new Promise((resolve) => setTimeout(resolve, 0));

      assert.strictEqual(result, null);
      assert.strictEqual(unhandled.length, 0, 'F7 must never emit an unhandledRejection');
      assert.deepStrictEqual(errors, ['No autorizado para lista mayorista']);
      assert.strictEqual(logged.length, 1);
    } finally {
      process.off('unhandledRejection', onUnhandled);
    }
  });

  it('4. uses a fallback message when rejection lacks message and handles sync throws', async () => {
    const errors = [];
    console.error = () => {};

    const rejectedWithoutMessage = await togglePriceListSafely({
      currentSale: { id: 42, priceListType: 'Retail' },
      changePriceList: () => Promise.reject(null),
      setError: (msg) => errors.push(msg),
    });

    const syncThrowResult = await togglePriceListSafely({
      currentSale: { id: 42, priceListType: 'Wholesale' },
      changePriceList: () => {
        throw new Error('Fallo síncrono inesperado');
      },
      setError: (msg) => errors.push(msg),
    });

    assert.strictEqual(rejectedWithoutMessage, null);
    assert.strictEqual(syncThrowResult, null);
    assert.deepStrictEqual(errors, [
      'No se pudo cambiar la lista de precios.',
      'Fallo síncrono inesperado',
    ]);
  });

  it('5. wires onTogglePriceList in PosPage to togglePriceListSafely with setError', () => {
    assert.match(
      posPageSource,
      /onTogglePriceList:\s*\(\)\s*=>\s*togglePriceListSafely\(\{\s*currentSale,\s*changePriceList,\s*setError\s*\}\)/
    );
  });
});

describe('PosPage single modal gate [LOTE 22C S6]', () => {
  it('6. the gate covers checkout/external and the local clear/exit confirmations', () => {
    assert.strictEqual(resolveIsAnyModalOpen({ activeModal: 'external' }), true);
    assert.strictEqual(resolveIsAnyModalOpen({ isConfirmClearOpen: true }), true);
    assert.strictEqual(resolveIsAnyModalOpen({ isConfirmExitOpen: true }), true);
    assert.strictEqual(resolveIsAnyModalOpen({ activeModal: null }), false);
  });

  it('7. PosPage feeds the gate to hotkeys and the scanner trap', () => {
    assert.match(posPageSource, /const isAnyModalOpen = resolveIsAnyModalOpen\(\{/);
    assert.match(posPageSource, /usePosHotkeys\(\{\s*activeModal,\s*isAnyModalOpen,/);
    assert.match(
      posPageSource,
      /useScannerTrap\(handleScannedCode, undefined, \{ enabled: !isAnyModalOpen \}\)/
    );
  });
});
