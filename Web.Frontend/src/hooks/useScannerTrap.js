import { useEffect, useRef } from 'react';
import { isValidBarcode } from '../utils/barcodeValidator';

/**
 * LOTE 22C (S6): compuerta pura de la pistola. `enabled=false` (checkout o confirmación local
 * abiertos) descarta la ráfaga y limpia el buffer; los inputs editables que no son el buscador
 * POS también se ignoran. Exportada para probar el gating sin DOM.
 * @param {{ enabled?: boolean, isInput?: boolean, isPosSearch?: boolean }} state
 * @returns {{ armed: boolean, reset: boolean }}
 */
export function resolveScannerTrapGate({ enabled = true, isInput = false, isPosSearch = false } = {}) {
  if (!enabled) return { armed: false, reset: true };
  if (isInput && !isPosSearch) return { armed: false, reset: true };
  return { armed: true, reset: false };
}

/**
 * Hook para captura global no intrusiva de pistolas lectoras de código de barras físicas (USB / Bluetooth HID).
 * Discrimina entre ráfagas ultrarrápidas de escáner (<= 60ms entre teclas) y tipeo humano.
 * @param {(code: string) => void | Promise<void>} onScan - Callback al detectar un código válido.
 * @param {number} [maxInterKeyIntervalMs=60] - Umbral máximo entre caracteres.
 * @param {{ enabled?: boolean }} [options] - `enabled=false` ignora ráfagas mientras hay un diálogo.
 */
export function useScannerTrap(onScan, maxInterKeyIntervalMs = 60, { enabled = true } = {}) {
  const onScanRef = useRef(onScan);
  const bufferRef = useRef('');
  const lastKeyTimeRef = useRef(0);
  const enabledRef = useRef(enabled);

  useEffect(() => {
    onScanRef.current = onScan;
  }, [onScan]);

  useEffect(() => {
    enabledRef.current = enabled;
    if (!enabled) {
      bufferRef.current = '';
      lastKeyTimeRef.current = 0;
    }
  }, [enabled]);

  useEffect(() => {
    const handleKeyDown = (e) => {
      // Si el usuario presiona Escape, se limpia el buffer
      if (e.key === 'Escape') {
        bufferRef.current = '';
        lastKeyTimeRef.current = 0;
        return;
      }

      // Protección de foco: si el usuario está tipeando en un input o textarea editable
      // (por ejemplo: notas, nombre de cliente, monto manual) que no sea el buscador POS,
      // no interceptamos la entrada.
      const target = e.target;
      const isInput = (typeof HTMLInputElement !== 'undefined' && target instanceof HTMLInputElement)
        || (typeof HTMLTextAreaElement !== 'undefined' && target instanceof HTMLTextAreaElement);
      const isPosSearch = target?.classList?.contains('pos-search-input') || target?.getAttribute('data-scanner-trap') === 'true';

      const gate = resolveScannerTrapGate({ enabled: enabledRef.current, isInput, isPosSearch });
      if (!gate.armed) {
        if (gate.reset) {
          bufferRef.current = '';
          lastKeyTimeRef.current = 0;
        }
        return;
      }

      const now = e.timeStamp || Date.now();
      const delta = now - lastKeyTimeRef.current;
      lastKeyTimeRef.current = now;

      // Si es Enter (fin de código enviado por la pistola)
      if (e.key === 'Enter') {
        const candidate = bufferRef.current.trim();
        bufferRef.current = '';
        lastKeyTimeRef.current = 0;

        if (candidate.length >= 4 && isValidBarcode(candidate)) {
          e.preventDefault();
          e.stopPropagation();
          onScanRef.current?.(candidate);
        }
        return;
      }

      // Si es una sola tecla de carácter imprimible
      if (e.key && e.key.length === 1 && !e.ctrlKey && !e.altKey && !e.metaKey) {
        // Si el tiempo entre teclas supera el umbral, se reinicia el buffer (tipeo humano lento)
        if (bufferRef.current.length > 0 && delta > maxInterKeyIntervalMs) {
          bufferRef.current = '';
        }

        bufferRef.current += e.key;
      }
    };

    window.addEventListener('keydown', handleKeyDown, { capture: true });

    return () => {
      window.removeEventListener('keydown', handleKeyDown, { capture: true });
      bufferRef.current = '';
      lastKeyTimeRef.current = 0;
    };
  }, [maxInterKeyIntervalMs]);
}
