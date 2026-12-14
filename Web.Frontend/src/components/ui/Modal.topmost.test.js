// Escape debe cerrar solo el modal que está realmente encima (hijo antes que detalle).
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const read = (name) => fs.readFileSync(path.resolve(__dirname, name), 'utf-8');

describe('Modal / ConfirmModal — Escape topmost', () => {
  it('ambos listeners consultan si su registro es el topmost', () => {
    for (const source of [read('./Modal.jsx'), read('./ConfirmModal.jsx')]) {
      assert.match(source, /registrationRef\.current\?\.isTopmost\(\)/);
      assert.match(source, /if \(registrationRef\.current\?\.isTopmost\(\)\) \{\s*onClose(?:Ref\.current)?\?\.\(\);/);
    }
  });

  it('el efecto de foco de Modal no se re-suscribe cuando cambia la identidad de onClose', () => {
    const source = read('./Modal.jsx');

    assert.match(source, /const onCloseRef = useRef\(onClose\);/);
    assert.match(source, /onCloseRef\.current = onClose;/);
    assert.match(source, /previouslyFocused[\s\S]*?\}, \[isOpen\]\);/);
  });

  it('expone la cabecera enriquecida y el pie opcionales sin romper el foco inicial', () => {
    const source = read('./Modal.jsx');

    assert.match(source, /icon = null/);
    assert.match(source, /iconTone = 'primary'/);
    assert.match(source, /headerExtra = null/);
    assert.match(source, /footer = null/);
    assert.match(source, /modal-header-badge/);
    assert.match(source, /modal-footer/);
    assert.match(source, /\[data-autofocus\]:not\(:disabled\)/);
    assert.match(
      source,
      /input:not\(\[type="hidden"\]\):not\(:disabled\), select:not\(:disabled\), textarea:not\(:disabled\)/
    );
    assert.match(source, /\|\| modalRef\.current;/);
  });
});
