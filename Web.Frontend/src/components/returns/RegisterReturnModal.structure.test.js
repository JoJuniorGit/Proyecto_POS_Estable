import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { computeCxcReducedBsS } from './RegisterReturnModal.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const jsx = fs.readFileSync(path.resolve(__dirname, 'RegisterReturnModal.jsx'), 'utf-8');
const css = fs.readFileSync(path.resolve(__dirname, 'RegisterReturnModal.css'), 'utf-8');

describe('RegisterReturnModal — estructura del rediseño (S5/S7/S8/S9/S11)', () => {
  it('1. elimina la columna Custodia (-) y el banner de mercancía en custodia', () => {
    assert.doesNotMatch(jsx, /Custodia \(-\)/);
    assert.doesNotMatch(jsx, /sr-banner/);
    assert.doesNotMatch(css, /sr-banner/);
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

  it('8. elimina CUSTODIA, SUBTOTAL HIST. y ACCIÓN y reparte el ancho en cuatro columnas', () => {
    assert.doesNotMatch(jsx, /CUSTODIA/);
    assert.doesNotMatch(jsx, /SUBTOTAL HIST\./);
    assert.doesNotMatch(jsx, /ACCIÓN/);
    assert.doesNotMatch(jsx, /rr-col-action/);
    assert.doesNotMatch(jsx, /rr-max-btn/);
    assert.doesNotMatch(css, /rr-col-action/);
    assert.doesNotMatch(css, /rr-max-btn/);
    assert.match(jsx, /PRODUCTO \/ PRECIO/);
    assert.match(jsx, /DISP\./);
    assert.match(jsx, /EN BUEN EST\./);
    assert.match(jsx, /MAL ESTADO/);
    assert.match(jsx, /buildReturnRows/);
    assert.match(jsx, /rr-origin-pill--custody/);
    assert.match(jsx, /rr-merma-na/);
    assert.match(jsx, /return-impact-summary/);
    assert.match(jsx, /colSpan=\{4\}/);
    assert.match(css, /\.rr-table th:nth-child\(1\)\s*\{\s*width:\s*44%;\s*\}/);
    assert.match(css, /\.rr-table th:nth-child\(2\)\s*\{\s*width:\s*12%;\s*\}/);
    assert.match(css, /\.rr-table th:nth-child\(3\)\s*\{\s*width:\s*22%;\s*\}/);
    assert.match(css, /\.rr-table th:nth-child\(4\)\s*\{\s*width:\s*22%;\s*\}/);
  });

  it('9. el abono a CxC muestra Bs.S principal y USD secundario con la tasa de la factura', () => {
    assert.equal(computeCxcReducedBsS(2.5, 939.56), 2348.9);
    assert.equal(computeCxcReducedBsS(0, 939.56), 0);
    assert.equal(computeCxcReducedBsS(2.5, 0), 0);
    assert.equal(computeCxcReducedBsS('1.005', 100), 100.5);

    assert.match(jsx, /computeCxcReducedBsS\(cxcReducedUsd, rate\)/);
    assert.match(jsx, /rr-kpi-secondary/);
    assert.match(css, /\.rr-kpi-secondary\s*\{/);
  });
});
