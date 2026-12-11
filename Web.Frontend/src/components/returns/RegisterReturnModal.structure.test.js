import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const jsx = fs.readFileSync(path.resolve(__dirname, 'RegisterReturnModal.jsx'), 'utf-8');
const css = fs.readFileSync(path.resolve(__dirname, 'RegisterReturnModal.css'), 'utf-8');

describe('RegisterReturnModal — estructura del rediseño (S5/S7/S8/S9/S11)', () => {
  it('1. elimina la columna Custodia (-) y el banner de mercancía en custodia', () => {
    assert.doesNotMatch(jsx, /Custodia \(-\)/);
    assert.doesNotMatch(jsx, /mercancía en Custodia/i);
    assert.doesNotMatch(jsx, /sr-banner/);
  });

  it('2. renderiza el bloque colapsado de agotados y usa la partición compartida', () => {
    assert.match(jsx, /Ya devueltos \/ sin disponible/);
    assert.match(jsx, /partitionReturnableItems/);
  });

  it('3. usa inputMode y stepForQty para alternar modo entero/decimal', () => {
    assert.match(jsx, /inputMode=/);
    assert.match(jsx, /stepForQty/);
  });

  it('4. conserva el layout fijo de 5 zonas con maxWidth 920px y scroll solo en la tabla', () => {
    assert.match(jsx, /maxWidth="920px"/);
    assert.match(css, /height:\s*90vh/);
    assert.match(css, /overflow:\s*hidden/);
    assert.match(jsx, /rr-header/);
    assert.match(jsx, /rr-table-card/);
    assert.match(jsx, /rr-kpis/);
    assert.match(jsx, /rr-reason-strip/);
    assert.match(jsx, /rr-footer/);
  });

  it('5. usa cifras tabulares y soporte de tema oscuro en el CSS nuevo', () => {
    assert.match(css, /font-variant-numeric:\s*tabular-nums/);
    assert.match(css, /:root\[data-theme="dark"\]/);
  });

  it('6. no introduce sombras pesadas ni neón; se permiten las sombras mínimas de reposo/acento/foco (S9)', () => {
    assert.doesNotMatch(css, /text-shadow\s*:/i);
    assert.doesNotMatch(css, /drop-shadow\s*[:(]/i);

    // Sombras mínimas permitidas: 0 1px 2px de reposo, inset 3px 0 0 de acento violeta
    // y 0 0 0 2px de anillo de foco. Se prohíben longitudes > 6px (px/rem/em).
    const boxShadowDeclarations = [...css.matchAll(/box-shadow\s*:\s*([^;]+);/g)]
      .map((match) => match[1].trim());
    assert.ok(boxShadowDeclarations.length > 0, 'el CSS debe declarar sus sombras mínimas');

    const unitToPx = { px: 1, rem: 16, em: 16 };
    for (const declaration of boxShadowDeclarations) {
      for (const [, rawLength, unit] of declaration.matchAll(/(-?\d*\.?\d+)(px|rem|em)\b/g)) {
        const lengthPx = Math.abs(Number(rawLength)) * unitToPx[unit];
        assert.ok(
          lengthPx <= 6,
          `sombra demasiado pesada (${rawLength}${unit}) en "box-shadow: ${declaration}"`,
        );
      }
    }
  });

  it('7. reinicia el acordeón de agotados desde el helper compartido después de cargar la factura (S7)', () => {
    assert.match(jsx, /import \{[\s\S]*?shouldExpandExhaustedByDefault,[\s\S]*?\} from '\.\/returnQtyRules'/);
    assert.match(
      jsx,
      /if \(!saleData\) return;\s*\n\s*setIsExhaustedOpen\(shouldExpandExhaustedByDefault\(editableItems, exhaustedItems\)\);/
    );
    assert.match(jsx, /\}, \[saleData, editableItems, exhaustedItems\]\);/);
  });
});
