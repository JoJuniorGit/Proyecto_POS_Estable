// Las tres secciones usan el pie estándar del sistema (EnterprisePagination) en el cliente,
// con alto mínimo del cuerpo para que la tarjeta no salte con pocos o ningún registro.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const srcRoot = path.resolve(__dirname, '..');

const read = (relative) => fs.readFileSync(path.resolve(srcRoot, relative), 'utf-8');
const occurrences = (source, needle) => source.split(needle).length - 1;

describe('Paginación estándar — Conteo Físico, Movimientos de Caja y Caja Chica', () => {
  it('1. Conteo Físico pagina sesiones e ítems con el pie estándar', () => {
    const source = read('pages/StockCountPage.jsx');

    assert.strictEqual(occurrences(source, '<EnterprisePagination'), 2);
    assert.match(source, /pagedSessions\.map\(/);
    assert.match(source, /pagedItems\.map\(/);
    assert.strictEqual(occurrences(source, 'pageSize={PAGE_SIZE}'), 2);
  });

  it('2. Movimientos de Caja usa el pie estándar siempre visible', () => {
    const source = read('pages/RegisterPage.jsx');

    assert.strictEqual(occurrences(source, '<EnterprisePagination'), 1);
    assert.ok(!source.includes("import Pagination from '../components/ui/Pagination'"));
    assert.match(source, /pageSize=\{ITEMS_PER_PAGE\}/);
    assert.ok(
      !/filteredTransactions\.length > 0 &&[\s\S]*?<EnterprisePagination/.test(source),
      'el pie no debe ocultarse cuando no hay movimientos'
    );
  });

  it('3. Caja chica pagina el listado filtrado con el pie estándar', () => {
    const source = read('components/register/PettyCashPanel.jsx');

    assert.strictEqual(occurrences(source, '<EnterprisePagination'), 1);
    assert.match(source, /pagedExpenses\.map\(/);
    assert.match(source, /filteredExpenses\.slice\(/);
  });

  it('4. las tres secciones declaran alto mínimo para el cuerpo de la tabla', () => {
    assert.match(read('pages/RegisterPage.css'), /\.reg-movements-body\s*\{[\s\S]*?min-height:\s*360px/);
    assert.match(read('components/register/PettyCashPanel.css'), /\.pc-table-region\s*\{[\s\S]*?min-height:\s*300px/);
    assert.match(read('pages/StockCountPage.css'), /\.sc-sessions-card > \.ent-table-scroll[\s\S]*?min-height:\s*340px/);
  });
});
